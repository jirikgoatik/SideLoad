using System.Globalization;
using System.Net.Http.Headers;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using SideLoad.Core;

namespace SideLoad.Apple;

/// <summary>
/// Anisette data ("machine identity" headers Apple's servers require from non-Apple clients),
/// fetched from a public anisette v3 server the same way SideStore does: the server runs Apple's
/// provisioning code, this client keeps its own identity (identifier + adi.pb) locally.
/// </summary>
public sealed class Anisette
{
    private readonly Settings _settings;
    private string? _clientInfo;
    private string? _userAgent;

    private readonly bool _persist;
    private AnisetteIdentity? _identity;

    /// <param name="persist">false = throwaway identity (used by the server test), the saved one stays untouched.</param>
    public Anisette(Settings settings, bool persist = true)
    {
        _settings = settings;
        _persist = persist;
        _identity = persist ? settings.Anisette : null;
    }

    // Since Nov 2026 Apple rejects the old "macOS;13.1 / com.apple.dt.Xcode" identity the servers report,
    // so by default a current macOS client identity is sent (configurable in settings.json).
    public string ClientInfo => !string.IsNullOrWhiteSpace(_settings.ClientInfo) ? _settings.ClientInfo! : _clientInfo
        ?? "<MacBookPro13,3> <Mac OS X;10.12.6;16G29> <com.apple.AuthKit/1 (com.apple.akd/1.0)>";
    public string UserAgent => !string.IsNullOrWhiteSpace(_settings.ClientUserAgent) ? _settings.ClientUserAgent! : _userAgent
        ?? "akd/1.0 CFNetwork/811.5.4 Darwin/16.7.0";

    private string ServerUrl => _settings.AnisetteUrl.TrimEnd('/');

    /// <summary>
    /// Since 25 Dec 2026 Apple answers -20970 ("account information was entered incorrectly") to clients that don't
    /// name the app they sign in for. These go with every request to gsa.apple.com and the developer services,
    /// including the ones that provision the identity (an identity made without them is refused with -332000).
    /// </summary>
    public static readonly IReadOnlyDictionary<string, string> XcodeHeaders = new Dictionary<string, string>
    {
        ["X-Apple-Client-App-Name"] = "Xcode",
        ["X-Apple-I-Client-Bundle-Id"] = "com.apple.dt.Xcode",
        ["X-Xcode-Version"] = "27.0 (27A5218g)",
        ["X-Apple-App-Info"] = "com.apple.gs.xcode.auth",
        ["X-Apple-I-SRL-NO"] = "C02000000000",
    };

    /// <summary>What an identity was made with; a different value means it has to be provisioned again.</summary>
    private string IdentityTag => ClientInfo + "|xcode-1";

    /// <summary>Forget the identity: the next request provisions a new one (Apple then asks for a two-factor code).</summary>
    public void ResetIdentity()
    {
        _identity = null;
        _cached = null;
        if (_persist) { _settings.Anisette = null; _settings.Save(); }
    }

    /// <summary>
    /// Servers that run the same provisioning code: an identity made on one works on all of them. When the chosen one
    /// is overloaded the next is asked right away. A server that isn't listed here is never swapped for another.
    /// </summary>
    private static readonly string[] InterchangeableServers =
    {
        "https://ani.iloader.app", "https://new.ani.sidestore.io", "https://ani.sidestore.io",
        "https://ani.sidestore.app", "https://ani.sidestore.zip",
    };
    private string? _lastGood;

    // One set of headers is good for a while (iloader uses it for 60 s too); an install makes about six requests.
    private static readonly TimeSpan HeadersLifetime = TimeSpan.FromSeconds(60);
    private (Dictionary<string, string> Headers, string Key, long Tick)? _cached;

    private List<string> ServersToAsk()
    {
        var servers = new List<string> { ServerUrl };
        if (InterchangeableServers.Contains(ServerUrl))
        {
            servers.AddRange(InterchangeableServers.Where(s => s != ServerUrl));
            if (_lastGood != null && servers.Remove(_lastGood)) servers.Insert(0, _lastGood);
        }
        return servers;
    }

