using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Cryptography.X509Certificates;
using System.ServiceProcess;
using SideLoad.Core;

namespace SideLoad.Device;

/// <summary>
/// Installs only Apple's iPhone USB driver + usbmuxd service ("Apple Mobile Device Support"), without iTunes
/// or the Apple Devices app. Apple does not offer that package on its own, so the official iTunes installer is
/// downloaded from apple.com, its Apple signature checked, and only AppleMobileDeviceSupport64.msi is extracted and installed.
/// </summary>
public static class DriverInstaller
{
    public const string AppleDownloadUrl = "https://www.apple.com/itunes/download/win64";
    private const string ServiceName = "Apple Mobile Device Service";

    public static bool IsServiceInstalled()
    {
        try { return ServiceController.GetServices().Any(s => s.ServiceName == ServiceName || s.DisplayName == ServiceName); }
        catch { return false; }
    }

    /// <summary>True when the Store app "Apple Devices" (or Store iTunes) is installed; its packaged driver conflicts with the MSI one.</summary>
    public static bool IsStoreAppleDevicesInstalled()
    {
        var packages = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Packages");
        try
        {
            return Directory.Exists(packages) && Directory.EnumerateDirectories(packages)
                .Select(Path.GetFileName)
                .Any(n => n != null && (n.StartsWith("AppleInc.AppleDevices", StringComparison.OrdinalIgnoreCase)
                                     || n.StartsWith("AppleInc.iTunes", StringComparison.OrdinalIgnoreCase)));
        }
        catch { return false; }
    }

    public static async Task<long?> GetDownloadSizeAsync(CancellationToken ct)
    {
        using var req = new HttpRequestMessage(HttpMethod.Head, AppleDownloadUrl);
        using var resp = await Apple.Http.Client.SendAsync(req, ct);
        return resp.Content.Headers.ContentLength;
    }

    public static async Task InstallAsync(IProgress<(int percent, string status)>? progress, CancellationToken ct)
    {
        var work = Path.Combine(AppPaths.Temp, "driver");
        Directory.CreateDirectory(work);
        var setup = Path.Combine(work, "iTunes64Setup.exe");
        var extracted = Path.Combine(work, "extracted");
        try
        {
            // 1) download the official installer (resumes a finished earlier download if it is still valid)
            if (!File.Exists(setup) || !IsSignedByApple(setup))
                await DownloadAsync(setup, progress, ct);

            progress?.Report((80, "Verifying Apple's signature…"));
            if (!IsSignedByApple(setup))
                throw new UserException("The downloaded installer has no valid Apple Inc. signature. Installation stopped.");

            // 2) extract only — nothing gets installed by this step
            progress?.Report((84, "Extracting driver…"));
            if (Directory.Exists(extracted)) Directory.Delete(extracted, true);
            Directory.CreateDirectory(extracted);
            var (code, _) = await Zsign.RunAsync(setup, new[] { "/extract", extracted }, ct);
            var msi = Directory.EnumerateFiles(extracted, "AppleMobileDeviceSupport64.msi", SearchOption.AllDirectories).FirstOrDefault()
                      ?? throw new UserException($"AppleMobileDeviceSupport64.msi not found in Apple's installer (code {code}).");
            if (!IsSignedByApple(msi))
                throw new UserException("The driver package has no valid Apple Inc. signature. Installation stopped.");

            // 3) install the MSI (Windows asks for administrator rights)
            progress?.Report((90, "Installing driver – confirm the Windows permission prompt…"));
            var psi = new ProcessStartInfo("msiexec.exe")
            {
                UseShellExecute = true,
                Verb = "runas",
                ArgumentList = { "/i", msi, "/passive", "/norestart" },
            };
            Process? p;
            try { p = Process.Start(psi); }
            catch (Win32Exception ex) when (ex.NativeErrorCode == 1223)
            {
                throw new OperationCanceledException("Administrator permission was not granted.");
            }
            if (p == null) throw new UserException("Can't start the driver installer.");
            await p.WaitForExitAsync(ct);
            if (p.ExitCode is not (0 or 3010 or 1641))
                throw new UserException($"Driver installation ended with code {p.ExitCode}." + (p.ExitCode == 1602 ? " (cancelled)" : ""));

            progress?.Report((97, "Starting service…"));
            await StartServiceAsync(ct);
            progress?.Report((100, "Driver installed"));
            Log.Write("iPhone driver (Apple Mobile Device Support) installed." + (p.ExitCode != 0 ? " Windows recommends a restart." : ""));
        }
        finally
        {
            try { if (Directory.Exists(extracted)) Directory.Delete(extracted, true); } catch { }
            try { File.Delete(setup); } catch { }
        }
    }

