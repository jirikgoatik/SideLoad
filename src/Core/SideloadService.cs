using System.Security.Cryptography;
using System.Text.RegularExpressions;
using SideLoad.Apple;
using SideLoad.Device;

namespace SideLoad.Core;

public interface IUserPrompts
{
    /// <summary>Two-factor code; null = cancelled.</summary>
    Task<string?> TwoFactorCodeAsync(string message);
    Task<bool> ConfirmAsync(string message);
}

/// <summary>Everything between "here is an .ipa and a device" and "it is installed".</summary>
public sealed class SideloadService
{
    public Settings Settings { get; }
    public Anisette Anisette { get; }
    public List<InstalledApp> Apps { get; }

    private AppleSession? _session;
    private readonly SemaphoreSlim _busy = new(1, 1);

    public event Action? AppsChanged;
    public event Action? SessionChanged;

    public SideloadService(Settings settings)
    {
        Settings = settings;
        Anisette = new Anisette(settings);
        Apps = AppStore.Load();
    }

    public AppleSession? Session => _session;
    public bool IsSignedIn => _session != null && _session.TokenExpiresUtc > DateTime.UtcNow.AddMinutes(5);

    // ---------------- account ----------------

    public async Task<AppleSession> SignInAsync(string appleId, string password, bool remember, IUserPrompts prompts, CancellationToken ct)
    {
        var auth = new GsaAuth(Anisette);
        var session = await auth.SignInAsync(appleId, password, msg => prompts.TwoFactorCodeAsync(msg), ct);
        _session = session;

        if (!string.Equals(Settings.AppleId, appleId, StringComparison.OrdinalIgnoreCase))
        {
            Settings.TeamId = null;
            Settings.TeamName = null;
        }
        Settings.AppleId = appleId;
        Settings.RememberPassword = remember;
        Settings.PasswordEnc = remember ? Secret.Protect(password) : null;

        var api = new DeveloperApi(Anisette, session);
        var teams = await api.ListTeamsAsync(ct);
        if (teams.Count == 0) throw new UserException("K tomuto Apple ID nepatří žádný vývojářský tým. Přihlas se jednou do Xcode nebo na developer.apple.com a přijmi podmínky.");
        var team = teams.FirstOrDefault(t => t.Id == Settings.TeamId) ?? teams[0];
        Settings.TeamId = team.Id;
        Settings.TeamName = team.Name;
        Settings.Save();
        Log.Write($"Tým: {team.Name} ({team.Id}, {team.Type}).");
        SessionChanged?.Invoke();
        return session;
    }

    public void SignOut()
    {
        _session = null;
        Settings.PasswordEnc = null;
        Settings.Save();
        SessionChanged?.Invoke();
    }

    private async Task<AppleSession> EnsureSessionAsync(IUserPrompts prompts, CancellationToken ct)
    {
        if (IsSignedIn) return _session!;
        var password = Settings.GetPassword();
        if (string.IsNullOrEmpty(Settings.AppleId) || string.IsNullOrEmpty(password))
            throw new UserException("Nejsi přihlášený. Přihlas se Apple ID v záložce Účet.");
        Log.Write("Obnovuji přihlášení Apple ID…");
        return await SignInAsync(Settings.AppleId, password, true, prompts, ct);
    }

    // ---------------- install ----------------

    public async Task<InstalledApp> InstallAsync(string ipaPath, IosDevice device, IUserPrompts prompts,
        IProgress<(int percent, string status)>? progress, CancellationToken ct)
    {
        await _busy.WaitAsync(ct);
        try
        {
            return await InstallCoreAsync(ipaPath, device, prompts, progress, ct);
        }
        finally
        {
            _busy.Release();
        }
    }

