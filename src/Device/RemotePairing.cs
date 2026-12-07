using System.Diagnostics;
using SideLoad.Core;

namespace SideLoad.Device;

/// <summary>
/// RemotePairing records (iOS 17.4+), made over USB by tools\rppair.exe (idevice, like iloader does for
/// SideStore). The iPhone app uses one to open a RemotePairing tunnel to itself through LocalDevVPN;
/// newer iOS refuses AFC / installd over plain network lockdown.
/// </summary>
public static class RemotePairing
{
    private static string Exe => Path.Combine(AppContext.BaseDirectory, "tools", "rppair.exe");
    private static string Cache(string udid) => Path.Combine(AppPaths.Data, "rppairing", udid + ".plist");

    /// <summary>The cached record for this device, or a new one made over USB. Null when that isn't possible.</summary>
    public static byte[]? Get(IosDevice device)
    {
        var cache = Cache(device.Udid);
        if (File.Exists(cache)) return File.ReadAllBytes(cache);
        if (device.Network) { Log.Write("RemotePairing: connect the iPhone with a USB cable once to make its RemotePairing record."); return null; }
        if (!IsAtLeast(device.IosVersion, 17, 4)) return null;
        if (!File.Exists(Exe)) { Log.Write("RemotePairing: tools\rppair.exe is missing."); return null; }

        Directory.CreateDirectory(Path.GetDirectoryName(cache)!);
        var tmp = cache + ".tmp";
        try
        {
            var psi = new ProcessStartInfo(Exe)
            {
                UseShellExecute = false, CreateNoWindow = true,
                RedirectStandardOutput = true, RedirectStandardError = true,
            };
            psi.ArgumentList.Add(device.Udid);
            psi.ArgumentList.Add(tmp);
            psi.ArgumentList.Add("SideLoad-" + Environment.MachineName);
            using var p = Process.Start(psi)!;
            var err = p.StandardError.ReadToEndAsync();
            p.StandardOutput.ReadToEnd();
            if (!p.WaitForExit(60_000)) { try { p.Kill(); } catch { } Log.Write("RemotePairing: timed out."); return null; }
            if (p.ExitCode != 0 || !File.Exists(tmp)) { Log.Write($"RemotePairing failed: {err.Result.Trim()}"); return null; }
            File.Move(tmp, cache, true);
            Log.Write("RemotePairing record made (the iPhone app can now refresh on its own).");
            return File.ReadAllBytes(cache);
        }
        catch (Exception ex) { Log.Write($"RemotePairing failed: {ex.Message}"); return null; }
        finally { try { File.Delete(tmp); } catch { } }
    }

    public static void Forget(string udid) { try { File.Delete(Cache(udid)); } catch { } }

    private static bool IsAtLeast(string version, int major, int minor)
    {
        var parts = version.Split('.');
        if (!int.TryParse(parts[0], out var a)) return true;
        int b = parts.Length > 1 && int.TryParse(parts[1], out var x) ? x : 0;
        return a > major || (a == major && b >= minor);
    }
}
