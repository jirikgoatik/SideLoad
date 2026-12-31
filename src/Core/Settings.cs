using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace SideLoad.Core;

public static class AppPaths
{
    /// <summary>Data folder: %APPDATA%\SideLoad, or the folder in env SIDELOAD_DATA (used for tests).</summary>
    public static string Data { get; } = InitData();

    public static string SettingsFile => Path.Combine(Data, "settings.json");
    public static string AppsFile => Path.Combine(Data, "apps.json");
    public static string Ipas => Dir("ipas");
    public static string Downloads => Dir("downloads");
    public static string Temp => Dir("temp");
    public static string LogFile => Path.Combine(Data, "sideload.log");

    private static string InitData()
    {
        var env = Environment.GetEnvironmentVariable("SIDELOAD_DATA");
        var dir = !string.IsNullOrWhiteSpace(env)
            ? env
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "SideLoad");
        Directory.CreateDirectory(dir);
        return dir;
    }

    private static string Dir(string name)
    {
        var d = Path.Combine(Data, name);
        Directory.CreateDirectory(d);
        return d;
    }

    /// <summary>Finds zsign.exe: the settings override, next to the app, or in the repo's tools folder.</summary>
    public static string? FindZsign(string? overridePath)
    {
        if (!string.IsNullOrWhiteSpace(overridePath) && File.Exists(overridePath)) return overridePath;
        var baseDir = AppContext.BaseDirectory;
        string[] candidates =
        {
            Path.Combine(baseDir, "tools", "zsign", "zsign.exe"),
            Path.Combine(baseDir, "zsign.exe"),
        };
        foreach (var c in candidates) if (File.Exists(c)) return c;
        // development layout: SideLoad\src\bin\<cfg>\net8.0-windows\ → SideLoad\tools\zsign
        var dir = new DirectoryInfo(baseDir);
        for (int i = 0; i < 6 && dir != null; i++, dir = dir.Parent)
        {
            var p = Path.Combine(dir.FullName, "tools", "zsign", "zsign.exe");
            if (File.Exists(p)) return p;
        }
        return null;
    }
}

/// <summary>Windows DPAPI wrapper: secrets are readable only by the current Windows user.</summary>
public static class Secret
{
    private static readonly byte[] Entropy = Encoding.UTF8.GetBytes("SideLoad.v1");

    public static string Protect(byte[] data) =>
        Convert.ToBase64String(ProtectedData.Protect(data, Entropy, DataProtectionScope.CurrentUser));

    public static string Protect(string text) => Protect(Encoding.UTF8.GetBytes(text));

    public static byte[] UnprotectBytes(string b64) =>
        ProtectedData.Unprotect(Convert.FromBase64String(b64), Entropy, DataProtectionScope.CurrentUser);

    public static string Unprotect(string b64) => Encoding.UTF8.GetString(UnprotectBytes(b64));
}

public enum SigningMode { AppleId, CustomCertificate }

public sealed class AnisetteIdentity
{
    public string Identifier { get; set; } = "";   // base64 of 16 random bytes
    public string? AdiPbEnc { get; set; }           // DPAPI-protected provisioning blob
    public string ServerUrl { get; set; } = "";
    public string? ClientInfo { get; set; }
}

public sealed class CertRecord
{
    public string SerialNumber { get; set; } = "";
    public string CertificateId { get; set; } = "";
    public string CertDerB64 { get; set; } = "";
    public string PrivateKeyEnc { get; set; } = "";  // DPAPI-protected PKCS#8
    public DateTime ExpiresUtc { get; set; }
}

public sealed class Settings
{
    public SigningMode Mode { get; set; } = SigningMode.AppleId;

    // Apple ID
    public string AppleId { get; set; } = "";
    public string? PasswordEnc { get; set; }
    public bool RememberPassword { get; set; } = true;
    public string? TeamId { get; set; }
    public string? TeamName { get; set; }
    public Dictionary<string, CertRecord> Certificates { get; set; } = new();

    // Anisette
    public const string DefaultClientInfo = "<MacBookPro17,1> <Mac OS X;27.2.1;26B131> <com.apple.AuthKit/1 (com.apple.akd/1.0)>";
    public const string DefaultClientUserAgent = "akd/1.0 CFNetwork/3896.200.61 Darwin/27.2.0";
    // defaults of earlier versions: replaced on load, values the user chose stay
    private const string OldClientInfo = "<Mac14,15> <Mac OS X;27.0.1;26A434> <com.apple.AuthKit/1 (com.apple.akd/1.0)>";
    private const string OldClientUserAgent = "akd/1.0 CFNetwork/3896.100.1.1.1 Darwin/27.0.0";