    private async Task<InstalledApp> InstallCoreAsync(string ipaPath, IosDevice device, IUserPrompts prompts,
        IProgress<(int percent, string status)>? progress, CancellationToken ct)
    {
        var zsign = AppPaths.FindZsign(Settings.ZsignPath)
                    ?? throw new UserException("Nenašel jsem zsign.exe. Nastav cestu v Nastavení.");

        progress?.Report((2, "Čtu .ipa…"));
        var info = Ipa.Read(ipaPath);
        Log.Write($"Instaluji {info.Name} {info.Version} ({info.BundleId}) do {device.Name}.");

        // keep an unsigned copy for later refreshes
        var stored = Path.Combine(AppPaths.Ipas, SafeFile(info.BundleId) + ".ipa");
        if (!string.Equals(Path.GetFullPath(ipaPath), Path.GetFullPath(stored), StringComparison.OrdinalIgnoreCase))
            File.Copy(ipaPath, stored, true);

        var signed = Path.Combine(AppPaths.Temp, $"signed-{Guid.NewGuid():N}.ipa");
        // the SideLoad iPhone app gets the shared certificate, pairing file and PC address baked in
        var companion = MobileCompanion.IsCompanion(info.BundleId);
        var signInput = companion ? Path.Combine(AppPaths.Temp, $"companion-{Guid.NewGuid():N}.ipa") : stored;
        DateTime expires;
        string bundleId;
        string? teamId = null;

        try
        {
            if (Settings.Mode == SigningMode.AppleId)
            {
                progress?.Report((5, "Přihlašuji Apple ID…"));
                var session = await EnsureSessionAsync(prompts, ct);
                var api = new DeveloperApi(Anisette, session);
                teamId = Settings.TeamId ?? throw new UserException("Není vybraný tým. Přihlas se znovu.");

                progress?.Report((10, "Registruji zařízení…"));
                var devices = await api.ListDevicesAsync(teamId, ct);
                if (!devices.Any(d => string.Equals(d.Udid, device.Udid, StringComparison.OrdinalIgnoreCase)))
                {
                    await api.RegisterDeviceAsync(teamId, device.Udid, device.Name, ct);
                    Log.Write($"Zařízení {device.Name} zaregistrováno.");
                }

                progress?.Report((15, "Připravuji certifikát…"));
                var (keyPem, certDer, certExpires) = await EnsureCertificateAsync(api, teamId, prompts, ct);

                progress?.Report((20, "Připravuji App ID a profil…"));
                bundleId = Settings.KeepOriginalBundleId ? info.BundleId : $"{info.BundleId}.{teamId}";
                var appIds = await api.ListAppIdsAsync(teamId, ct);
                var appId = appIds.FirstOrDefault(a => string.Equals(a.Identifier, bundleId, StringComparison.OrdinalIgnoreCase));
                if (appId == null)
                {
                    try
                    {
                        appId = await api.AddAppIdAsync(teamId, bundleId, AppIdName(info.Name), ct);
                        Log.Write($"Vytvořeno App ID {bundleId}.");
                    }
                    catch (DeveloperApiException ex)
                    {
                        throw new UserException($"App ID nejde vytvořit: {ex.Text}. Bezplatné Apple ID dovoluje 10 App ID za 7 dní.", ex);
                    }
                }
                var profile = await api.DownloadProfileAsync(teamId, appId.Id, ct);
                var profileInfo = ProvisioningProfile.Parse(profile);

                if (companion)
                {
                    progress?.Report((25, "Připravuji SideLoad pro iPhone…"));
                    Settings.Certificates.TryGetValue(teamId, out var shared);
                    MobileCompanion.InjectConfig(stored, signInput, MobileCompanion.BuildConfig(Settings, device, shared, teamId));
                }

                progress?.Report((28, "Podepisuji…"));
                await Zsign.SignAsync(zsign, new SignRequest
                {
                    InputIpa = signInput,
                    OutputIpa = signed,
                    Profile = profile,
                    NewBundleId = bundleId,
                    PrivateKeyPem = keyPem,
                    CertificateDer = certDer,
                    RemoveExtensions = Settings.RemoveExtensions,
                    RemoveWatch = Settings.RemoveWatchApp,
                }, ct);
                expires = profileInfo.ExpiresUtc < certExpires ? profileInfo.ExpiresUtc : certExpires;
            }
            else
            {
                if (string.IsNullOrEmpty(Settings.CustomP12Path) || !File.Exists(Settings.CustomP12Path))
                    throw new UserException("Vyber certifikát .p12 v záložce Účet.");
                if (string.IsNullOrEmpty(Settings.CustomProfilePath) || !File.Exists(Settings.CustomProfilePath))
                    throw new UserException("Vyber provisioning profil .mobileprovision v záložce Účet.");

                var profile = await File.ReadAllBytesAsync(Settings.CustomProfilePath, ct);
                var profileInfo = ProvisioningProfile.Parse(profile);
                if (profileInfo.Devices.Count > 0 && !profileInfo.Devices.Contains(device.Udid, StringComparer.OrdinalIgnoreCase))
                    Log.Write($"Varování: profil „{profileInfo.Name}“ neobsahuje UDID {device.Udid}, iPhone ho nejspíš odmítne.");
                if (profileInfo.ExpiresUtc < DateTime.UtcNow)
                    throw new UserException($"Provisioning profil „{profileInfo.Name}“ vypršel {profileInfo.ExpiresUtc.ToLocalTime():d}.");

                bundleId = profileInfo.IsWildcard ? info.BundleId : profileInfo.BundleId;
                teamId = profileInfo.TeamId;
                string? pw = null;
                try { pw = Settings.CustomP12PasswordEnc != null ? Secret.Unprotect(Settings.CustomP12PasswordEnc) : null; } catch { }

                if (companion)
                    MobileCompanion.InjectConfig(stored, signInput, MobileCompanion.BuildConfig(Settings, device, null, teamId));

                progress?.Report((28, "Podepisuji…"));
                await Zsign.SignAsync(zsign, new SignRequest
                {
                    InputIpa = signInput,
                    OutputIpa = signed,
                    Profile = profile,
                    NewBundleId = bundleId == info.BundleId ? null : bundleId,
                    P12Path = Settings.CustomP12Path,
                    P12Password = pw,
                    RemoveExtensions = Settings.RemoveExtensions,
                    RemoveWatch = Settings.RemoveWatchApp,
                }, ct);
                expires = profileInfo.ExpiresUtc;
            }

            progress?.Report((40, "Nahrávám do zařízení…"));
            await DeviceService.InstallAsync(device, signed, progress, ct);
            if (companion) await DeviceService.EnableWifiConnectionsAsync(device);
        }
        finally
        {
            try { File.Delete(signed); } catch { }
            if (companion) try { File.Delete(signInput); } catch { }
        }

        var app = Apps.FirstOrDefault(a => a.BundleId == bundleId && a.DeviceUdid == device.Udid);
        if (app == null)
        {
            app = new InstalledApp();
            Apps.Add(app);
        }
        app.Name = info.Name;
        app.Version = info.Version;
        app.OriginalBundleId = info.BundleId;
        app.BundleId = bundleId;
        app.DeviceUdid = device.Udid;
        app.DeviceName = device.Name;
        app.IpaPath = stored;
        app.IconPath = IpaIcon.ExtractTo(stored, Path.Combine(AppPaths.Data, "icons", SafeFile(bundleId) + ".png")) ?? app.IconPath;
        app.Mode = Settings.Mode;
        app.TeamId = teamId;
        app.InstalledUtc = DateTime.UtcNow;
        app.ExpiresUtc = expires;
        AppStore.Save(Apps);
        AppsChanged?.Invoke();
        Log.Write($"✔ {info.Name} nainstalováno, platí do {expires.ToLocalTime():d.M.yyyy HH:mm}.");
        return app;
    }

