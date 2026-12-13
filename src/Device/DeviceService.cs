using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text;
using iMobileDevice;
using iMobileDevice.Afc;
using iMobileDevice.iDevice;
using iMobileDevice.InstallationProxy;
using iMobileDevice.Lockdown;
using iMobileDevice.Misagent;
using iMobileDevice.Plist;
using SideLoad.Core;

namespace SideLoad.Device;

public sealed record IosDevice(string Udid, string Name, string Model, string IosVersion, bool Network)
{
    public string Display => $"{Name}  ·  iOS {IosVersion}{(Network ? "  ·  Wi-Fi" : "")}";
}

public sealed record DeviceApp(string BundleId, string Name, string Version);

/// <summary>Talks to iPhones/iPads through Apple's usbmuxd (Apple Mobile Device Service) using libimobiledevice.</summary>
public static class DeviceService
{
    private const string Label = "SideLoad";
    private static bool _loaded;
    private static readonly object LoadLock = new();
    private static readonly SemaphoreSlim DeviceLock = new(1, 1);

    private static ILibiMobileDevice Lib
    {
        get
        {
            lock (LoadLock)
            {
                if (!_loaded)
                {
                    NativeLibraries.Load();
                    _loaded = true;
                }
            }
            return LibiMobileDevice.Instance;
        }
    }

    /// <summary>Apple's usbmuxd listens on 127.0.0.1:27015 when iTunes / Apple Devices is installed and running.</summary>
    public static bool IsUsbmuxdRunning()
    {
        try
        {
            using var c = new TcpClient();
            var task = c.ConnectAsync("127.0.0.1", 27015);
            return task.Wait(800) && c.Connected;
        }
        catch { return false; }
    }

    public static Task<List<IosDevice>> ListAsync() => Task.Run(async () =>
    {
        await DeviceLock.WaitAsync();
        try { return ListCore(); }
        finally { DeviceLock.Release(); }
    });

    private static List<IosDevice> ListCore()
    {
        var result = new List<IosDevice>();
        if (!IsUsbmuxdRunning()) return result;

        var lib = Lib;
        IntPtr listPtr = IntPtr.Zero; int count = 0;
        var err = lib.iDevice.idevice_get_device_list_extended(ref listPtr, ref count);
        if (err != iDeviceError.Success || listPtr == IntPtr.Zero) return result;
        var seen = new Dictionary<string, bool>();
        try
        {
            for (int i = 0; i < count; i++)
            {
                var infoPtr = Marshal.ReadIntPtr(listPtr, i * IntPtr.Size);
                if (infoPtr == IntPtr.Zero) continue;
                var info = Marshal.PtrToStructure<iDeviceInfo>(infoPtr);
                var udid = Marshal.PtrToStringAnsi(info.udid) ?? "";
                bool network = info.conn_type == iDeviceConnectionType.Network;
                if (udid.Length == 0) continue;
                if (seen.TryGetValue(udid, out var wasNetwork))
                {
                    if (!wasNetwork || network) continue; // prefer USB entry
                    result.RemoveAll(d => d.Udid == udid);
                }
                seen[udid] = network;
                result.Add(Describe(udid, network));
            }
        }
        finally
        {
            lib.iDevice.idevice_device_list_extended_free(listPtr);
        }
        return result;
    }

    private static readonly Dictionary<string, IosDevice> Cache = new();

    private static IosDevice Describe(string udid, bool network)
    {
        var key = udid + (network ? "/net" : "/usb");
        if (Cache.TryGetValue(key, out var cached)) return cached;
        try
        {
            using var dev = Open(udid, network);
            using var lockdown = Lockdown(dev);
            string name = GetString(lockdown, "DeviceName") ?? "iPhone";
            string model = GetString(lockdown, "ProductType") ?? "";
            string ver = GetString(lockdown, "ProductVersion") ?? "?";
            return Cache[key] = new IosDevice(udid, name, model, ver, network);
        }
        catch (Exception ex)
        {
            Log.Write($"Device {udid}: {ex.Message}");
            return new IosDevice(udid, "Device (doesn't trust this PC)", "", "?", network);
        }
    }

