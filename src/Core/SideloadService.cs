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
        if (teams.Count == 0) throw new UserException("This Apple ID has no developer team. Sign in once to Xcode or developer.apple.com and accept the terms.");
        var team = teams.FirstOrDefault(t => t.Id == Settings.TeamId) ?? teams[0];
        Settings.TeamId = team.Id;
        Settings.TeamName = team.Name;
        Settings.Save();
        Log.Write($"Team: {team.Name} ({team.Id}, {team.Type}).");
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
            throw new UserException("You're not signed in. Sign in with your Apple ID on the Account page.");
        Log.Write("Renewing Apple ID sign-in…");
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
                    ?? throw new UserException("zsign.exe not found. Set its path in Settings.");

        progress?.Report((2, "Reading .ipa…"));
        var info = Ipa.Read(ipaPath);
        Log.Write($"Installing {info.Name} {info.Version} ({info.BundleId}) to {device.Name}.");
        if (Ipa.IsEncrypted(ipaPath, info))
            throw new UserException($"{info.Name}: this .ipa is encrypted (taken straight from the App Store), so iOS won't run it re-signed. Use a decrypted .ipa.");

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
                progress?.Report((5, "Signing in to Apple ID…"));
                var session = await EnsureSessionAsync(prompts, ct);
                var api = new DeveloperApi(Anisette, session);
                teamId = Settings.TeamId ?? throw new UserException("No team selected. Sign in again.");

                progress?.Report((10, "Registering device…"));
                var devices = await api.ListDevicesAsync(teamId, ct);
                if (!devices.Any(d => string.Equals(d.Udid, device.Udid, StringComparison.OrdinalIgnoreCase)))
                {
                    await api.RegisterDeviceAsync(teamId, device.Udid, device.Name, ct);
                    Log.Write($"Device {device.Name} registered.");
                }

                progress?.Report((15, "Preparing certificate…"));
                var (keyPem, certDer, certExpires) = await EnsureCertificateAsync(api, teamId, prompts, ct);

                progress?.Report((20, "Preparing App ID and profile…"));
                bundleId = Settings.KeepOriginalBundleId ? info.BundleId : $"{info.BundleId}.{teamId}";
                var appIds = await api.ListAppIdsAsync(teamId, ct);
                var appId = appIds.FirstOrDefault(a => string.Equals(a.Identifier, bundleId, StringComparison.OrdinalIgnoreCase));
                if (appId == null)
                {
                    try
                    {
                        appId = await api.AddAppIdAsync(teamId, bundleId, AppIdName(info.Name), ct);
                        Log.Write($"Created App ID {bundleId}.");
                    }
                    catch (DeveloperApiException ex)
                    {
                        throw new UserException($"Can't create App ID: {ex.Text}. A free Apple ID allows 10 App IDs per 7 days.", ex);
                    }
                }
                var (profile, profileId) = await api.DownloadProfileWithIdAsync(teamId, appId.Id, ct);
                var profileInfo = ProvisioningProfile.Parse(profile);
                if (!Fits(profileInfo, device.Udid, certDer) && profileId != null)
                {
                    // e.g. the App ID was made for another device: its profile lacks this device or certificate
                    Log.Write($"The profile for {bundleId} was made for another device or certificate; asking Apple for a new one.");
                    try { await api.DeleteProfileAsync(teamId, profileId, ct); } catch (Exception ex) { Log.Write($"Can't delete the old profile: {ex.Message}"); }
                    profile = await api.DownloadProfileAsync(teamId, appId.Id, ct);
                    profileInfo = ProvisioningProfile.Parse(profile);
                }
                if (!Fits(profileInfo, device.Udid, certDer))
                    throw new UserException($"Apple's profile doesn't include {device.Name} or the signing certificate. Try again in a minute.");

                if (companion)
                {
                    progress?.Report((25, "Preparing SideLoad for iPhone…"));
                    Settings.Certificates.TryGetValue(teamId, out var shared);
                    MobileCompanion.InjectConfig(stored, signInput, MobileCompanion.BuildConfig(Settings, device, shared, teamId));
                }

                progress?.Report((28, "Signing…"));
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
                    throw new UserException("Choose a .p12 certificate on the Account page.");
                if (string.IsNullOrEmpty(Settings.CustomProfilePath) || !File.Exists(Settings.CustomProfilePath))
                    throw new UserException("Choose a .mobileprovision profile on the Account page.");

                var profile = await File.ReadAllBytesAsync(Settings.CustomProfilePath, ct);
                var profileInfo = ProvisioningProfile.Parse(profile);
                if (profileInfo.Devices.Count > 0 && !profileInfo.Devices.Contains(device.Udid, StringComparer.OrdinalIgnoreCase))
                    Log.Write($"Warning: profile “{profileInfo.Name}” doesn't contain UDID {device.Udid}; the iPhone will probably reject it.");
                if (profileInfo.ExpiresUtc < DateTime.UtcNow)
                    throw new UserException($"Provisioning profile “{profileInfo.Name}” expired {profileInfo.ExpiresUtc.ToLocalTime():d}.");

                bundleId = profileInfo.IsWildcard ? info.BundleId : profileInfo.BundleId;
                teamId = profileInfo.TeamId;
                string? pw = null;
                try { pw = Settings.CustomP12PasswordEnc != null ? Secret.Unprotect(Settings.CustomP12PasswordEnc) : null; } catch { }

                if (companion)
                    MobileCompanion.InjectConfig(stored, signInput, MobileCompanion.BuildConfig(Settings, device, null, teamId));

                progress?.Report((28, "Signing…"));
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

            progress?.Report((40, "Uploading to device…"));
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
        Log.Write($"✔ {info.Name} installed, valid until {expires.ToLocalTime():d.M.yyyy HH:mm}.");
        return app;
    }

    public async Task RefreshAsync(InstalledApp app, IosDevice device, IUserPrompts prompts,
        IProgress<(int percent, string status)>? progress, CancellationToken ct)
    {
        if (!File.Exists(app.IpaPath))
            throw new UserException($"The original .ipa for {app.Name} is missing ({app.IpaPath}). Install it again.");
        Log.Write($"Refreshing {app.Name}…");
        await InstallAsync(app.IpaPath, device, prompts, progress, ct);
    }

    // ---------------- kept in step with the iPhone app ----------------

    /// <summary>
    /// The iPhone app installed or refreshed something on its own. Adds or updates the record, stores the
    /// unsigned .ipa when the phone sent one, so this PC can refresh the app too.
    /// </summary>
    public bool SyncFromPhone(PhoneApp p, string? ipaFile)
    {
        var app = Apps.FirstOrDefault(a => string.Equals(a.BundleId, p.BundleId, StringComparison.OrdinalIgnoreCase)
                                           && string.Equals(a.DeviceUdid, p.Udid, StringComparison.OrdinalIgnoreCase));
        if (app == null && ipaFile == null) throw new UserException($"The computer doesn't have {p.Name} yet; send its .ipa.");
        bool added = app == null;
        app ??= new InstalledApp { Mode = SigningMode.AppleId };
        if (added) Apps.Add(app);

        if (ipaFile != null)
        {
            var original = p.OriginalBundleId.Length > 0 ? p.OriginalBundleId : p.BundleId;
            var stored = Path.Combine(AppPaths.Ipas, SafeFile(original) + ".ipa");
            File.Copy(ipaFile, stored, true);
            app.IpaPath = stored;
            app.IconPath = IpaIcon.ExtractTo(stored, Path.Combine(AppPaths.Data, "icons", SafeFile(p.BundleId) + ".png")) ?? app.IconPath;
        }
        app.Name = p.Name.Length > 0 ? p.Name : app.Name;
        app.Version = p.Version.Length > 0 ? p.Version : app.Version;
        app.OriginalBundleId = p.OriginalBundleId.Length > 0 ? p.OriginalBundleId : app.OriginalBundleId;
        app.BundleId = p.BundleId;
        app.DeviceUdid = p.Udid;
        if (p.DeviceName.Length > 0) app.DeviceName = p.DeviceName;
        app.TeamId = p.TeamId ?? app.TeamId;
        if (p.ExpiresUtc > app.ExpiresUtc || ipaFile != null)
        {
            app.InstalledUtc = p.InstalledUtc;
            app.ExpiresUtc = p.ExpiresUtc;
        }
        AppStore.Save(Apps);
        AppsChanged?.Invoke();
        Log.Write(added ? $"{app.Name}: added from SideLoad on iPhone." : $"{app.Name}: updated from SideLoad on iPhone (valid until {app.ExpiresUtc.ToLocalTime():d.M.yyyy HH:mm}).");
        return added;
    }

    /// <summary>The iPhone app uninstalled it: remove the record (and its .ipa), leave the device alone.</summary>
    public bool Forget(string bundleId, string udid)
    {
        var app = Apps.FirstOrDefault(a => string.Equals(a.BundleId, bundleId, StringComparison.OrdinalIgnoreCase)
                                           && string.Equals(a.DeviceUdid, udid, StringComparison.OrdinalIgnoreCase));
        if (app == null) return false;
        Apps.Remove(app);
        AppStore.Save(Apps);
        if (!Apps.Any(a => a.IpaPath == app.IpaPath)) try { File.Delete(app.IpaPath); } catch { }
        AppsChanged?.Invoke();
        Log.Write($"{app.Name}: removed on the iPhone.");
        return true;
    }

    public async Task RemoveAsync(InstalledApp app, IosDevice? device)
    {
        if (device != null && device.Udid == app.DeviceUdid)
        {
            await DeviceService.UninstallAsync(device, app.BundleId);
            Log.Write($"{app.Name} uninstalled from the device.");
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
                Log.Write("Can't read the saved certificate key; creating a new certificate.");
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
            Log.Write($"Can't create a new certificate ({first.Text}); revoking old SideLoad certificates…");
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
                    $"Your account already has the maximum number of development certificates ({names}).\n\n" +
                    "Revoke them and create a new one for SideLoad? Apps signed with those certificates (e.g. via AltStore/SideStore) will stop working.");
                if (!ok) throw new OperationCanceledException();
                foreach (var c in others) await api.RevokeCertificateAsync(teamId, c.SerialNumber, ct);
                created = await api.SubmitCsrAsync(teamId, csr, MachineName, ct);
            }
        }

        var list = await api.ListCertificatesAsync(teamId, ct);
        var cert = list.FirstOrDefault(c => SameSerial(c.SerialNumber, created.Serial) || c.Id == created.Id)
                   ?? throw new UserException("Couldn't download the new certificate.");
        var der = cert.Content ?? throw new UserException("Apple returned no certificate content.");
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
        Log.Write($"Created a development certificate (valid until {expires.ToLocalTime():d.M.yyyy}).");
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
        Log.Write($"Took over the certificate from the iPhone (valid until {expiresUtc.ToLocalTime():d.M.yyyy}).");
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

    /// <summary>Made for this device and this signing certificate?</summary>
    private static bool Fits(ProfileInfo p, string udid, byte[] certDer) =>
        (p.Devices.Count == 0 || p.Devices.Any(d => string.Equals(d, udid, StringComparison.OrdinalIgnoreCase)))
        && (p.Certificates is not { Count: > 0 } || p.Certificates.Any(c => c.AsSpan().SequenceEqual(certDer)));

    private static string AppIdName(string name)
    {
        var clean = Regex.Replace(name, "[^A-Za-z0-9 ]", "").Trim();
        if (clean.Length == 0) clean = "App";
        return ("SideLoad " + clean)[..Math.Min(50, ("SideLoad " + clean).Length)];
    }

    private static string SafeFile(string s) => Regex.Replace(s, @"[^A-Za-z0-9._-]", "_");
}

/// <summary>An app as the iPhone app reports it (see CompanionServer /api/sync).</summary>
public sealed record PhoneApp(string Udid, string DeviceName, string BundleId, string OriginalBundleId, string Name,
                              string Version, string? TeamId, DateTime InstalledUtc, DateTime ExpiresUtc);