    /// <summary>Returns the anisette headers, provisioning a new identity first if needed.</summary>
    public async Task<Dictionary<string, string>> GetHeadersAsync(CancellationToken ct = default)
    {
        await EnsureClientInfoAsync(ct);

        var id = _identity;
        if (id == null || id.AdiPbEnc == null || id.ServerUrl != ServerUrl || id.ClientInfo != IdentityTag)
        {
            id = await ProvisionAsync(ct);
        }

        var key = id.Identifier + "|" + ServerUrl;
        if (_cached is { } c && c.Key == key && Environment.TickCount64 - c.Tick < HeadersLifetime.TotalMilliseconds)
            return new(c.Headers);

        var headers = await RequestHeadersAsync(id, ct);
        if (headers == null)
        {
            // Server lost or rejected our identity → provision again once.
            Log.Write("Anisette: identity invalid, provisioning again.");
            id = await ProvisionAsync(ct);
            headers = await RequestHeadersAsync(id, ct) ?? throw new UserException("Anisette server returned no headers even after re-provisioning.");
        }
        _cached = (new(headers), id.Identifier + "|" + ServerUrl, Environment.TickCount64);
        return headers;
    }

    private async Task EnsureClientInfoAsync(CancellationToken ct)
    {
        if (_clientInfo != null) return;
        try
        {
            var json = await Http.Client.GetStringAsync($"{ServerUrl}/v3/client_info", ct);
            var node = JsonNode.Parse(json);
            _clientInfo = node?["client_info"]?.GetValue<string>();
            _userAgent = node?["user_agent"]?.GetValue<string>();
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            throw new UserException($"Can't reach anisette server {ServerUrl}: {ex.Message}. Try another server in Settings.", ex);
        }
    }

    private static byte[] Identifier(AnisetteIdentity id) => Convert.FromBase64String(id.Identifier);

    private static string LocalUserId(byte[] identifier) => Convert.ToHexString(SHA256.HashData(identifier)).ToLowerInvariant();

    /// <summary>RFC 4122 text form of the 16 bytes in their given order (not .NET's mixed-endian Guid layout).</summary>
    private static string DeviceId(byte[] identifier)
    {
        var h = Convert.ToHexString(identifier).ToLowerInvariant();
        return $"{h[..8]}-{h[8..12]}-{h[12..16]}-{h[16..20]}-{h[20..]}";
    }

    /// <summary>Only two-factor requests carry this one; sign-in is refused (-22405) when it doesn't match the identity.</summary>
    public const string RoutingInfo = "X-Apple-I-MD-RINFO";

    /// <summary>Headers every request to Apple starts with: who we are, and for which app.</summary>
    public void AddClientHeaders(HttpRequestMessage req)
    {
        req.Headers.TryAddWithoutValidation("User-Agent", UserAgent);
        req.Headers.TryAddWithoutValidation("X-Mme-Client-Info", ClientInfo);
        foreach (var kv in XcodeHeaders) req.Headers.TryAddWithoutValidation(kv.Key, kv.Value);
    }

    private void AddAppleProvisioningHeaders(HttpRequestMessage req, byte[] identifier)
    {
        req.Headers.TryAddWithoutValidation("X-Mme-Client-Info", ClientInfo);
        req.Headers.TryAddWithoutValidation("User-Agent", UserAgent);
        req.Headers.TryAddWithoutValidation("X-Apple-I-MD-LU", LocalUserId(identifier));
        req.Headers.TryAddWithoutValidation("X-Mme-Device-Id", DeviceId(identifier));
        foreach (var kv in XcodeHeaders) req.Headers.TryAddWithoutValidation(kv.Key, kv.Value);
        req.Headers.TryAddWithoutValidation("Accept", "text/x-xml-plist");
    }

    /// <summary>The public servers now and then fail to finish an identity; a second or third try works.</summary>
    private async Task<AnisetteIdentity> ProvisionAsync(CancellationToken ct)
    {
        for (int attempt = 1; ; attempt++)
        {
            try { return await ProvisionOnceAsync(ct); }
            catch (Exception ex) when (attempt < 3 && !ct.IsCancellationRequested)
            {
                Log.Write($"Anisette: {ex.Message} Trying again…");
                await Task.Delay(1500, ct);
            }
        }
    }