    private static iDeviceHandle Open(string udid, bool network)
    {
        var opts = network ? (int)iDeviceOptions.LookupNetwork : (int)iDeviceOptions.LookupUsbmux;
        var err = Lib.iDevice.idevice_new_with_options(out var dev, udid, opts);
        if (err != iDeviceError.Success || dev.IsInvalid)
        {
            // try any connection
            err = Lib.iDevice.idevice_new_with_options(out dev, udid, (int)(iDeviceOptions.LookupUsbmux | iDeviceOptions.LookupNetwork));
            if (err != iDeviceError.Success) throw new UserException($"Can't open the device ({err}). Is it connected?");
        }
        return dev;
    }

    private static LockdownClientHandle Lockdown(iDeviceHandle dev)
    {
        var err = Lib.Lockdown.lockdownd_client_new_with_handshake(dev, out var client, Label);
        if (err == LockdownError.Success) return client;
        client?.Dispose();

        if (err is LockdownError.PasswordProtected or LockdownError.PairingDialogResponsePending
            or LockdownError.InvalidHostId or LockdownError.UserDeniedPairing or LockdownError.InvalidPairRecord or LockdownError.SslError)
        {
            // Ask the device to trust this computer.
            if (Lib.Lockdown.lockdownd_client_new(dev, out var plain, Label) == LockdownError.Success)
            {
                using (plain) Lib.Lockdown.lockdownd_pair(plain, LockdownPairRecordHandle.Zero);
            }
            throw new UserException("Unlock the iPhone and confirm “Trust This Computer”, then try again.");
        }
        throw new UserException($"Connecting to the iPhone failed ({err}).");
    }

    private static string? GetString(LockdownClientHandle client, string key)
    {
        if (Lib.Lockdown.lockdownd_get_value(client, null, key, out var node) != LockdownError.Success) return null;
        using (node)
        {
            if (node.IsInvalid) return null;
            Lib.Plist.plist_get_string_val(node, out var val);
            return val;
        }
    }

    /// <summary>
    /// Turns on Wi-Fi connections for this device (what "Sync over Wi-Fi" does), so the PC can refresh apps
    /// when the iPhone app asks over the network without a cable. Failure is not fatal.
    /// </summary>
    public static Task EnableWifiConnectionsAsync(IosDevice device) => Task.Run(async () =>
    {
        await DeviceLock.WaitAsync();
        try
        {
            using var dev = Open(device.Udid, device.Network);
            using var lockdown = Lockdown(dev);
            var value = Lib.Plist.plist_new_bool((char)1);
            var err = Lib.Lockdown.lockdownd_set_value(lockdown, "com.apple.mobile.wireless_lockdown", "EnableWifiConnections", value);
            value.SetHandleAsInvalid(); // lockdownd_set_value takes ownership of the node
            Log.Write(err == LockdownError.Success ? "Wi-Fi sync turned on (the PC can refresh without a cable)." : $"Can't turn on Wi-Fi sync ({err}).");
            // Wi-Fi debugging (what Xcode / iloader turn on): newer iOS only starts services over the
            // network (the iPhone app's LocalDevVPN path) when this is set.
            var dbg = Lib.Plist.plist_new_bool((char)1);
            var err2 = Lib.Lockdown.lockdownd_set_value(lockdown, "com.apple.mobile.wireless_lockdown", "EnableWifiDebugging", dbg);
            dbg.SetHandleAsInvalid();
            Log.Write(err2 == LockdownError.Success ? "Wi-Fi debugging turned on." : $"Can't turn on Wi-Fi debugging ({err2}).");
        }
        catch (Exception ex) { Log.Write($"Can't turn on Wi-Fi sync: {ex.Message}"); }
        finally { DeviceLock.Release(); }
    });

