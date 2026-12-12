using System.Net.Http.Headers;
using SideLoad.Core;

namespace SideLoad.Apple;

public sealed record Team(string Id, string Name, string Type);
public sealed record DevDevice(string Id, string Udid, string Name);
public sealed record DevCertificate(string Id, string SerialNumber, string Name, string? MachineName, byte[]? Content);
public sealed record AppId(string Id, string Identifier, string Name);

/// <summary>Apple's developer services (the same API Xcode uses for free and paid accounts).</summary>
public sealed class DeveloperApi
{
    private const string BaseUrl = "https://developerservices2.apple.com/services/QH65B2/";
    private const string ClientId = "XABBG36SBA";

    private readonly Anisette _anisette;
    private readonly AppleSession _session;

    public DeveloperApi(Anisette anisette, AppleSession session)
    {
        _anisette = anisette;
        _session = session;
    }

    public async Task<List<Team>> ListTeamsAsync(CancellationToken ct = default)
    {
        var r = await SendAsync("listTeams.action", null, null, ct);
        return (r.Arr("teams") ?? new()).OfType<Dictionary<string, object>>()
            .Select(t => new Team(t.Str("teamId") ?? "", t.Str("name") ?? "", t.Str("type") ?? ""))
            .ToList();
    }

    public async Task<List<DevDevice>> ListDevicesAsync(string teamId, CancellationToken ct = default)
    {
        var r = await SendAsync("ios/listDevices.action", teamId, null, ct);
        return (r.Arr("devices") ?? new()).OfType<Dictionary<string, object>>()
            .Select(d => new DevDevice(d.Str("deviceId") ?? "", d.Str("deviceNumber") ?? "", d.Str("name") ?? ""))
            .ToList();
    }

    public async Task RegisterDeviceAsync(string teamId, string udid, string name, CancellationToken ct = default)
    {
        await SendAsync("ios/addDevice.action", teamId, new() { ["deviceNumber"] = udid, ["name"] = name }, ct);
    }

    public async Task<List<DevCertificate>> ListCertificatesAsync(string teamId, CancellationToken ct = default)
    {
        var r = await SendAsync("ios/listAllDevelopmentCerts.action", teamId, null, ct);
        return (r.Arr("certificates") ?? new()).OfType<Dictionary<string, object>>()
            .Select(c => new DevCertificate(
                c.Str("certificateId") ?? "",
                c.Str("serialNumber") ?? c.Str("serialNum") ?? "",
                c.Str("name") ?? "",
                c.Str("machineName"),
                c.Data("certContent")))
            .ToList();
    }

    /// <summary>Submits a CSR; returns the new certificate's id and serial number.</summary>
    public async Task<(string Id, string Serial)> SubmitCsrAsync(string teamId, string csrPem, string machineName, CancellationToken ct = default)
    {
        var r = await SendAsync("ios/submitDevelopmentCSR.action", teamId, new()
        {
            ["csrContent"] = csrPem,
            ["machineId"] = Guid.NewGuid().ToString().ToUpperInvariant(),
            ["machineName"] = machineName,
        }, ct);
        var req = r.Dict("certRequest") ?? throw new UserException("Apple didn't return the created certificate.");
        return (req.Str("certificateId") ?? "", req.Str("serialNum") ?? req.Str("serialNumber") ?? "");
    }

    public async Task RevokeCertificateAsync(string teamId, string serialNumber, CancellationToken ct = default)
    {
        await SendAsync("ios/revokeDevelopmentCert.action", teamId, new() { ["serialNumber"] = serialNumber }, ct);
    }

    public async Task<List<AppId>> ListAppIdsAsync(string teamId, CancellationToken ct = default)
    {
        var r = await SendAsync("ios/listAppIds.action", teamId, null, ct);
        return (r.Arr("appIds") ?? new()).OfType<Dictionary<string, object>>()
            .Select(a => new AppId(a.Str("appIdId") ?? "", a.Str("identifier") ?? "", a.Str("name") ?? ""))
            .ToList();
    }

