using System.Diagnostics;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Security.Cryptography.Pkcs;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.RegularExpressions;

namespace SideLoad.Core;

public sealed record IpaInfo(string Name, string BundleId, string Version, string? MinimumOs, string AppFolder, byte[]? IconPng, string? Executable = null);

public static class Ipa
{
    public static IpaInfo Read(string path)
    {
        using var zip = ZipFile.OpenRead(path);
        var infoEntry = zip.Entries.FirstOrDefault(e =>
            Regex.IsMatch(e.FullName, @"^Payload/[^/]+\.app/Info\.plist$", RegexOptions.IgnoreCase))
            ?? throw new UserException("The file isn't a valid .ipa (missing Payload/*.app/Info.plist).");

        byte[] bytes;
        using (var s = infoEntry.Open())
        using (var ms = new MemoryStream())
        {
            s.CopyTo(ms);
            bytes = ms.ToArray();
        }
        var info = Plist.ParseDict(bytes);
        var appFolder = infoEntry.FullName[..^"Info.plist".Length];
        var name = info.Str("CFBundleDisplayName") ?? info.Str("CFBundleName") ?? Path.GetFileNameWithoutExtension(path);
        var bundleId = info.Str("CFBundleIdentifier") ?? throw new UserException("Info.plist has no CFBundleIdentifier.");
        var version = info.Str("CFBundleShortVersionString") ?? info.Str("CFBundleVersion") ?? "";
        return new IpaInfo(name, bundleId, version, info.Str("MinimumOSVersion"), appFolder, null, info.Str("CFBundleExecutable"));
    }

    /// <summary>
    /// True when the app's executable still has App Store encryption (FairPlay). Such an .ipa can be re-signed,
    /// but iOS refuses it ("A valid provisioning profile for this executable was not found").
    /// </summary>
    public static bool IsEncrypted(string ipaPath, IpaInfo info)
    {
        if (string.IsNullOrEmpty(info.Executable)) return false;
        using var zip = ZipFile.OpenRead(ipaPath);
        var entry = zip.GetEntry(info.AppFolder + info.Executable);
        if (entry == null) return false;
        var tmp = Path.Combine(AppPaths.Temp, "exe-" + Guid.NewGuid().ToString("N"));
        try
        {
            entry.ExtractToFile(tmp, true);
            using var fs = File.OpenRead(tmp);
            return MachO.IsEncrypted(fs);
        }
        catch { return false; }
        finally { try { File.Delete(tmp); } catch { } }
    }
}

public static class MachO
{
    public static bool IsEncrypted(Stream s)
    {
        byte[]? Read(long off, int n)
        {
            if (off < 0 || off + n > s.Length) return null;
            s.Position = off;
            var b = new byte[n];
            s.ReadExactly(b);
            return b;
        }
        bool Slice(long baseOff)
        {
            var h = Read(baseOff, 28);
            if (h == null) return false;
            uint magic = BitConverter.ToUInt32(h, 0);
            if (magic != 0xFEEDFACF && magic != 0xFEEDFACE) return false;
            long hdr = magic == 0xFEEDFACF ? 32 : 28;
            int ncmds = (int)BitConverter.ToUInt32(h, 16), size = (int)BitConverter.ToUInt32(h, 20);
            if (size <= 0 || size > 8_000_000) return false;
            var c = Read(baseOff + hdr, size);
            if (c == null) return false;
            int p = 0;
            for (int i = 0; i < ncmds && p + 8 <= c.Length; i++)
            {
                uint cmd = BitConverter.ToUInt32(c, p); int cs = (int)BitConverter.ToUInt32(c, p + 4);
                if ((cmd == 0x21 || cmd == 0x2C) && p + 20 <= c.Length && BitConverter.ToUInt32(c, p + 16) != 0) return true;
                if (cs <= 0) break;
                p += cs;
            }
            return false;
        }
        var head = Read(0, 8);
        if (head == null) return false;
        uint fat = System.Buffers.Binary.BinaryPrimitives.ReadUInt32BigEndian(head);
        if (fat is 0xCAFEBABE or 0xCAFEBABF)
        {
            int n = (int)System.Buffers.Binary.BinaryPrimitives.ReadUInt32BigEndian(head.AsSpan(4));
            bool is64 = fat == 0xCAFEBABF; int entry = is64 ? 32 : 20;
            if (n <= 0 || n >= 32) return false;
            var archs = Read(8, n * entry);
            if (archs == null) return false;
            for (int i = 0; i < n; i++)
            {
                long off = is64 ? (long)System.Buffers.Binary.BinaryPrimitives.ReadUInt64BigEndian(archs.AsSpan(i * entry + 8))
                                : System.Buffers.Binary.BinaryPrimitives.ReadUInt32BigEndian(archs.AsSpan(i * entry + 8));
                if (Slice(off)) return true;
            }
            return false;
        }
        return Slice(0);
    }
}

