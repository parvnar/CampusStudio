using System.Diagnostics;

namespace CampusLink.App;

internal static class BackendLauncher
{
    private static readonly HttpClient Client = new() { Timeout = TimeSpan.FromSeconds(1) };
    private static string Root => Environment.GetEnvironmentVariable("CAMPUSSTUDIO_DATA_DIR") is { Length: > 0 } path
        ? Path.GetFullPath(path)
        : OperatingSystem.IsMacOS()
            ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
                "Library", "Application Support", "CampusStudio")
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "CampusStudio");

    public static async Task<string> OpenUrlAsync(string mode)
    {
        if (!await IsRunningAsync())
        {
            var name = OperatingSystem.IsWindows() ? "CampusStudio.Server.exe" : "CampusStudio.Server";
            var server = Path.Combine(AppContext.BaseDirectory, "server", name);
            if (!File.Exists(server)) throw new FileNotFoundException("Local chat service is missing.", server);
            Process.Start(new ProcessStartInfo(server)
            {
                UseShellExecute = false,
                CreateNoWindow = true,
#if WINDOWS
                WindowStyle = ProcessWindowStyle.Hidden
#endif
            });
            for (var attempt = 0; attempt < 40 && !await IsRunningAsync(); attempt++)
                await Task.Delay(200);
            if (!await IsRunningAsync()) throw new IOException("Local chat service did not start.");
        }
        var token = (await File.ReadAllTextAsync(Path.Combine(Root, "viewer-token"))).Trim();
        return "http://127.0.0.1:5052/open?access=" + Uri.EscapeDataString(token) + "&mode=" + mode;
    }

    private static async Task<bool> IsRunningAsync()
    {
        try
        {
            var text = await Client.GetStringAsync("http://127.0.0.1:5052/health");
            return text.Contains("CampusStudio", StringComparison.Ordinal);
        }
        catch { return false; }
    }
}
