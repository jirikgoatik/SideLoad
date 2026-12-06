using System.Text.Json;

namespace SideLoad.Core;

public sealed record SourceApp(
    string SourceName,
    string Name,
    string BundleId,
    string Developer,
    string Subtitle,
    string Description,
    string? IconUrl,
    string Version,
    string DownloadUrl,
    long Size,
    string? TintColor);

public sealed record Source(string Url, string Name, List<SourceApp> Apps);

/// <summary>Reads app repositories in the common "AltStore source" JSON format.</summary>
public static class Sources
{
    public static async Task<Source> FetchAsync(string url, CancellationToken ct)
    {
        string json;
        try { json = await Apple.Http.Client.GetStringAsync(url, ct); }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            throw new UserException($"Can't download source {url}: {ex.Message}");
        }

        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        var name = Str(root, "name") ?? new Uri(url).Host;
        var apps = new List<SourceApp>();
        if (root.TryGetProperty("apps", out var arr) && arr.ValueKind == JsonValueKind.Array)
        {
            foreach (var a in arr.EnumerateArray())
            {
                string? version = Str(a, "version");
                string? download = Str(a, "downloadURL");
                long size = Long(a, "size");
                if (a.TryGetProperty("versions", out var versions) && versions.ValueKind == JsonValueKind.Array && versions.GetArrayLength() > 0)
                {
                    var latest = versions[0];
                    version = Str(latest, "version") ?? version;
                    download = Str(latest, "downloadURL") ?? download;
                    size = Long(latest, "size") is > 0 and var s ? s : size;
                }
                if (string.IsNullOrEmpty(download)) continue;
                apps.Add(new SourceApp(
                    name,
                    Str(a, "name") ?? "?",
                    Str(a, "bundleIdentifier") ?? "",
                    Str(a, "developerName") ?? "",
                    Str(a, "subtitle") ?? "",
                    Str(a, "localizedDescription") ?? "",
                    Str(a, "iconURL"),
                    version ?? "",
                    download,
                    size,
                    Str(a, "tintColor")));
            }
        }
        return new Source(url, name, apps);
    }

    public static async Task<string> DownloadAsync(SourceApp app, IProgress<(int percent, string status)>? progress, CancellationToken ct)
    {
        var file = Path.Combine(AppPaths.Downloads, $"{Safe(app.BundleId.Length > 0 ? app.BundleId : app.Name)}-{Safe(app.Version)}.ipa");
        if (File.Exists(file) && (app.Size <= 0 || new FileInfo(file).Length == app.Size)) return file;

        using var resp = await Apple.Http.Client.GetAsync(app.DownloadUrl, HttpCompletionOption.ResponseHeadersRead, ct);
        if (!resp.IsSuccessStatusCode) throw new UserException($"Downloading {app.Name} failed ({(int)resp.StatusCode}).");
        long total = resp.Content.Headers.ContentLength ?? app.Size;
        var tmp = file + ".part";
        await using (var input = await resp.Content.ReadAsStreamAsync(ct))
        await using (var output = File.Create(tmp))
        {
            var buffer = new byte[1 << 16];
            long done = 0;
            int read;
            while ((read = await input.ReadAsync(buffer, ct)) > 0)
            {
                await output.WriteAsync(buffer.AsMemory(0, read), ct);
                done += read;
                if (total > 0) progress?.Report(((int)(done * 100 / total), $"Downloading {app.Name}… {done / 1048576.0:0.0} / {total / 1048576.0:0.0} MB"));
            }
        }
        File.Move(tmp, file, true);
        return file;
    }

    private static string Safe(string s) => string.Concat(s.Select(c => char.IsLetterOrDigit(c) || c is '.' or '-' or '_' ? c : '_'));

    private static string? Str(JsonElement e, string prop) =>
        e.TryGetProperty(prop, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    private static long Long(JsonElement e, string prop) =>
        e.TryGetProperty(prop, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt64(out var n) ? n : 0;
}