public sealed record ProfileInfo(string Name, string TeamId, string AppIdentifier, DateTime ExpiresUtc, List<string> Devices, bool IsWildcard, List<byte[]>? Certificates = null)
{
    /// <summary>Bundle ID the profile is for, without the team prefix ("*" for wildcard).</summary>
    public string BundleId => AppIdentifier.Contains('.') ? AppIdentifier[(AppIdentifier.IndexOf('.') + 1)..] : AppIdentifier;
}

public static class ProvisioningProfile
{
    public static ProfileInfo Parse(byte[] data)
    {
        var cms = new SignedCms();
        cms.Decode(data);
        var plist = Plist.ParseDict(cms.ContentInfo.Content);
        var ent = plist.Dict("Entitlements") ?? new();
        var appId = ent.Str("application-identifier") ?? "";
        var team = plist.Arr("TeamIdentifier")?.OfType<string>().FirstOrDefault() ?? "";
        var devices = plist.Arr("ProvisionedDevices")?.OfType<string>().ToList() ?? new();
        return new ProfileInfo(
            plist.Str("Name") ?? "",
            team,
            appId,
            plist.Date("ExpirationDate") ?? DateTime.UtcNow.AddDays(7),
            devices,
            appId.EndsWith("*"),
            plist.Arr("DeveloperCertificates")?.OfType<byte[]>().ToList());
    }
}

public sealed class SignRequest
{
    public required string InputIpa { get; init; }
    public required string OutputIpa { get; init; }
    public required byte[] Profile { get; init; }
    public string? NewBundleId { get; init; }
    // either PEM key + cert, or a .p12 file
    public string? PrivateKeyPem { get; init; }
    public byte[]? CertificateDer { get; init; }
    public string? P12Path { get; init; }
    public string? P12Password { get; init; }
    public bool RemoveExtensions { get; init; }
    public bool RemoveWatch { get; init; }
}

public static class Zsign
{
    public static async Task SignAsync(string zsignPath, SignRequest r, CancellationToken ct)
    {
        var work = Path.Combine(AppPaths.Temp, "sign-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(work);
        try
        {
            var args = new List<string>();
            var profilePath = Path.Combine(work, "profile.mobileprovision");
            await File.WriteAllBytesAsync(profilePath, r.Profile, ct);

            if (r.P12Path != null)
            {
                args.AddRange(new[] { "-k", r.P12Path });
                if (!string.IsNullOrEmpty(r.P12Password)) args.AddRange(new[] { "-p", r.P12Password });
            }
            else
            {
                var keyPath = Path.Combine(work, "key.pem");
                var certPath = Path.Combine(work, "cert.pem");
                await File.WriteAllTextAsync(keyPath, r.PrivateKeyPem!, ct);
                await File.WriteAllTextAsync(certPath, PemEncoding.WriteString("CERTIFICATE", r.CertificateDer!), ct);
                args.AddRange(new[] { "-k", keyPath, "-c", certPath });
            }
            args.AddRange(new[] { "-m", profilePath });
            if (!string.IsNullOrEmpty(r.NewBundleId)) args.AddRange(new[] { "-b", r.NewBundleId });
            if (r.RemoveExtensions) args.Add("-E");
            if (r.RemoveWatch) args.Add("-W");
            var zsignTemp = Path.Combine(work, "tmp");
            Directory.CreateDirectory(zsignTemp); // zsign refuses a temp folder that does not exist yet
            // most of an app is already compressed: level 6 saves about 1 % and takes much longer
            args.AddRange(new[] { "-z", "1", "-t", zsignTemp, "-o", r.OutputIpa, r.InputIpa });

            var (code, output) = await RunAsync(zsignPath, args, ct);
            if (code != 0 || !File.Exists(r.OutputIpa))
            {
                var tail = string.Join(" | ", output.Split('\n').Select(l => l.Trim()).Where(l => l.Length > 0).TakeLast(4));
                throw new UserException($"Signing failed (zsign {code}): {tail}");
            }
        }
        finally
        {
            try { Directory.Delete(work, true); } catch { }
        }
    }

    public static async Task<(int code, string output)> RunAsync(string exe, IEnumerable<string> args, CancellationToken ct)
    {
        var psi = new ProcessStartInfo(exe)
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
        };
        foreach (var a in args) psi.ArgumentList.Add(a);
        using var p = Process.Start(psi) ?? throw new UserException("Can't start zsign.");
        var sb = new StringBuilder();
        var o = p.StandardOutput.ReadToEndAsync(ct);
        var e = p.StandardError.ReadToEndAsync(ct);
        try { await p.WaitForExitAsync(ct); }
        catch (OperationCanceledException) { try { p.Kill(true); } catch { } throw; }
        sb.Append(await o).Append(await e);
        return (p.ExitCode, sb.ToString());
    }
}

/// <summary>Creates the key pair and CSR for a development certificate.</summary>
public static class CertificateFactory
{
    public static (RSA key, string csrPem) CreateCsr()
    {
        var rsa = RSA.Create(2048);
        var req = new CertificateRequest("CN=SideLoad, O=SideLoad, C=US", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        return (rsa, req.CreateSigningRequestPem());
    }

    public static DateTime NotAfter(byte[] der) => new X509Certificate2(der).NotAfter.ToUniversalTime();
}