    /// <summary>Uploads a signed .ipa and installs it. Progress is 0–100.</summary>
    public static Task InstallAsync(IosDevice device, string ipaPath, IProgress<(int percent, string status)>? progress, CancellationToken ct) =>
        Task.Run(async () =>
        {
            await DeviceLock.WaitAsync(ct);
            try
            {
                try { InstallCore(device, ipaPath, progress, ct); }
                catch (UserException ex) when (ex.InnerException is AppLimitHit)
                {
                    // Like AltStore/SideStore: profiles of apps that were deleted stay on the device and still count
                    // toward the free Apple ID's 3 apps. Remove those and try once more.
                    if (RemoveInactiveProfiles(device) == 0) throw;
                    Log.Write("Trying the install again…");
                    InstallCore(device, ipaPath, progress, ct);
                }
            }
            finally { DeviceLock.Release(); }
        }, ct);

    private sealed class AppLimitHit : Exception;

    /// <summary>Removes development profiles whose app is no longer installed. Returns how many were removed. Caller holds DeviceLock.</summary>
    private static int RemoveInactiveProfiles(IosDevice device)
    {
        var lib = Lib;
        using var dev = Open(device.Udid, device.Network);
        using (Lockdown(dev)) { }

        var installed = new HashSet<string>(StringComparer.Ordinal);
        if (lib.InstallationProxy.instproxy_client_start_service(dev, out var ip, Label) != InstallationProxyError.Success) return 0;
        using (ip)
        {
            using var opts = lib.InstallationProxy.instproxy_client_options_new();
            lib.InstallationProxy.instproxy_client_options_add(opts, "ApplicationType", "User", 0);
            if (lib.InstallationProxy.instproxy_browse(ip, opts, out var result) != InstallationProxyError.Success) return 0;
            using (result)
            {
                var xml = ToXml(result);
                foreach (var d in (xml != null ? Plist.ParseXml(xml) as List<object> : null) ?? new())
                    if (d is Dictionary<string, object> app && app.Str("CFBundleIdentifier") is { } id) installed.Add(id);
            }
        }
        if (installed.Count == 0) { Log.Write("Profiles: no installed apps found, leaving profiles alone."); return 0; }

        if (lib.Misagent.misagent_client_start_service(dev, out var mis, Label) != MisagentError.Success)
        {
            Log.Write("Profiles: can't reach the profile service."); return 0;
        }
        using (mis)
        {
            if (lib.Misagent.misagent_copy_all(mis, out var all) != MisagentError.Success) { Log.Write("Profiles: can't list profiles."); return 0; }
            var stale = new List<(string Uuid, string App)>();
            using (all)
            {
                var xml = ToXml(all);
                foreach (var item in (xml != null ? Plist.ParseXml(xml) as List<object> : null) ?? new())
                {
                    if (item is not byte[] data) continue;
                    try
                    {
                        var text = System.Text.Encoding.UTF8.GetString(data);
                        int a = text.IndexOf("<?xml", StringComparison.Ordinal), b = text.IndexOf("</plist>", a < 0 ? 0 : a, StringComparison.Ordinal);
                        if (a < 0 || b < 0) continue;
                        if (Plist.ParseXml(text[a..(b + 8)]) is not Dictionary<string, object> prof) continue;
                        if (prof.Str("UUID") is not { } uuid || prof.GetValueOrDefault("Entitlements") is not Dictionary<string, object> ent) continue;
                        if (ent.Str("application-identifier") is not { } appId || ent.GetValueOrDefault("get-task-allow") is not true) continue;
                        var dot = appId.IndexOf('.');
                        var bundle = dot >= 0 ? appId[(dot + 1)..] : appId;
                        if (bundle.Contains('*') || installed.Contains(bundle)) continue;
                        stale.Add((uuid, bundle));
                    }
                    catch { }
                }
            }
            var removed = 0;
            foreach (var (uuid, app) in stale)
            {
                if (lib.Misagent.misagent_remove(mis, uuid) != MisagentError.Success) { Log.Write($"Profiles: can't remove {app}."); continue; }
                Log.Write($"Removed the leftover profile of {app} (the app isn't installed any more).");
                removed++;
            }
            if (stale.Count == 0) Log.Write($"Profiles: no leftover profiles; all {installed.Count} apps are installed.");
            return removed;
        }
    }