    private static async Task DownloadAsync(string target, IProgress<(int percent, string status)>? progress, CancellationToken ct)
    {
        Log.Write("Downloading Apple's installer for the iPhone driver…");
        using var resp = await Apple.Http.Client.GetAsync(AppleDownloadUrl, HttpCompletionOption.ResponseHeadersRead, ct);
        var host = resp.RequestMessage?.RequestUri?.Host ?? "";
        if (!host.EndsWith(".apple.com", StringComparison.OrdinalIgnoreCase))
            throw new UserException($"Download redirected outside apple.com ({host}). Stopped.");
        if (!resp.IsSuccessStatusCode) throw new UserException($"Download from Apple failed ({(int)resp.StatusCode}).");

        long total = resp.Content.Headers.ContentLength ?? 0;
        var tmp = target + ".part";
        await using (var input = await resp.Content.ReadAsStreamAsync(ct))
        await using (var output = File.Create(tmp))
        {
            var buffer = new byte[1 << 17];
            long done = 0;
            int read;
            var sw = Stopwatch.StartNew();
            while ((read = await input.ReadAsync(buffer, ct)) > 0)
            {
                await output.WriteAsync(buffer.AsMemory(0, read), ct);
                done += read;
                if (total > 0 && sw.ElapsedMilliseconds > 200)
                {
                    sw.Restart();
                    progress?.Report(((int)(done * 78 / total), $"Downloading from Apple… {done / 1048576.0:0} / {total / 1048576.0:0} MB"));
                }
            }
        }
        File.Move(tmp, target, true);
    }

    private static async Task StartServiceAsync(CancellationToken ct)
    {
        for (int i = 0; i < 20 && !ct.IsCancellationRequested; i++)
        {
            try
            {
                using var sc = new ServiceController(ServiceName);
                if (sc.Status == ServiceControllerStatus.Running) return;
            }
            catch { }
            if (DeviceService.IsUsbmuxdRunning()) return;
            await Task.Delay(1000, ct);
        }
    }

    // ---------- Authenticode ----------

    /// <summary>File has a valid Authenticode signature (WinVerifyTrust) and the signer is Apple Inc.</summary>
    public static bool IsSignedByApple(string path)
    {
        if (!File.Exists(path) || !VerifyTrust(path)) return false;
        try
        {
#pragma warning disable SYSLIB0057
            using var cert = new X509Certificate2(X509Certificate.CreateFromSignedFile(path));
#pragma warning restore SYSLIB0057
            return cert.GetNameInfo(X509NameType.SimpleName, false) == "Apple Inc."
                   || cert.Subject.Contains("O=Apple Inc.", StringComparison.Ordinal);
        }
        catch { return false; }
    }

    internal static bool VerifyTrust(string path)
    {
        var file = new WINTRUST_FILE_INFO
        {
            cbStruct = (uint)Marshal.SizeOf<WINTRUST_FILE_INFO>(),
            pcwszFilePath = path,
        };
        var filePtr = Marshal.AllocHGlobal(Marshal.SizeOf<WINTRUST_FILE_INFO>());
        try
        {
            Marshal.StructureToPtr(file, filePtr, false);
            var data = new WINTRUST_DATA
            {
                cbStruct = (uint)Marshal.SizeOf<WINTRUST_DATA>(),
                dwUIChoice = 2,            // WTD_UI_NONE
                fdwRevocationChecks = 0,   // WTD_REVOKE_NONE
                dwUnionChoice = 1,         // WTD_CHOICE_FILE
                pFile = filePtr,
                dwStateAction = 0,
                dwProvFlags = 0x00000080,  // WTD_CACHE_ONLY_URL_RETRIEVAL
            };
            var action = new Guid("00AAC56B-CD44-11d0-8CC2-00C04FC295EE"); // WINTRUST_ACTION_GENERIC_VERIFY_V2
            return WinVerifyTrust(IntPtr.Zero, ref action, ref data) == 0;
        }
        finally
        {
            Marshal.FreeHGlobal(filePtr);
        }
    }

    [DllImport("wintrust.dll", CharSet = CharSet.Unicode)]
    private static extern int WinVerifyTrust(IntPtr hwnd, ref Guid action, ref WINTRUST_DATA data);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct WINTRUST_FILE_INFO
    {
        public uint cbStruct;
        [MarshalAs(UnmanagedType.LPWStr)] public string pcwszFilePath;
        public IntPtr hFile;
        public IntPtr pgKnownSubject;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct WINTRUST_DATA
    {
        public uint cbStruct;
        public IntPtr pPolicyCallbackData;
        public IntPtr pSIPClientData;
        public uint dwUIChoice;
        public uint fdwRevocationChecks;
        public uint dwUnionChoice;
        public IntPtr pFile;
        public uint dwStateAction;
        public IntPtr hWVTStateData;
        public IntPtr pwszURLReference;
        public uint dwProvFlags;
        public uint dwUIContext;
        public IntPtr pSignatureSettings;
    }
}
