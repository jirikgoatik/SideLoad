using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using SideLoad.Device;

namespace SideLoad.Core;

/// <summary>What the server needs from the window: find a device, and run work with the usual progress toast.</summary>
public interface ICompanionHost
{
    SideloadService Service { get; }
    IUserPrompts Prompts { get; }
    Task<IosDevice?> FindDeviceAsync(string udid);
    Task RunAsync(string title, Func<IProgress<(int percent, string status)>, CancellationToken, Task> work);
    /// <summary>Runs on the UI thread, where the app list lives.</summary>
    Task<T> OnUiAsync<T>(Func<T> action);
}

/// <summary>
/// Tiny HTTP API on the local network for the SideLoad iPhone app: list the apps this PC manages,
/// hand over their .ipa, refresh or install them for the phone, and swap the shared certificate.
/// Every request must carry the token the PC embedded in the iPhone app.
/// </summary>
public sealed class CompanionServer
{
    private readonly ICompanionHost _host;
    private TcpListener? _listener;
    private CancellationTokenSource? _cts;

    public CompanionServer(ICompanionHost host) => _host = host;

    public bool IsRunning => _listener != null;

    public void Start()
    {
        if (_listener != null) return;
        var s = _host.Service.Settings;
        try
        {
            _listener = new TcpListener(IPAddress.Any, s.CompanionPort);
            _listener.Start();
        }
        catch (Exception ex)
        {
            _listener = null;
            Log.Write($"Can't start the iPhone app link (port {s.CompanionPort}): {ex.Message}");
            return;
        }
        _cts = new CancellationTokenSource();
        _ = AcceptLoopAsync(_listener, _cts.Token);
        Log.Write($"Waiting for SideLoad on iPhone on port {s.CompanionPort} ({string.Join(", ", MobileCompanion.LocalAddresses())}).");
    }

    public void Stop()
    {
        _cts?.Cancel();
        try { _listener?.Stop(); } catch { }
        _listener = null;
    }