    private static void InstallCore(IosDevice device, string ipaPath, IProgress<(int percent, string status)>? progress, CancellationToken ct)
    {
        var lib = Lib;
        using var dev = Open(device.Udid, device.Network);
        using (Lockdown(dev)) { } // validates pairing with a friendly message

        string remote = $"PublicStaging/{Guid.NewGuid():N}.ipa";

        // 1) upload via AFC
        var afcErr = lib.Afc.afc_client_start_service(dev, out var afc, Label);
        if (afcErr != AfcError.Success) throw new UserException($"Can't start the AFC service ({afcErr}).");
        using (afc)
        {
            lib.Afc.afc_make_directory(afc, "PublicStaging");
            ulong handle = 0;
            if (lib.Afc.afc_file_open(afc, remote, AfcFileMode.FopenWronly, ref handle) != AfcError.Success)
                throw new UserException("Can't write a temporary file to the iPhone.");
            try
            {
                using var fs = File.OpenRead(ipaPath);
                var buffer = new byte[1 << 20];
                long total = fs.Length, sent = 0;
                int read;
                while ((read = fs.Read(buffer, 0, buffer.Length)) > 0)
                {
                    ct.ThrowIfCancellationRequested();
                    var chunk = read == buffer.Length ? buffer : buffer[..read];
                    uint offset = 0;
                    while (offset < read)
                    {
                        var piece = offset == 0 ? chunk : chunk[(int)offset..];
                        uint written = 0;
                        var e = lib.Afc.afc_file_write(afc, handle, piece, (uint)(read - offset), ref written);
                        if (e != AfcError.Success || written == 0) throw new UserException($"Transfer to the iPhone failed ({e}).");
                        offset += written;
                    }
                    sent += read;
                    progress?.Report(((int)(sent * 40 / Math.Max(1, total)), "Uploading to device…"));
                }
            }
            finally
            {
                lib.Afc.afc_file_close(afc, handle);
            }

            // 2) install via installation_proxy
            try
            {
                var ipErr = lib.InstallationProxy.instproxy_client_start_service(dev, out var ip, Label);
                if (ipErr != InstallationProxyError.Success) throw new UserException($"Can't start the installation service ({ipErr}).");
                using (ip)
                {
                    using var done = new ManualResetEventSlim(false);
                    string? error = null;
                    InstallationProxyStatusCallBack cb = (command, status, user) =>
                    {
                        try
                        {
                            var st = PlistHandle.DangerousCreate(status, false);
                            var xml = ToXml(st);
                            var dict = xml != null ? Plist.ParseXml(xml) as Dictionary<string, object> : null;
                            if (dict == null) return;
                            if (dict.Str("Error") is { } errName)
                            {
                                var desc = dict.Str("ErrorDescription") ?? "";
                                error = $"{errName}: {desc}";
                                done.Set();
                                return;
                            }
                            var pct = dict.Int("PercentComplete");
                            var s = dict.Str("Status") ?? "";
                            if (pct is long p) progress?.Report((40 + (int)(p * 60 / 100), "Installing… " + s));
                            if (s == "Complete") done.Set();
                        }
                        catch { }
                    };
                    using var opts = lib.InstallationProxy.instproxy_client_options_new();
                    var err = lib.InstallationProxy.instproxy_install(ip, remote, opts, cb, IntPtr.Zero);
                    if (err != InstallationProxyError.Success) throw new UserException($"Installation didn't start ({err}).");
                    while (!done.Wait(500))
                    {
                        if (ct.IsCancellationRequested) throw new OperationCanceledException(ct);
                    }
                    GC.KeepAlive(cb);
                    if (error != null)
                        throw new UserException(TranslateInstallError(error),
                            error.Contains("maximum number of installed apps") || error.Contains("0xe8008021") ? new AppLimitHit() : null);
                    progress?.Report((100, "Done"));
                }
            }
            finally
            {
                lib.Afc.afc_remove_path(afc, remote);
            }
        }
    }