    public async Task<AppId> AddAppIdAsync(string teamId, string identifier, string name, CancellationToken ct = default)
    {
        var r = await SendAsync("ios/addAppId.action", teamId, new() { ["identifier"] = identifier, ["name"] = name }, ct);
        var a = r.Dict("appId") ?? throw new UserException("Apple didn't return the created App ID.");
        return new AppId(a.Str("appIdId") ?? "", a.Str("identifier") ?? identifier, a.Str("name") ?? name);
    }

    public async Task<byte[]> DownloadProfileAsync(string teamId, string appIdId, CancellationToken ct = default) =>
        (await DownloadProfileWithIdAsync(teamId, appIdId, ct)).data;

    public async Task<(byte[] data, string? id)> DownloadProfileWithIdAsync(string teamId, string appIdId, CancellationToken ct = default)
    {
        var r = await SendAsync("ios/downloadTeamProvisioningProfile.action", teamId, new() { ["appIdId"] = appIdId }, ct);
        var pp = r.Dict("provisioningProfile");
        var data = pp?.Data("encodedProfile") ?? throw new UserException("Apple didn't return a provisioning profile.");
        return (data, pp!.Str("provisioningProfileId"));
    }

    /// <summary>Deleting the team profile makes Apple build a fresh one (current devices and certificates) on the next download.</summary>
    public Task DeleteProfileAsync(string teamId, string profileId, CancellationToken ct = default) =>
        SendAsync("ios/deleteProvisioningProfile.action", teamId, new() { ["provisioningProfileId"] = profileId }, ct);

    private async Task<Dictionary<string, object>> SendAsync(string action, string? teamId, Dictionary<string, object>? parameters, CancellationToken ct)
    {
        var body = new Dictionary<string, object>
        {
            ["clientId"] = ClientId,
            ["protocolVersion"] = "QH65B2",
            ["requestId"] = Guid.NewGuid().ToString().ToUpperInvariant(),
        };
        if (teamId != null) body["teamId"] = teamId;
        if (parameters != null) foreach (var kv in parameters) body[kv.Key] = kv.Value;

        using var req = new HttpRequestMessage(HttpMethod.Post, $"{BaseUrl}{action}?clientId={ClientId}");
        req.Headers.TryAddWithoutValidation("User-Agent", "Xcode");
        req.Headers.TryAddWithoutValidation("Accept", "text/x-xml-plist");
        req.Headers.TryAddWithoutValidation("Accept-Language", "en-us");
        req.Headers.TryAddWithoutValidation("X-Apple-App-Info", "com.apple.gs.xcode.auth");
        req.Headers.TryAddWithoutValidation("X-Xcode-Version", "11.2 (11B41)");
        req.Headers.TryAddWithoutValidation("X-Apple-I-Identity-Id", _session.Dsid);
        req.Headers.TryAddWithoutValidation("X-Apple-GS-Token", _session.XcodeToken);
        foreach (var kv in await _anisette.GetHeadersAsync(ct))
            req.Headers.TryAddWithoutValidation(kv.Key, kv.Value);
        req.Content = new ByteArrayContent(Plist.ToXmlBytes(body));
        req.Content.Headers.ContentType = new MediaTypeHeaderValue("text/x-xml-plist");

        using var resp = await Http.Client.SendAsync(req, ct);
        var bytes = await resp.Content.ReadAsByteArrayAsync(ct);
        Dictionary<string, object> dict;
        try { dict = Plist.ParseDict(bytes); }
        catch { throw new UserException($"Apple Developer API ({action}) returned {(int)resp.StatusCode}."); }

        var code = dict.Int("resultCode") ?? 0;
        if (code != 0)
        {
            var text = dict.Str("userString") ?? dict.Str("resultString") ?? "unknown error";
            throw new DeveloperApiException(code, text, action);
        }
        return dict;
    }
}

public sealed class DeveloperApiException(long code, string text, string action)
    : Exception($"Apple Developer: {text} ({code})")
{
    public long Code { get; } = code;
    public string Text { get; } = text;
    public string Action { get; } = action;
}