    private async Task<AnisetteIdentity> ProvisionOnceAsync(CancellationToken ct)
    {
        Log.Write($"Anisette: provisioning a new identity via {ServerUrl} …");
        var identifier = RandomNumberGenerator.GetBytes(16);

        // 1) Apple's URL bag → provisioning endpoints
        using var lookupReq = new HttpRequestMessage(HttpMethod.Get, "https://gsa.apple.com/grandslam/GsService2/lookup");
        AddAppleProvisioningHeaders(lookupReq, identifier);
        using var lookupResp = await Http.Client.SendAsync(lookupReq, ct);
        var bag = Plist.ParseDict(await lookupResp.Content.ReadAsByteArrayAsync(ct));
        var urls = bag.Dict("urls") ?? throw new UserException("Apple lookup returned no provisioning URLs.");
        var startUrl = urls.Str("midStartProvisioning") ?? throw new UserException("Missing midStartProvisioning.");
        var endUrl = urls.Str("midFinishProvisioning") ?? throw new UserException("Missing midFinishProvisioning.");

        // 2) provisioning session with the anisette server over WebSocket
        var wsUrl = (ServerUrl + "/v3/provisioning_session").Replace("https://", "wss://").Replace("http://", "ws://");
        using var ws = new ClientWebSocket();
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(60));
        var token = timeout.Token;
        await ws.ConnectAsync(new Uri(wsUrl), token);

        string? adiPb = null;
        while (adiPb == null)
        {
            var msg = await ReceiveJsonAsync(ws, token) ?? throw new UserException("Anisette server closed the connection during provisioning.");
            var result = msg["result"]?.GetValue<string>();
            switch (result)
            {
                case "GiveIdentifier":
                    await SendJsonAsync(ws, new JsonObject { ["identifier"] = Convert.ToBase64String(identifier) }, token);
                    break;

                case "GiveStartProvisioningData":
                {
                    var body = new Dictionary<string, object> { ["Header"] = new Dictionary<string, object>(), ["Request"] = new Dictionary<string, object>() };
                    var resp = await PostApplePlistAsync(startUrl, body, identifier, token);
                    var spim = resp.Dict("Response")?.Str("spim") ?? throw new UserException("Apple returned no spim.");
                    await SendJsonAsync(ws, new JsonObject { ["spim"] = spim }, token);
                    break;
                }

                case "GiveEndProvisioningData":
                {
                    var cpim = msg["cpim"]?.GetValue<string>() ?? throw new UserException("Anisette server sent no cpim.");
                    var body = new Dictionary<string, object>
                    {
                        ["Header"] = new Dictionary<string, object>(),
                        ["Request"] = new Dictionary<string, object> { ["cpim"] = cpim },
                    };
                    var resp = await PostApplePlistAsync(endUrl, body, identifier, token);
                    var r = resp.Dict("Response") ?? throw new UserException("Apple returned no answer to finishing provisioning.");
                    var ptm = r.Str("ptm") ?? throw new UserException("Apple returned no ptm.");
                    var tk = r.Str("tk") ?? throw new UserException("Apple returned no tk.");
                    await SendJsonAsync(ws, new JsonObject { ["ptm"] = ptm, ["tk"] = tk }, token);
                    break;
                }

                case "ProvisioningSuccess":
                    adiPb = msg["adi_pb"]?.GetValue<string>() ?? throw new UserException("Anisette server sent no adi_pb.");
                    break;

                default:
                    throw new UserException($"Anisette server {ServerUrl} couldn't create an identity ({result ?? "?"}{(msg["message"]?.ToString() is { Length: > 0 } m ? ": " + m : "")}). Try another server in Settings.");
            }
        }

        try { await ws.CloseAsync(WebSocketCloseStatus.NormalClosure, "", CancellationToken.None); } catch { }