    private static string TranslateInstallError(string error)
    {
        // checked first: iOS reports this one as ApplicationVerificationFailed too
        if (error.Contains("maximum number of installed apps") || error.Contains("0xe8008021"))
            return "A free Apple ID can have only 3 sideloaded apps on this device at once (apps from SideStore, AltStore and similar count too). " +
                   "Delete one you don't need, then try again. Can't find it? It may be hidden: App Library → Hidden.";
        if (error.Contains("ApplicationVerificationFailed"))
            return "The iPhone rejected the app's signature (ApplicationVerificationFailed). Is the device registered and the certificate valid? " + error;
        if (error.Contains("MismatchedApplicationIdentifierEntitlement"))
            return "The same app is already on the iPhone, signed with a different certificate. Delete it and try again.";
        if (error.Contains("DeviceOSVersionTooLow"))
            return "The app requires a newer iOS. " + error;
        return "Installation failed: " + error;
    }

    public static Task<List<DeviceApp>> ListUserAppsAsync(IosDevice device) => Task.Run(async () =>
    {
        await DeviceLock.WaitAsync();
        try
        {
            var lib = Lib;
            using var dev = Open(device.Udid, device.Network);
            using (Lockdown(dev)) { }
            if (lib.InstallationProxy.instproxy_client_start_service(dev, out var ip, Label) != InstallationProxyError.Success)
                return new List<DeviceApp>();
            using (ip)
            {
                using var opts = lib.InstallationProxy.instproxy_client_options_new();
                lib.InstallationProxy.instproxy_client_options_add(opts, "ApplicationType", "User", 0);
                if (lib.InstallationProxy.instproxy_browse(ip, opts, out var result) != InstallationProxyError.Success)
                    return new List<DeviceApp>();
                using (result)
                {
                    var xml = ToXml(result);
                    var list = xml != null ? Plist.ParseXml(xml) as List<object> : null;
                    return (list ?? new()).OfType<Dictionary<string, object>>()
                        .Select(d => new DeviceApp(d.Str("CFBundleIdentifier") ?? "", d.Str("CFBundleDisplayName") ?? d.Str("CFBundleName") ?? "", d.Str("CFBundleShortVersionString") ?? ""))
                        .ToList();
                }
            }
        }
        finally { DeviceLock.Release(); }
    });

    public static Task UninstallAsync(IosDevice device, string bundleId) => Task.Run(async () =>
    {
        await DeviceLock.WaitAsync();
        try
        {
            var lib = Lib;
            using var dev = Open(device.Udid, device.Network);
            using (Lockdown(dev)) { }
            if (lib.InstallationProxy.instproxy_client_start_service(dev, out var ip, Label) != InstallationProxyError.Success)
                throw new UserException("Can't start the installation service.");
            using (ip)
            {
                using var opts = lib.InstallationProxy.instproxy_client_options_new();
                var err = lib.InstallationProxy.instproxy_uninstall(ip, bundleId, opts, null!, IntPtr.Zero);
                if (err != InstallationProxyError.Success) throw new UserException($"Uninstall failed ({err}).");
            }
        }
        finally { DeviceLock.Release(); }
    });

    private static string? ToXml(PlistHandle node)
    {
        if (node.IsInvalid) return null;
        uint xmlLen = 0;
        Lib.Plist.plist_to_xml(node, out var xml, ref xmlLen);
        return xml;
    }
}
