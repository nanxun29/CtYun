using CtYun;
using CtYun.Models;
using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net.NetworkInformation;
using System.Net.WebSockets;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;





var globalCts = new CancellationTokenSource();


Utility.WriteLine(ConsoleColor.Green, $"版本：v {Assembly.GetEntryAssembly()?.GetName().Version}");

var (userPhone, password, deviceCode) = ResolveCredentials();
if (string.IsNullOrEmpty(userPhone)) return;

var cyApi = new CtYunApi(deviceCode);
try
{
    if (!await PerformLoginSequence(cyApi, userPhone, password))
    {
        Environment.ExitCode = 1;
        return;
    }
}
catch (OperationCanceledException)
{
    Utility.WriteLine(ConsoleColor.Yellow, "登录已取消。");
    return;
}

Console.CancelKeyPress += (s, e) => { e.Cancel = true; globalCts.Cancel(); };
var target = Environment.GetEnvironmentVariable("CTYUN_PHONE_NAME");
try
{
    var devices = await cyApi.GetLlientListAsync();
    while (devices == null && target != null && !args.Contains("--list"))
    {
        await Task.Delay(30000, globalCts.Token);
        devices = await cyApi.GetLlientListAsync().WaitAsync(globalCts.Token);
    }
    if (devices == null || devices.Count == 0)
    {
        Utility.WriteLine(ConsoleColor.Red, "未获取到设备，无法启动保活。");
        return;
    }
    if (args.Contains("--list"))
    {
        foreach (var device in devices)
            Console.WriteLine($"{device.DesktopName}  {device.UseStatusText}");
        return;
    }
    if (args.Contains("--select"))
    {
        for (int i = 0; i < devices.Count; i++)
            Console.WriteLine($"{i + 1}. {devices[i].DesktopName}  {devices[i].UseStatusText}");
        Console.Write("请选择云手机序号（回车取消）：");
        if (!int.TryParse(Console.ReadLine(), out var index) || index < 1 || index > devices.Count)
            return;
        var selected = devices[index - 1];
        if (string.IsNullOrWhiteSpace(selected.DesktopId)) return;
        devices = new List<Desktop> { selected };
        target = null;
    }
    if (target == null && devices.Count > 1)
    {
        Utility.WriteLine(ConsoleColor.Yellow, "检测到多台设备，请先用 --list 查看名称并设置 CTYUN_PHONE_NAME。");
        Environment.ExitCode = 1;
        return;
    }
    if (target != null)
    {
        devices = devices.Where(d => d.DesktopName == target).ToList();
        if (string.IsNullOrWhiteSpace(target) || devices.Count != 1 ||
            string.IsNullOrWhiteSpace(devices[0].DesktopId))
        {
            Utility.WriteLine(ConsoleColor.Red, "无法唯一匹配云手机，已停止。请用 --list 核对名称。");
            return;
        }
    }
    await Task.WhenAll(devices.Select(d => KeepAliveWorkerWithForcedReset(d, globalCts.Token)));
}
catch (OperationCanceledException) when (globalCts.IsCancellationRequested) { }