        var id = new AnisetteIdentity
        {
            Identifier = Convert.ToBase64String(identifier),
            AdiPbEnc = Secret.Protect(adiPb),
            ServerUrl = ServerUrl,
            ClientInfo = IdentityTag,
        };
        _identity = id;
        if (_persist)
        {
            _settings.Anisette = id;
            _settings.Save();
        }
        Log.Write("Anisette: identity provisioned.");
        return id;
    }

    private async Task<Dictionary<string, object>> PostApplePlistAsync(string url, object body, byte[] identifier, CancellationToken ct)
    {
        using var req = new HttpRequestMessage(HttpMethod.Post, url);
        AddAppleProvisioningHeaders(req, identifier);
        req.Content = new ByteArrayContent(Plist.ToXmlBytes(body));
        req.Content.Headers.ContentType = new MediaTypeHeaderValue("text/x-xml-plist");
        using var resp = await Http.Client.SendAsync(req, ct);
        var bytes = await resp.Content.ReadAsByteArrayAsync(ct);
        if (!resp.IsSuccessStatusCode)
            throw new UserException($"Apple provisioning server returned {(int)resp.StatusCode}: {Encoding.UTF8.GetString(bytes)[..Math.Min(1500, bytes.Length)]} ({url})");
        return Plist.ParseDict(bytes);
    }

    /// <summary>Returns null when the server rejects the identity.</summary>
    private async Task<Dictionary<string, string>?> RequestHeadersAsync(AnisetteIdentity id, CancellationToken ct)
    {
        string adiPb;
        try { adiPb = Secret.Unprotect(id.AdiPbEnc!); }
        catch { return null; }

        var payload = new JsonObject { ["identifier"] = id.Identifier, ["adi_pb"] = adiPb };
        JsonNode? node = null;
        string? md = null, mdm = null;
        var why = "";
        for (int round = 1; round <= 5 && mdm == null; round++)
        {
            foreach (var server in ServersToAsk())
            {
                string? result = null;
                try
                {
                    using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    timeout.CancelAfter(TimeSpan.FromSeconds(8));
                    using var content = new StringContent(payload.ToJsonString(), Encoding.UTF8, "application/json");
                    using var resp = await Http.Client.PostAsync($"{server}/v3/get_headers", content, timeout.Token);
                    var json = await resp.Content.ReadAsStringAsync(timeout.Token);
                    try { node = JsonNode.Parse(json); } catch { node = null; }

                    md = node?["X-Apple-I-MD"]?.GetValue<string>();
                    mdm = node?["X-Apple-I-MD-M"]?.GetValue<string>();
                    if (md != null && mdm != null) { _lastGood = server; break; }
                    mdm = null;

                    result = node?["result"]?.ToString();
                    why = $"{result} {node?["message"]}".Trim();
                    if (why.Length == 0) why = $"HTTP {(int)resp.StatusCode}";
                }
                catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException && !ct.IsCancellationRequested)
                {
                    why = ex is HttpRequestException ? ex.Message : "no answer in 8 s";
                }
                Log.Write($"Anisette get_headers from {new Uri(server).Host}: {why}");
                // only the server that made the identity can say it's no longer good
                if (result == "GetHeadersError" && server == ServerUrl) return null;
            }
            // overloaded servers say nothing about the identity: keep it (a new one would need a new two-factor code)
            if (mdm == null && round < 5) await Task.Delay(round * 1000, ct);
        }
        if (md == null || mdm == null)
            throw new UserException($"Anisette server {ServerUrl} is overloaded ({why}). Try again in a minute or pick another server in Settings.");

        var identifier = Identifier(id);
        return new Dictionary<string, string>
        {
            ["X-Apple-I-MD"] = md,
            ["X-Apple-I-MD-M"] = mdm,
            ["X-Mme-Device-Id"] = DeviceId(identifier),
            [RoutingInfo] = node?["X-Apple-I-MD-RINFO"]?.ToString() is { Length: > 0 } r ? r : "17106176",
        };
    }

    private static async Task<JsonNode?> ReceiveJsonAsync(ClientWebSocket ws, CancellationToken ct)
    {
        var buffer = new byte[8192];
        using var ms = new MemoryStream();
        while (true)
        {
            var r = await ws.ReceiveAsync(buffer, ct);
            if (r.MessageType == WebSocketMessageType.Close) return null;
            ms.Write(buffer, 0, r.Count);
            if (r.EndOfMessage) break;
        }
        return JsonNode.Parse(Encoding.UTF8.GetString(ms.ToArray()));
    }

    private static Task SendJsonAsync(ClientWebSocket ws, JsonObject obj, CancellationToken ct) =>
        ws.SendAsync(Encoding.UTF8.GetBytes(obj.ToJsonString()), WebSocketMessageType.Text, true, ct);
}

public static class Http
{
    public static readonly HttpClient Client = Create();

    private static HttpClient Create()
    {
        var handler = new HttpClientHandler
        {
            AutomaticDecompression = System.Net.DecompressionMethods.All,
            UseCookies = false,
            // Apple's GSA endpoints are signed by Apple's own root CA. Windows normally trusts it;
            // if the chain can't be built we still accept it for *.apple.com when the root is Apple's.
            ServerCertificateCustomValidationCallback = (req, cert, chain, errors) =>
            {
                if (errors == System.Net.Security.SslPolicyErrors.None) return true;
                var host = req.RequestUri?.Host ?? "";
                if (!host.EndsWith(".apple.com", StringComparison.OrdinalIgnoreCase)) return false;
                if (errors.HasFlag(System.Net.Security.SslPolicyErrors.RemoteCertificateNameMismatch)) return false;
                var root = chain?.ChainElements.Count > 0 ? chain.ChainElements[^1].Certificate : null;
                return root != null && root.Subject.Contains("Apple", StringComparison.OrdinalIgnoreCase);
            },
        };
        var client = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(60) };
        return client;
    }
}