    private async Task AcceptLoopAsync(TcpListener listener, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            TcpClient client;
            try { client = await listener.AcceptTcpClientAsync(ct); }
            catch { break; }
            _ = Task.Run(() => HandleAsync(client, ct), ct);
        }
    }

    // ---------------- HTTP ----------------

    private sealed record Request(string Method, string Path, Dictionary<string, string> Query, Dictionary<string, string> Headers, Stream Body, long Length);

    private async Task HandleAsync(TcpClient client, CancellationToken ct)
    {
        using var _ = client;
        client.ReceiveTimeout = 30000;
        var stream = client.GetStream();
        try
        {
            var req = await ReadRequestAsync(stream, ct);
            if (req == null) return;

            var token = MobileCompanion.Token(_host.Service.Settings);
            if (!req.Headers.TryGetValue("x-sideload-token", out var given) ||
                !CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(given), Encoding.UTF8.GetBytes(token)))
            {
                await WriteJsonAsync(stream, 401, new { error = "Invalid key. Install SideLoad to the iPhone again from this computer." }, ct);
                return;
            }

            await RouteAsync(req, stream, ct);
        }
        catch (UserException ex) { await TryWriteError(stream, 400, ex.Message, ct); }
        catch (OperationCanceledException) { await TryWriteError(stream, 400, "Cancelled on the computer.", ct); }
        catch (Exception ex)
        {
            Log.Write($"iPhone request failed: {ex.Message}");
            await TryWriteError(stream, 500, ex.Message, ct);
        }
    }

    private async Task RouteAsync(Request req, NetworkStream stream, CancellationToken ct)
    {
        var svc = _host.Service;
        string Q(string k) => req.Query.TryGetValue(k, out var v) ? v : "";

        switch (req.Method, req.Path)
        {
            case ("GET", "/api/hello"):
            {
                // connected: the PC sees this iPhone right now (cable or Wi-Fi sync), so it can refresh its apps
                var udid = Q("udid");
                bool connected = false;
                try { connected = udid.Length > 0 && await _host.FindDeviceAsync(udid) != null; } catch { /* no device list: not connected */ }
                await WriteJsonAsync(stream, 200, new { name = Environment.MachineName, version = "1.0", connected }, ct);
                return;
            }

            case ("GET", "/api/apps"):
            {
                var udid = Q("udid");
                var apps = svc.Apps.Where(a => udid.Length == 0 || string.Equals(a.DeviceUdid, udid, StringComparison.OrdinalIgnoreCase))
                    .Select(a => new
                    {
                        name = a.Name, version = a.Version, bundleId = a.BundleId, originalBundleId = a.OriginalBundleId,
                        expires = Iso(a.ExpiresUtc), installed = Iso(a.InstalledUtc),
                    }).ToList();
                await WriteJsonAsync(stream, 200, apps, ct);
                return;
            }

            case ("GET", "/api/ipa"):
            {
                var app = FindApp(Q("bundleId"), Q("udid"));
                if (!File.Exists(app.IpaPath)) throw new UserException($"The computer no longer has the .ipa for {app.Name}.");
                await using var fs = File.OpenRead(app.IpaPath);
                await WriteHeadAsync(stream, 200, "application/octet-stream", fs.Length, ct);
                await fs.CopyToAsync(stream, ct);
                return;
            }

            case ("POST", "/api/refresh"):
            {
                var app = FindApp(Q("bundleId"), Q("udid"));
                var device = await RequireDeviceAsync(Q("udid"));
                await _host.RunAsync($"Refreshing {app.Name} (requested from iPhone)…",
                    (p, c) => svc.RefreshAsync(app, device, _host.Prompts, p, c));
                var updated = svc.Apps.FirstOrDefault(a => a.BundleId == app.BundleId && a.DeviceUdid == app.DeviceUdid) ?? app;
                await WriteJsonAsync(stream, 200, new { ok = true, expires = Iso(updated.ExpiresUtc) }, ct);
                return;
            }

            case ("POST", "/api/install"):
            {
                var device = await RequireDeviceAsync(Q("udid"));
                var name = Path.GetFileName(Q("name"));
                if (name.Length == 0 || !name.EndsWith(".ipa", StringComparison.OrdinalIgnoreCase)) name = "z-iphonu.ipa";
                var file = Path.Combine(AppPaths.Downloads, $"{Path.GetFileNameWithoutExtension(name)}-{Guid.NewGuid():N}.ipa");
                await using (var fs = File.Create(file)) await CopyBodyAsync(req, fs, ct);
                try
                {
                    await _host.RunAsync($"Installing {name} (requested from iPhone)…",
                        (p, c) => svc.InstallAsync(file, device, _host.Prompts, p, c));
                }
                finally { try { File.Delete(file); } catch { } }
                await WriteJsonAsync(stream, 200, new { ok = true }, ct);
                return;
            }

            // the iPhone installed or refreshed an app by itself: keep this PC's list (and .ipa) in step
            case ("POST", "/api/sync"):
            {
                string? ipa = null;
                if (req.Length > 0)
                {
                    ipa = Path.Combine(AppPaths.Temp, $"phone-{Guid.NewGuid():N}.ipa");
                    await using (var fs = File.Create(ipa)) await CopyBodyAsync(req, fs, ct);
                }
                try
                {
                    DateTime D(string k) => DateTime.Parse(Q(k), CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal);
                    var entry = new PhoneApp(Q("udid"), Q("deviceName"), Q("bundleId"), Q("originalBundleId"), Q("name"), Q("version"),
                                             Q("teamId") is { Length: > 0 } t ? t : null, D("installed"), D("expires"));
                    if (entry.Udid.Length == 0 || entry.BundleId.Length == 0) throw new UserException("Missing app details.");
                    await _host.OnUiAsync(() => svc.SyncFromPhone(entry, ipa));
                }
                finally { if (ipa != null) try { File.Delete(ipa); } catch { } }
                await WriteJsonAsync(stream, 200, new { ok = true }, ct);
                return;
            }

            // the iPhone uninstalled it: drop it from the list without touching the device
            case ("POST", "/api/forget"):
            {
                var udid = Q("udid");
                var bundleId = Q("bundleId");
                await _host.OnUiAsync(() => svc.Forget(bundleId, udid));
                await WriteJsonAsync(stream, 200, new { ok = true }, ct);
                return;
            }

            case ("GET", "/api/certificate"):
            {
                var cert = svc.ExportCertificate(Q("teamId"));
                if (cert == null) { await WriteJsonAsync(stream, 200, new { }, ct); return; }
                var (rec, key) = cert.Value;
                await WriteJsonAsync(stream, 200, new
                {
                    teamId = Q("teamId"), certificateId = rec.CertificateId, serial = rec.SerialNumber,
                    certDER = rec.CertDerB64, keyDER = Convert.ToBase64String(key), expires = Iso(rec.ExpiresUtc),
                }, ct);
                return;
            }

            case ("POST", "/api/certificate"):
            {
                using var ms = new MemoryStream();
                await CopyBodyAsync(req, ms, ct);
                using var doc = JsonDocument.Parse(ms.ToArray());
                var r = doc.RootElement;
                svc.ImportCertificate(r.GetProperty("teamId").GetString()!, r.GetProperty("certificateId").GetString() ?? "",
                    r.GetProperty("serial").GetString() ?? "", Convert.FromBase64String(r.GetProperty("certDER").GetString()!),
                    Convert.FromBase64String(r.GetProperty("keyDER").GetString()!),
                    DateTime.Parse(r.GetProperty("expires").GetString()!, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal));
                await WriteJsonAsync(stream, 200, new { ok = true }, ct);
                return;
            }

            default:
                await WriteJsonAsync(stream, 404, new { error = "Unknown request." }, ct);
                return;
        }
    }

    private InstalledApp FindApp(string bundleId, string udid) =>
        _host.Service.Apps.FirstOrDefault(a => string.Equals(a.BundleId, bundleId, StringComparison.OrdinalIgnoreCase)
                                               && (udid.Length == 0 || string.Equals(a.DeviceUdid, udid, StringComparison.OrdinalIgnoreCase)))
        ?? throw new UserException("The computer doesn't know this app.");

    private async Task<IosDevice> RequireDeviceAsync(string udid) =>
        await _host.FindDeviceAsync(udid)
        ?? throw new UserException("The computer can't see the iPhone. Connect it with a cable, or keep the iPhone unlocked on the same Wi-Fi (Wi-Fi sync is on).");

    private static string Iso(DateTime utc) => utc.ToUniversalTime().ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture);

    private static async Task<Request?> ReadRequestAsync(NetworkStream s, CancellationToken ct)
    {
        // headers byte by byte up to the blank line (small), the body stays in the stream
        var head = new List<byte>(1024);
        var one = new byte[1];
        while (true)
        {
            if (await s.ReadAsync(one, ct) == 0) return null;
            head.Add(one[0]);
            int n = head.Count;
            if (n >= 4 && head[n - 4] == '\r' && head[n - 3] == '\n' && head[n - 2] == '\r' && head[n - 1] == '\n') break;
            if (n > 32 * 1024) return null;
        }
        var lines = Encoding.ASCII.GetString(head.ToArray()).Split("\r\n", StringSplitOptions.RemoveEmptyEntries);
        var parts = lines[0].Split(' ');
        if (parts.Length < 2) return null;
        var target = parts[1];
        var path = target.Split('?')[0];
        var query = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (target.Contains('?'))
            foreach (var kv in target[(target.IndexOf('?') + 1)..].Split('&', StringSplitOptions.RemoveEmptyEntries))
            {
                var i = kv.IndexOf('=');
                if (i > 0) query[Uri.UnescapeDataString(kv[..i])] = Uri.UnescapeDataString(kv[(i + 1)..].Replace('+', ' '));
            }
        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var line in lines.Skip(1))
        {
            var i = line.IndexOf(':');
            if (i > 0) headers[line[..i].Trim().ToLowerInvariant()] = line[(i + 1)..].Trim();
        }
        long length = headers.TryGetValue("content-length", out var cl) && long.TryParse(cl, out var l) ? l : 0;
        return new Request(parts[0].ToUpperInvariant(), path, query, headers, s, length);
    }

    private static async Task CopyBodyAsync(Request req, Stream target, CancellationToken ct)
    {
        var buf = new byte[81920];
        long left = req.Length;
        while (left > 0)
        {
            int n = await req.Body.ReadAsync(buf.AsMemory(0, (int)Math.Min(buf.Length, left)), ct);
            if (n == 0) throw new UserException("Transfer from iPhone was interrupted.");
            await target.WriteAsync(buf.AsMemory(0, n), ct);
            left -= n;
        }
    }

    private static async Task WriteHeadAsync(Stream s, int status, string type, long length, CancellationToken ct)
    {
        var reason = status switch { 200 => "OK", 400 => "Bad Request", 401 => "Unauthorized", 404 => "Not Found", _ => "Error" };
        var head = $"HTTP/1.1 {status} {reason}\r\nContent-Type: {type}\r\nContent-Length: {length}\r\nConnection: close\r\n\r\n";
        await s.WriteAsync(Encoding.ASCII.GetBytes(head), ct);
    }

    private static async Task WriteJsonAsync(Stream s, int status, object body, CancellationToken ct)
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(body);
        await WriteHeadAsync(s, status, "application/json; charset=utf-8", bytes.Length, ct);
        await s.WriteAsync(bytes, ct);
    }

    private static async Task TryWriteError(Stream s, int status, string message, CancellationToken ct)
    {
        try { await WriteJsonAsync(s, status, new { error = message }, ct); } catch { }
    }
}