async Task KeepAliveWorkerWithForcedReset(Desktop desktop, CancellationToken globalToken)
{
    var initialPayload = Convert.FromBase64String("UkVEUQIAAAACAAAAGgAAAAAAAAABAAEAAAABAAAAEgAAAAkAAAAECAAA");
    var nextWake = DateTimeOffset.MinValue;
    while (!globalToken.IsCancellationRequested)
    {
        try
        {
            var devices = await cyApi.GetLlientListAsync().WaitAsync(globalToken);
            var current = devices?.FirstOrDefault(d => d.DesktopId == desktop.DesktopId);
            if (current == null)
            {
                Utility.WriteLine(ConsoleColor.Yellow, "未获取到目标设备状态，30 秒后重试。");
                await Task.Delay(30000, globalToken);
                continue;
            }
            Utility.WriteLine(ConsoleColor.Cyan, $"[{desktop.DesktopCode}] 状态 {current.UseStatusText}");
            var running = current.UseStatusText == "运行中";
            if (!running && DateTimeOffset.UtcNow < nextWake)
            {
                await Task.Delay(15000, globalToken);
                continue;
            }

            // 连接请求可触发开机。启动期间仅轮询状态，避免连续唤醒。
            var result = await cyApi.ConnectAsync(desktop.DesktopId).WaitAsync(globalToken);
            if (!running)
            {
                nextWake = DateTimeOffset.UtcNow.AddMinutes(2);
                Utility.WriteLine(ConsoleColor.Yellow, $"已请求连接，返回码 {result?.Code}，等待设备运行。");
                await Task.Delay(15000, globalToken);
                continue;
            }
            nextWake = DateTimeOffset.MinValue;
            if (result?.Success == true && result.Data?.DesktopInfo == null)
            {
                Utility.WriteLine(ConsoleColor.Yellow, "设备运行中，连接信息尚未返回，15 秒后重新获取。");
                await Task.Delay(15000, globalToken);
                continue;
            }
            if (result?.Success != true)
                throw new InvalidOperationException($"获取连接信息失败，返回码 {result?.Code}");

            desktop.DesktopInfo = result.Data.DesktopInfo;
            var uri = new Uri($"wss://{desktop.DesktopInfo.ClinkLvsOutHost}/clinkProxy/{desktop.DesktopId}/MAIN");
            using var sessionCts = CancellationTokenSource.CreateLinkedTokenSource(globalToken);
            sessionCts.CancelAfter(TimeSpan.FromSeconds(60));
            using var client = new ClientWebSocket();
            client.Options.SetRequestHeader("Origin", "https://pc.ctyun.cn");
            client.Options.AddSubProtocol("binary");
            await client.ConnectAsync(uri, sessionCts.Token);

            // 1. 发送 Json 握手信息
            var connectMessage = new ConnecMessage
            {
                type = 1,
                ssl = 1,
                host = desktop.DesktopInfo.ClinkLvsOutHost.Split(":")[0],
                port = desktop.DesktopInfo.ClinkLvsOutHost.Split(":")[1],
                ca = desktop.DesktopInfo.CaCert,
                cert = desktop.DesktopInfo.ClientCert,
                key = desktop.DesktopInfo.ClientKey,
                servername = desktop.DesktopInfo.Host + ":" + desktop.DesktopInfo.Port,
                oqs=0
            };
            var msgBytes = JsonSerializer.SerializeToUtf8Bytes(connectMessage, AppJsonSerializerContext.Default.ConnecMessage);
            await client.SendAsync(msgBytes, WebSocketMessageType.Text, true, sessionCts.Token);

            // 2. 发送sendHDR
            await Task.Delay(500, sessionCts.Token);
            await client.SendAsync(initialPayload, WebSocketMessageType.Binary, true, sessionCts.Token);

            Utility.WriteLine(ConsoleColor.Cyan, "握手请求已发送，等待服务端初始化。");
            await ReceiveLoop(client, desktop, sessionCts.Token);
            Utility.WriteLine(ConsoleColor.Yellow, "连接提前结束，稍后重试。");
        }
        catch (OperationCanceledException) when (globalToken.IsCancellationRequested) { return; }
        catch (OperationCanceledException)
        {
            Utility.WriteLine(ConsoleColor.Yellow, "本轮超时，重新检查设备状态。");
            continue;
        }
        catch (Exception ex)
        {
            Utility.WriteLine(ConsoleColor.Red, $"连接异常 {ex.Message}，15 秒后重试。");
        }
        await Task.Delay(15000, globalToken);
    }
}

