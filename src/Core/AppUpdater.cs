using System.Diagnostics;
using System.IO.Compression;
using System.Net.Http;
using System.Reflection;
using System.Text.Json;

namespace SideLoad.Core;

/// <summary>
/// Updates SideLoad for Windows from the "windows-latest" GitHub release: the build's commit (from the
/// assembly's informational version) is compared with the release's commit, the zip is downloaded and a
/// small script swaps the files once this process has exited, then starts SideLoad again.
/// </summary>
public static class AppUpdater
{
    private const string ReleaseApi = "https://api.github.com/repos/jirikgoatik/SideLoad/releases/tags/windows-latest";
    private const string ZipUrl = "https://github.com/jirikgoatik/SideLoad/releases/download/windows-latest/SideLoad-Windows.zip";

    /// <summary>The commit this build was made from, or null.</summary>
    public static string? BuildCommit
    {
        get
        {
            var v = Assembly.GetExecutingAssembly().GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
            var i = v?.IndexOf('+') ?? -1;
            return i >= 0 ? v![(i + 1)..] : null;
        }
    }

    /// <summary>This build's version, e.g. "1.1.0".</summary>
    public static string Version
    {
        get
        {
            var v = Assembly.GetExecutingAssembly().GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion ?? "";
            var i = v.IndexOf('+');
            return i >= 0 ? v[..i] : v;
        }
    }

    public static string VersionText => BuildCommit is { Length: >= 7 } c ? $"version {Version} ({c[..7]})" : $"version {Version} (local build)";

    /// <summary>Version of the newest release (from its title), once <see cref="CheckAsync"/> has run.</summary>
    public static string? LatestVersion { get; private set; }

    private static HttpClient Http()
    {
        var h = new HttpClient { Timeout = TimeSpan.FromMinutes(5) };
        h.DefaultRequestHeaders.UserAgent.ParseAdd("SideLoad-Windows");
        return h;
    }

    /// <summary>True when GitHub has a different (newer) build than this one. Null when it can't tell.</summary>
    public static async Task<bool?> CheckAsync(CancellationToken ct = default)
    {
        try
        {
            using var http = Http();
            using var doc = JsonDocument.Parse(await http.GetStringAsync(ReleaseApi, ct));
            var latest = doc.RootElement.GetProperty("target_commitish").GetString();
            if (doc.RootElement.TryGetProperty("name", out var name) && name.GetString() is { } title)
            {
                var m = System.Text.RegularExpressions.Regex.Match(title, @"\d+\.\d+(\.\d+)?");
                LatestVersion = m.Success ? m.Value : null;
            }
            if (string.IsNullOrEmpty(latest)) return null;
            var mine = BuildCommit;
            return mine == null || !latest.StartsWith(mine, StringComparison.OrdinalIgnoreCase) && !mine.StartsWith(latest, StringComparison.OrdinalIgnoreCase);
        }
        catch { return null; }
    }

    /// <summary>Downloads and unpacks the newest build, then starts the swap script. The caller must exit right after.</summary>
    public static async Task DownloadAndStageAsync(IProgress<(int percent, string status)>? progress, CancellationToken ct)
    {
        var work = Path.Combine(AppPaths.Temp, "update");
        if (Directory.Exists(work)) Directory.Delete(work, true);
        Directory.CreateDirectory(work);
        var zip = Path.Combine(work, "SideLoad-Windows.zip");

        progress?.Report((5, "Downloading the newest SideLoad…"));
        using (var http = Http())
        using (var resp = await http.GetAsync(ZipUrl, HttpCompletionOption.ResponseHeadersRead, ct))
        {
            resp.EnsureSuccessStatusCode();
            long total = resp.Content.Headers.ContentLength ?? 0;
            await using var src = await resp.Content.ReadAsStreamAsync(ct);
            await using var dst = File.Create(zip);
            var buf = new byte[81920];
            long done = 0; int n;
            while ((n = await src.ReadAsync(buf, ct)) > 0)
            {
                await dst.WriteAsync(buf.AsMemory(0, n), ct);
                done += n;
                if (total > 0) progress?.Report((5 + (int)(done * 80 / total), "Downloading the newest SideLoad…"));
            }
        }

        progress?.Report((88, "Unpacking…"));
        var unpacked = Path.Combine(work, "new");
        ZipFile.ExtractToDirectory(zip, unpacked);
        // the zip holds a "SideLoad" folder
        var root = Directory.Exists(Path.Combine(unpacked, "SideLoad")) ? Path.Combine(unpacked, "SideLoad") : unpacked;
        if (!File.Exists(Path.Combine(root, "SideLoad.exe"))) throw new UserException("The downloaded update is incomplete.");

        var appDir = AppContext.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar);
        var exe = Path.Combine(appDir, "SideLoad.exe");
        var script = Path.Combine(work, "apply.cmd");
        File.WriteAllText(script,
            "@echo off\r\n" +
            $"set PID={Environment.ProcessId}\r\n" +
            ":wait\r\n" +
            "tasklist /FI \"PID eq %PID%\" | find \"%PID%\" >nul && (ping -n 2 127.0.0.1 >nul & goto wait)\r\n" +
            $"robocopy \"{root}\" \"{appDir}\" /E /R:5 /W:1 /NFL /NDL /NJH /NJS /NP >nul\r\n" +
            $"start \"\" \"{exe}\" --no-splash\r\n");
        progress?.Report((100, "Restarting…"));
        Process.Start(new ProcessStartInfo("cmd.exe", $"/c \"{script}\"") { CreateNoWindow = true, UseShellExecute = false, WorkingDirectory = work });
        Log.Write("Updating SideLoad: restarting with the newest build.");
    }
}
