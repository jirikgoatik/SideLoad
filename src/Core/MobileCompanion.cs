using System.IO.Compression;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Security.Cryptography;
using SideLoad.Device;

namespace SideLoad.Core;

/// <summary>
/// The SideLoad iPhone app: when the PC installs it, the PC embeds SideLoadConfig.plist into its bundle
/// (before signing) with the shared certificate, the device's pairing file and how to reach this PC.
/// </summary>
public static class MobileCompanion
{
    public const string BundleId = "com.sideload.mobile";

    public static bool IsCompanion(string bundleId) => string.Equals(bundleId, BundleId, StringComparison.OrdinalIgnoreCase);

    /// <summary>Shared secret the iPhone app sends with every request (created on first use, DPAPI-protected).</summary>
    public static string Token(Settings settings)
    {
        if (settings.CompanionTokenEnc != null)
            try { return Secret.Unprotect(settings.CompanionTokenEnc); } catch { }
        var token = Convert.ToHexString(RandomNumberGenerator.GetBytes(24)).ToLowerInvariant();
        settings.CompanionTokenEnc = Secret.Protect(token);
        settings.Save();
        return token;
    }

    /// <summary>This PC's IPv4 addresses on active, non-virtual LAN/Wi-Fi adapters (Wi-Fi/Ethernet first).</summary>
    public static List<string> LocalAddresses()
    {
        var list = new List<(int rank, string ip)>();
        foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
        {
            if (nic.OperationalStatus != OperationalStatus.Up) continue;
            if (nic.NetworkInterfaceType is NetworkInterfaceType.Loopback or NetworkInterfaceType.Tunnel) continue;
            var desc = (nic.Description + " " + nic.Name).ToLowerInvariant();
            if (desc.Contains("virtual") || desc.Contains("vethernet") || desc.Contains("hyper-v") || desc.Contains("vmware") || desc.Contains("vpn")) continue;
            int rank = nic.NetworkInterfaceType == NetworkInterfaceType.Wireless80211 ? 0 : nic.NetworkInterfaceType == NetworkInterfaceType.Ethernet ? 1 : 2;
            foreach (var a in nic.GetIPProperties().UnicastAddresses)
                if (a.Address.AddressFamily == AddressFamily.InterNetwork && !a.Address.ToString().StartsWith("169.254."))
                    list.Add((rank, a.Address.ToString()));
        }
        return list.OrderBy(x => x.rank).Select(x => x.ip).Distinct().ToList();
    }

    /// <summary>Builds SideLoadConfig.plist for the given device and signing certificate.</summary>
    public static byte[] BuildConfig(Settings settings, IosDevice device, CertRecord? cert, string? teamId)
    {
        var d = new Dictionary<string, object>
        {
            ["Created"] = DateTime.UtcNow,
            ["UDID"] = device.Udid,
            ["DeviceName"] = device.Name,
            ["AppleID"] = settings.AppleId,
            ["PCName"] = Environment.MachineName,
            ["PCHosts"] = LocalAddresses().Cast<object>().ToList(),
            ["PCPort"] = (long)settings.CompanionPort,
            ["PCToken"] = Token(settings),
        };
        if (teamId != null) d["TeamID"] = teamId;
        if (settings.TeamName != null) d["TeamName"] = settings.TeamName;

        if (cert != null)
        {
            using var rsa = RSA.Create();
            rsa.ImportPkcs8PrivateKey(Secret.UnprotectBytes(cert.PrivateKeyEnc), out _);
            d["CertificateDER"] = Convert.FromBase64String(cert.CertDerB64);
            d["CertificateKey"] = rsa.ExportRSAPrivateKey(); // PKCS#1, what the iPhone's signer expects
            d["CertificateID"] = cert.CertificateId;
            d["CertificateSerial"] = cert.SerialNumber;
        }

        try { d["PairingFile"] = Usbmux.ReadPairingFile(device.Udid); }
        catch (Exception ex) { Log.Write($"Can't read the pairing file: {ex.Message}"); }

        return Plist.ToXmlBytes(d);
    }

    /// <summary>Copies the .ipa and adds Payload/*.app/SideLoadConfig.plist to the copy.</summary>
    public static void InjectConfig(string ipaIn, string ipaOut, byte[] config)
    {
        File.Copy(ipaIn, ipaOut, true);
        using var zip = ZipFile.Open(ipaOut, ZipArchiveMode.Update);
        var info = zip.Entries.FirstOrDefault(e => e.FullName.StartsWith("Payload/") && e.FullName.EndsWith(".app/Info.plist")
                                                   && e.FullName.Count(c => c == '/') == 2)
                   ?? throw new UserException("The SideLoad for iPhone .ipa is missing Info.plist.");
        var path = info.FullName[..^"Info.plist".Length] + "SideLoadConfig.plist";
        zip.GetEntry(path)?.Delete();
        var entry = zip.CreateEntry(path, CompressionLevel.Optimal);
        using var s = entry.Open();
        s.Write(config);
    }
}