    // Mac-ADI ("kind 2") server: Android-ADI servers fail with -29003 since 2026-11-20.
    public string AnisetteUrl { get; set; } = "https://new.ani.sidestore.io";
    public string? ClientInfo { get; set; } = DefaultClientInfo;
    public string? ClientUserAgent { get; set; } = DefaultClientUserAgent;
    public AnisetteIdentity? Anisette { get; set; }

    // Own certificate
    public string? CustomP12Path { get; set; }
    public string? CustomP12PasswordEnc { get; set; }
    public string? CustomProfilePath { get; set; }

    // Options
    public bool RemoveExtensions { get; set; } = true;
    public bool RemoveWatchApp { get; set; } = true;
    public bool KeepOriginalBundleId { get; set; }
    public bool AutoRefresh { get; set; } = true;
    public int RefreshDaysBefore { get; set; } = 2;
    public string? ZsignPath { get; set; }
    public List<string> Sources { get; set; } = new();

    // iPhone app link (the PC answers the SideLoad iPhone app on the local network)
    public bool CompanionServer { get; set; } = true;
    public int CompanionPort { get; set; } = 51888;
    public string? CompanionTokenEnc { get; set; }

    private static readonly JsonSerializerOptions Json = new()
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() },
    };

    public static Settings Load()
    {
        try
        {
            if (File.Exists(AppPaths.SettingsFile))
            {
                var s = JsonSerializer.Deserialize<Settings>(File.ReadAllText(AppPaths.SettingsFile), Json) ?? new();
                if (s.ClientInfo == OldClientInfo) s.ClientInfo = DefaultClientInfo;
                if (s.ClientUserAgent == OldClientUserAgent) s.ClientUserAgent = DefaultClientUserAgent;
                return s;
            }
        }
        catch (Exception ex)
        {
            Log.Write($"Can't load settings ({ex.Message}), using defaults.");
        }
        return new Settings();
    }

    private static readonly object SaveLock = new();

    public void Save()
    {
        lock (SaveLock)
        {
            var tmp = AppPaths.SettingsFile + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(this, Json));
            File.Move(tmp, AppPaths.SettingsFile, true);
        }
    }

    public string? GetPassword()
    {
        try { return PasswordEnc == null ? null : Secret.Unprotect(PasswordEnc); }
        catch { return null; }
    }
}

public sealed class InstalledApp
{
    public string Name { get; set; } = "";
    public string Version { get; set; } = "";
    public string OriginalBundleId { get; set; } = "";
    public string BundleId { get; set; } = "";
    public string DeviceUdid { get; set; } = "";
    public string DeviceName { get; set; } = "";
    public string IpaPath { get; set; } = "";        // stored unsigned copy, used for refresh
    public string? IconPath { get; set; }
    public SigningMode Mode { get; set; }
    public string? TeamId { get; set; }
    public DateTime InstalledUtc { get; set; }
    public DateTime ExpiresUtc { get; set; }

    [JsonIgnore] public TimeSpan Remaining => ExpiresUtc - DateTime.UtcNow;
}

public static class AppStore
{
    private static readonly JsonSerializerOptions Json = new()
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() },
    };

    public static List<InstalledApp> Load()
    {
        try
        {
            if (File.Exists(AppPaths.AppsFile))
                return JsonSerializer.Deserialize<List<InstalledApp>>(File.ReadAllText(AppPaths.AppsFile), Json) ?? new();
        }
        catch (Exception ex)
        {
            Log.Write($"Can't load the app list: {ex.Message}");
        }
        return new();
    }

    private static readonly object SaveLock = new();

    public static void Save(IEnumerable<InstalledApp> apps)
    {
        lock (SaveLock)
        {
            var tmp = AppPaths.AppsFile + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(apps.ToList(), Json));
            File.Move(tmp, AppPaths.AppsFile, true);
        }
    }
}

public static class Log
{
    public static event Action<string>? Line;
    private static readonly object Lock = new();

    public static void Write(string message)
    {
        var line = $"{DateTime.Now:HH:mm:ss}  {message}";
        lock (Lock)
        {
            try { File.AppendAllText(AppPaths.LogFile, $"{DateTime.Now:yyyy-MM-dd} {line}{Environment.NewLine}"); } catch { }
        }
        Line?.Invoke(line);
    }
}

/// <summary>An error whose message is meant for the user (Czech).</summary>
public class UserException(string message, Exception? inner = null) : Exception(message, inner);