    public async Task RefreshAsync(InstalledApp app, IosDevice device, IUserPrompts prompts,
        IProgress<(int percent, string status)>? progress, CancellationToken ct)
    {
        if (!File.Exists(app.IpaPath))
            throw new UserException($"Původní .ipa pro {app.Name} chybí ({app.IpaPath}). Nainstaluj ji znovu.");
        Log.Write($"Obnovuji {app.Name}…");
        await InstallAsync(app.IpaPath, device, prompts, progress, ct);
    }

    public async Task RemoveAsync(InstalledApp app, IosDevice? device)
    {
        if (device != null && device.Udid == app.DeviceUdid)
        {
            await DeviceService.UninstallAsync(device, app.BundleId);
            Log.Write($"{app.Name} odinstalováno ze zařízení.");
        }
        Apps.Remove(app);
        AppStore.Save(Apps);
        if (!Apps.Any(a => a.IpaPath == app.IpaPath))
            try { File.Delete(app.IpaPath); } catch { }
        AppsChanged?.Invoke();
    }

    // ---------------- certificate ----------------

    private const string MachineName = "SideLoad";

    private async Task<(string keyPem, byte[] certDer, DateTime expires)> EnsureCertificateAsync(DeveloperApi api, string teamId, IUserPrompts prompts, CancellationToken ct)
    {
        var certs = await api.ListCertificatesAsync(teamId, ct);

        if (Settings.Certificates.TryGetValue(teamId, out var rec) && rec.ExpiresUtc > DateTime.UtcNow.AddDays(1)
            && certs.Any(c => SameSerial(c.SerialNumber, rec.SerialNumber) || (rec.CertificateId != "" && c.Id == rec.CertificateId)))
        {
            try
            {
                var key = Secret.UnprotectBytes(rec.PrivateKeyEnc);
                using var rsa = RSA.Create();
                rsa.ImportPkcs8PrivateKey(key, out _);
                return (rsa.ExportPkcs8PrivateKeyPem(), Convert.FromBase64String(rec.CertDerB64), rec.ExpiresUtc);
            }
            catch (CryptographicException)
            {
                Log.Write("Uložený klíč certifikátu nejde přečíst, vytvořím nový certifikát.");
            }
        }

        using var newKey = CreateKey(out var csr);
        (string Id, string Serial) created;
        try
        {
            created = await api.SubmitCsrAsync(teamId, csr, MachineName, ct);
        }
        catch (DeveloperApiException first)
        {
            Log.Write($"Nový certifikát nejde vytvořit ({first.Text}), ruším staré certifikáty SideLoad…");
            var ours = certs.Where(c => c.MachineName == MachineName).ToList();
            foreach (var c in ours) await api.RevokeCertificateAsync(teamId, c.SerialNumber, ct);
            try
            {
                created = await api.SubmitCsrAsync(teamId, csr, MachineName, ct);
            }
            catch (DeveloperApiException)
            {
                var others = certs.Where(c => c.MachineName != MachineName).ToList();
                if (others.Count == 0) throw;
                var names = string.Join(", ", others.Select(c => c.MachineName ?? c.Name));
                bool ok = await prompts.ConfirmAsync(
                    $"Tvůj účet už má maximální počet vývojářských certifikátů ({names}).\n\n" +
                    "Mám je zrušit a vytvořit nový pro SideLoad? Aplikace podepsané těmi certifikáty (např. přes AltStore/SideStore) přestanou fungovat.");
                if (!ok) throw new OperationCanceledException();
                foreach (var c in others) await api.RevokeCertificateAsync(teamId, c.SerialNumber, ct);
                created = await api.SubmitCsrAsync(teamId, csr, MachineName, ct);
            }
        }

        var list = await api.ListCertificatesAsync(teamId, ct);
        var cert = list.FirstOrDefault(c => SameSerial(c.SerialNumber, created.Serial) || c.Id == created.Id)
                   ?? throw new UserException("Nový certifikát se nepodařilo stáhnout.");
        var der = cert.Content ?? throw new UserException("Apple nevrátil obsah certifikátu.");
        var expires = CertificateFactory.NotAfter(der);

        Settings.Certificates[teamId] = new CertRecord
        {
            SerialNumber = cert.SerialNumber,
            CertificateId = cert.Id,
            CertDerB64 = Convert.ToBase64String(der),
            PrivateKeyEnc = Secret.Protect(newKey.ExportPkcs8PrivateKey()),
            ExpiresUtc = expires,
        };
        Settings.Save();
        Log.Write($"Vytvořen vývojářský certifikát (platí do {expires.ToLocalTime():d.M.yyyy}).");
        return (newKey.ExportPkcs8PrivateKeyPem(), der, expires);
    }