async Task ReceiveLoop(ClientWebSocket ws, Desktop desktop, CancellationToken ct)
{
    var buffer = new byte[8192];
    var encryptor = new Encryption();

    while (ws.State == WebSocketState.Open && !ct.IsCancellationRequested)
    {
        using var message = new MemoryStream();
        WebSocketReceiveResult result;
        do
        {
            result = await ws.ReceiveAsync(new ArraySegment<byte>(buffer), ct);
            if (result.MessageType == WebSocketMessageType.Close) return;
            if (message.Length + result.Count > 1024 * 1024)
                throw new InvalidDataException("服务端消息超过 1 MiB");
            message.Write(buffer, 0, result.Count);
        } while (!result.EndOfMessage);

        if (message.Length > 0)
        {
            var data = message.ToArray();
            if (data.AsSpan().StartsWith("REDQ"u8))
            {
                //sendTicket

                Utility.WriteLine(ConsoleColor.Green,
                    $"[{desktop.DesktopCode}] -> 收到保活校验");
                var response = encryptor.Execute(data);
                await ws.SendAsync(response, WebSocketMessageType.Binary, true, ct);
                Utility.WriteLine(ConsoleColor.DarkGreen, $"[{desktop.DesktopCode}] -> 发送保活响应成功");
            }
            else
            {
                try
                {
                    var infos = SendInfo.FromBuffer(data);
                    foreach (var info in infos)
                    {
                        //CLINK_MSG_MAIN_INIT
                        if (info.Type == 103)
                        {
                            //Init
                            var byUserName = new SendInfo { Type = 118, Data = Encoding.UTF8.GetBytes("{\"type\":1,\"userName\":\"" + cyApi.LoginInfo.UserName + "\",\"userInfo\":\"\",\"userId\":" + cyApi.LoginInfo.UserId + "}") }.ToBuffer(true);
                            await ws.SendAsync(byUserName, WebSocketMessageType.Binary, true, ct);

                            Utility.WriteLine(ConsoleColor.Green, "收到服务端初始化，已发送用户信息。");
                        }
                    }
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    throw new InvalidDataException("处理服务端消息失败", ex);
                }
            }
        }
    }
}

#region 辅助工具
static (string user, string pwd, string code) ResolveCredentials()
{
    if (IsRunningInContainer() || Debugger.IsAttached || Environment.GetEnvironmentVariable("APP_USER") != null)
    {
        return (Environment.GetEnvironmentVariable("APP_USER"),
                Environment.GetEnvironmentVariable("APP_PASSWORD"),
                Environment.GetEnvironmentVariable("DEVICECODE"));
    }
    if (!File.Exists("DeviceCode.txt")) File.WriteAllText("DeviceCode.txt", "web_" + GenerateRandomString(32));
    var code = File.ReadAllText("DeviceCode.txt");
    Console.Write("账号: "); var u = Console.ReadLine();
    Console.Write("密码: "); var p = ReadPassword();
    return (u, p, code);
}

static async Task<bool> PerformLoginSequence(CtYunApi api, string u, string p)
{
    if (!await api.LoginAsync(u, p)) return false;
    if (!api.LoginInfo.BondedDevice)
    {
        if (!await api.GetSmsCodeAsync(u)) return false;
        Console.Write("短信验证码: ");
        if (!await api.BindingDeviceAsync(Console.ReadLine())) return false;
    }
    return true;
}

static string GenerateRandomString(int length)
{
    const string chars = "ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789";
    return new string(Enumerable.Repeat(chars, length).Select(s => s[RandomNumberGenerator.GetInt32(s.Length)]).ToArray());
}

static bool IsRunningInContainer() => File.Exists("/.dockerenv");

static string ReadPassword()
{
    StringBuilder sb = new StringBuilder();
    ConsoleKeyInfo key;
    while ((key = Console.ReadKey(true)).Key != ConsoleKey.Enter)
    {
        if (key.Key == ConsoleKey.Backspace && sb.Length > 0) { sb.Remove(sb.Length - 1, 1); Console.Write("\b \b"); }
        else if (!char.IsControl(key.KeyChar)) { sb.Append(key.KeyChar); Console.Write("*"); }
    }
    Console.WriteLine();
    return sb.ToString();
}
#endregion
