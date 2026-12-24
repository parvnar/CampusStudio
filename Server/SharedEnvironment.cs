using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using CampusLink.Core;

namespace CampusLink.App;

internal static class FileSystem
{
    public static string AppDataDirectory { get; } =
        Environment.GetEnvironmentVariable("CAMPUSSTUDIO_DATA_DIR") is { Length: > 0 } path
            ? Path.GetFullPath(path)
            : OperatingSystem.IsMacOS()
                ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
                    "Library", "Application Support", "CampusStudio")
                : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "CampusStudio");
}

internal sealed class MauiSecretStore : ISecretStore
{
    private static readonly byte[] Entropy = Encoding.UTF8.GetBytes("CampusStudio shared secrets v1");
    private static string SecretsDirectory => Path.Combine(FileSystem.AppDataDirectory, "secrets");

    public async Task<string?> GetAsync(string key)
    {
        if (OperatingSystem.IsWindows())
        {
#if WINDOWS
            var path = SecretPath(key);
            if (!File.Exists(path)) return null;
            var protectedBytes = await File.ReadAllBytesAsync(path);
            var clear = ProtectedData.Unprotect(protectedBytes, Entropy, DataProtectionScope.CurrentUser);
            try { return Encoding.UTF8.GetString(clear); }
            finally { CryptographicOperations.ZeroMemory(clear); }
#else
            throw new PlatformNotSupportedException();
#endif
        }
        if (OperatingSystem.IsMacOS())
        {
            var (code, output) = await RunSecurityAsync("find-generic-password", "-a", Environment.UserName,
                "-s", "CampusStudio." + KeyHash(key), "-w");
            if (code == 44) return null;
            if (code != 0) throw new CryptographicException("Could not read the macOS Keychain entry.");
            return output.TrimEnd('\r', '\n');
        }
        throw new PlatformNotSupportedException("Secure storage requires Windows or macOS.");
    }

    public async Task SetAsync(string key, string value)
    {
        if (OperatingSystem.IsWindows())
        {
#if WINDOWS
            Directory.CreateDirectory(SecretsDirectory);
            var path = SecretPath(key);
            var clear = Encoding.UTF8.GetBytes(value);
            try
            {
                var protectedBytes = ProtectedData.Protect(clear, Entropy, DataProtectionScope.CurrentUser);
                var temp = path + ".tmp";
                await File.WriteAllBytesAsync(temp, protectedBytes);
                File.Move(temp, path, true);
            }
            finally { CryptographicOperations.ZeroMemory(clear); }
            return;
#else
            throw new PlatformNotSupportedException();
#endif
        }
        if (OperatingSystem.IsMacOS())
        {
            var (code, _) = await RunSecurityAsync("add-generic-password", "-U", "-a", Environment.UserName,
                "-s", "CampusStudio." + KeyHash(key), "-w", value);
            if (code != 0) throw new CryptographicException("Could not save the macOS Keychain entry.");
            return;
        }
        throw new PlatformNotSupportedException("Secure storage requires Windows or macOS.");
    }

    private static string SecretPath(string key) => Path.Combine(SecretsDirectory, KeyHash(key) + ".bin");
    private static string KeyHash(string key) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(key)));

    private static async Task<(int Code, string Output)> RunSecurityAsync(params string[] args)
    {
        var start = new ProcessStartInfo("/usr/bin/security")
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };
        foreach (var arg in args) start.ArgumentList.Add(arg);
        using var process = Process.Start(start) ?? throw new IOException("Could not start macOS Keychain.");
        var output = await process.StandardOutput.ReadToEndAsync();
        await process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync();
        return (process.ExitCode, output);
    }
}
