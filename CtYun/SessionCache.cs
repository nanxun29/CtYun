using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace CtYun;

internal sealed class SessionCache(string directory, string account, string password, string device)
{
    private readonly string path = Path.Combine(directory, "session.bin");
    private readonly byte[] identity = Encoding.UTF8.GetBytes(account + "\0" + device);

    // File layout: random salt (16), nonce (12), authentication tag (16), ciphertext.
    private AesGcm Cipher(byte[] file)
    {
        var key = Rfc2898DeriveBytes.Pbkdf2(password, file.AsSpan(0, 16), 600000, HashAlgorithmName.SHA256, 32);
        try { return new AesGcm(key, 16); }
        finally { CryptographicOperations.ZeroMemory(key); }
    }

    public LoginInfo Load()
    {
        if (!File.Exists(path)) return null;
        try
        {
            var data = File.ReadAllBytes(path);
            if (data.Length <= 44) return null;
            using var cipher = Cipher(data);
            var plain = new byte[data.Length - 44];
            cipher.Decrypt(data.AsSpan(16, 12), data.AsSpan(44), data.AsSpan(28, 16), plain, identity);
            return JsonSerializer.Deserialize(plain, AppJsonSerializerContext.Default.LoginInfo);
        }
        catch (Exception ex) when (ex is CryptographicException or JsonException or IOException or UnauthorizedAccessException)
        {
            Console.WriteLine("无法恢复会话，需重新验证。");
            return null;
        }
    }

    public void Save(LoginInfo login)
    {
        Directory.CreateDirectory(directory);
        var plain = JsonSerializer.SerializeToUtf8Bytes(login, AppJsonSerializerContext.Default.LoginInfo);
        var data = RandomNumberGenerator.GetBytes(44 + plain.Length);
        using var cipher = Cipher(data);
        cipher.Encrypt(data.AsSpan(16, 12), plain, data.AsSpan(44), data.AsSpan(28, 16), identity);
        var temp = path + "." + Guid.NewGuid().ToString("N");
        try
        {
            File.WriteAllBytes(temp, data);
            if (!OperatingSystem.IsWindows())
                File.SetUnixFileMode(temp, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            File.Move(temp, path, true);
        }
        finally { File.Delete(temp); }
    }
}