    /// <summary>The certificate this PC signs with for a team, for the iPhone app (key as PKCS#1 DER).</summary>
    public (CertRecord rec, byte[] keyPkcs1)? ExportCertificate(string teamId)
    {
        if (!Settings.Certificates.TryGetValue(teamId, out var rec)) return null;
        try
        {
            using var rsa = RSA.Create();
            rsa.ImportPkcs8PrivateKey(Secret.UnprotectBytes(rec.PrivateKeyEnc), out _);
            return (rec, rsa.ExportRSAPrivateKey());
        }
        catch { return null; }
    }

    /// <summary>The iPhone app made a new certificate (e.g. the old one was revoked): sign with it here too.</summary>
    public void ImportCertificate(string teamId, string certificateId, string serial, byte[] certDer, byte[] keyPkcs1, DateTime expiresUtc)
    {
        using var rsa = RSA.Create();
        rsa.ImportRSAPrivateKey(keyPkcs1, out _);
        Settings.Certificates[teamId] = new CertRecord
        {
            CertificateId = certificateId,
            SerialNumber = serial,
            CertDerB64 = Convert.ToBase64String(certDer),
            PrivateKeyEnc = Secret.Protect(rsa.ExportPkcs8PrivateKey()),
            ExpiresUtc = expiresUtc,
        };
        Settings.Save();
        Log.Write($"Převzat certifikát z iPhonu (platí do {expiresUtc.ToLocalTime():d.M.yyyy}).");
    }

    private static RSA CreateKey(out string csr)
    {
        var (key, pem) = CertificateFactory.CreateCsr();
        csr = pem;
        return key;
    }

    private static bool SameSerial(string a, string b) =>
        a.Length > 0 && b.Length > 0 &&
        string.Equals(a.TrimStart('0'), b.TrimStart('0'), StringComparison.OrdinalIgnoreCase);

    private static string AppIdName(string name)
    {
        var clean = Regex.Replace(name, "[^A-Za-z0-9 ]", "").Trim();
        if (clean.Length == 0) clean = "App";
        return ("SideLoad " + clean)[..Math.Min(50, ("SideLoad " + clean).Length)];
    }

    private static string SafeFile(string s) => Regex.Replace(s, @"[^A-Za-z0-9._-]", "_");
}
