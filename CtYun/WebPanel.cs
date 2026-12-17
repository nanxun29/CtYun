using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace CtYun;

internal record PanelState(string Mode, string Message, string Id = "", string Image = "", long LastHandshake = 0);

internal sealed class WebPanel
{
    private readonly HttpListener listener = new();
    private readonly object gate = new();
    private readonly byte[] pin;
    private readonly byte[] page = File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "panel.html"));
    private TaskCompletionSource<string> pending;
    private PanelState state = new("status", "正在检查登录状态");
    private int failures;
    private DateTime blockedUntil;
    private string token;
    private DateTime expires;

    public WebPanel(string password)
    {
        if (password.Length != 6 || !password.All(char.IsAsciiDigit))
            throw new ArgumentException("CTYUN_ADMIN_PIN 必须为 6 位数字");
        pin = Encoding.UTF8.GetBytes(password);
        listener.Prefixes.Add("http://+:8080/");
        listener.Start();
        Console.WriteLine("管理页面已启动，监听所有接口的 8080 端口。");
        _ = ListenAsync();
    }

    public void Report(string message, bool handshake = false)
    {
        lock (gate)
            if (pending == null)
                state = new("status", message, LastHandshake: handshake
                    ? DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() : state.LastHandshake);
    }

    public Task<string> Ask(string mode, string message, byte[] image = null)
    {
        lock (gate)
        {
            pending = new(TaskCreationOptions.RunContinuationsAsynchronously);
            state = new(mode, message, Guid.NewGuid().ToString("N"),
                image == null ? "" : Convert.ToBase64String(image), state.LastHandshake);
            return pending.Task;
        }
    }

    private async Task ListenAsync()
    {
        while (listener.IsListening)
        {
            var context = await listener.GetContextAsync();
            _ = ServeAsync(context);
        }
    }

    private async Task ServeAsync(HttpListenerContext context)
    {
        var req = context.Request;
        using var res = context.Response;
        res.Headers["Cache-Control"] = "no-store";
        res.Headers["Content-Security-Policy"] = "default-src 'none'; img-src data:; style-src 'unsafe-inline'; script-src 'unsafe-inline'; connect-src 'self'; frame-ancestors 'none'; base-uri 'none'; form-action 'none'";
        res.Headers["X-Content-Type-Options"] = "nosniff";
        try
        {
            byte[] bytes;
            if (req.HttpMethod == "GET" && req.Url.AbsolutePath == "/")
            {
                res.ContentType = "text/html; charset=utf-8";
                bytes = page;
            }
            else
            {
                if (req.HttpMethod != "POST" || req.Headers["X-CtYun"] != "1" ||
                    req.ContentLength64 is < 0 or > 64)
                {
                    res.StatusCode = 400;
                    return;
                }
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
                var body = new byte[(int)req.ContentLength64];
                await req.InputStream.ReadExactlyAsync(body, timeout.Token);
                lock (gate) bytes = Handle(req, res, body);
            }
            res.ContentLength64 = bytes.Length;
            await res.OutputStream.WriteAsync(bytes);
        }
        catch (Exception ex) when (ex is IOException or HttpListenerException or OperationCanceledException)
        {
            res.Abort();
        }
    }

    private byte[] Handle(HttpListenerRequest req, HttpListenerResponse res, byte[] body)
    {
        var path = req.Url.AbsolutePath;
        var now = DateTime.UtcNow;
        if (path == "/login")
        {
            if (now < blockedUntil) { res.StatusCode = 429; return []; }
            if (!CryptographicOperations.FixedTimeEquals(body, pin))
            {
                if (++failures >= 5)
                {
                    blockedUntil = now.AddMinutes(5);
                    failures = 0;
                }
                res.StatusCode = 401;
                return [];
            }
            failures = 0;
            token = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
            expires = now.AddHours(8);
            return Encoding.ASCII.GetBytes(token);
        }
        if (token == null || now >= expires || req.Headers["Authorization"] != "Bearer " + token)
        {
            res.StatusCode = 401;
            return [];
        }
        if (path == "/logout") { token = null; return []; }
        if (path == "/answer")
        {
            var answer = Encoding.UTF8.GetString(body).Trim();
            if (pending == null || req.Headers["X-Challenge"] != state.Id)
            {
                res.StatusCode = 409;
                return [];
            }
            if (answer.Length > 12 || !answer.All(char.IsAsciiLetterOrDigit) ||
                (state.Mode == "sms" && (answer.Length == 0 || !answer.All(char.IsAsciiDigit))))
            {
                res.StatusCode = 400;
                return [];
            }
            pending.SetResult(answer);
            pending = null;
            Report("正在处理，请稍候");
        }
        else if (path != "/state") { res.StatusCode = 404; return []; }
        res.ContentType = "application/json";
        return JsonSerializer.SerializeToUtf8Bytes(state, AppJsonSerializerContext.Default.PanelState);
    }
}
