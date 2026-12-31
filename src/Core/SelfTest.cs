using System.Numerics;
using System.Security.Cryptography;
using System.Text;
using SideLoad.Apple;

namespace SideLoad.Core;

/// <summary>
/// `SideLoad.exe --selftest` checks the parts that work without an Apple ID password:
/// plist, SRP math against a simulated server, GCM token decryption, anisette provisioning
/// and a GrandSlam "init" request for a non-existent account. Output: selftest.txt in the data folder.
/// </summary>
public static class SelfTest
{
    public static async Task<int> RunAsync()
    {
        var sb = new StringBuilder();
        int failures = 0;
        void Ok(string m) => sb.AppendLine("OK    " + m);
        void Fail(string m) { sb.AppendLine("FAIL  " + m); failures++; }

        // 1) plist round trip
        try
        {
            var d = new Dictionary<string, object>
            {
                ["s"] = "a<b&c", ["i"] = 42L, ["t"] = true, ["d"] = new byte[] { 1, 2, 3 },
                ["a"] = new List<object> { "x", 1L }, ["n"] = new Dictionary<string, object> { ["k"] = "v" },
            };
            var back = Plist.ParseDict(Plist.ToXmlBytes(d));
            bool same = back.Str("s") == "a<b&c" && back.Int("i") == 42 && (bool)back["t"]
                        && back.Data("d")!.SequenceEqual(new byte[] { 1, 2, 3 }) && back.Arr("a")!.Count == 2 && back.Dict("n")!.Str("k") == "v";
            if (same) Ok("plist XML round trip"); else Fail("plist XML round trip");
        }
        catch (Exception ex) { Fail("plist: " + ex.Message); }

        // 2) SRP against a simulated server
        try
        {
            var (N, g) = SrpClient.Group;
            var user = "test@example.com";
            var salt = RandomNumberGenerator.GetBytes(16);
            var pwKey = SrpClient.DerivePassword("secret", salt, 1000, "s2k");
            var client = new SrpClient(user);

            var x = SrpClient.FromBytes(SrpClient.H(salt, SrpClient.H(Encoding.UTF8.GetBytes(":"), pwKey)));
            var v = BigInteger.ModPow(g, x, N);
            var k = SrpClient.FromBytes(SrpClient.H(SrpClient.Bytes(N), SrpClient.Pad(g)));
            var b = SrpClient.FromBytes(RandomNumberGenerator.GetBytes(32));
            var B = (k * v + BigInteger.ModPow(g, b, N)) % N;
            var A = SrpClient.FromBytes(client.PublicA);
            var u = SrpClient.FromBytes(SrpClient.H(SrpClient.Pad(A), SrpClient.Pad(B)));
            var S = BigInteger.ModPow(A * BigInteger.ModPow(v, u, N) % N, b, N);
            var K = SrpClient.H(SrpClient.Bytes(S));

            var m1 = client.ProcessChallenge(salt, SrpClient.Bytes(B), pwKey);
            var hN = SrpClient.H(SrpClient.Bytes(N)); var hG = SrpClient.H(SrpClient.Pad(g));
            var xor = hN.Select((h, i) => (byte)(h ^ hG[i])).ToArray();
            var m1Server = SrpClient.H(xor, SrpClient.H(Encoding.UTF8.GetBytes(user)), salt, SrpClient.Bytes(A), SrpClient.Bytes(B), K);
            var m2 = SrpClient.H(SrpClient.Bytes(A), m1Server, K);

            if (client.SessionKey.SequenceEqual(K)) Ok("SRP shared key matches simulated server"); else Fail("SRP shared key mismatch");
            if (m1.SequenceEqual(m1Server)) Ok("SRP M1 matches"); else Fail("SRP M1 mismatch");
            if (client.VerifyServer(m2)) Ok("SRP M2 verifies"); else Fail("SRP M2 does not verify");

            // spd decryption with the session key
            var key = HMACSHA256.HashData(K, Encoding.UTF8.GetBytes("extra data key:"));
            var iv = HMACSHA256.HashData(K, Encoding.UTF8.GetBytes("extra data iv:"))[..16];
            using var aes = Aes.Create(); aes.Key = key;
            var enc = aes.EncryptCbc(Encoding.UTF8.GetBytes("<dict><key>adsid</key><string>123</string></dict>"), iv);
            var spd = Plist.ParseDict(client.DecryptCbc(enc));
            if (spd.Str("adsid") == "123") Ok("spd decrypt + fragment parse"); else Fail("spd decrypt");
        }
        catch (Exception ex) { Fail("SRP: " + ex); }

        // 3) GCM token format (16-byte nonce, "XYZ" AAD)
        try
        {
            var sk = RandomNumberGenerator.GetBytes(32);
            var iv = RandomNumberGenerator.GetBytes(16);
            var header = Encoding.ASCII.GetBytes("XYZ");
            var plain = Encoding.UTF8.GetBytes("<dict><key>t</key><dict/></dict>");
            var gcm = new Org.BouncyCastle.Crypto.Modes.GcmBlockCipher(new Org.BouncyCastle.Crypto.Engines.AesEngine());
            gcm.Init(true, new Org.BouncyCastle.Crypto.Parameters.AeadParameters(new Org.BouncyCastle.Crypto.Parameters.KeyParameter(sk), 128, iv, header));
            var outBuf = new byte[gcm.GetOutputSize(plain.Length)];
            int n = gcm.ProcessBytes(plain, 0, plain.Length, outBuf, 0); n += gcm.DoFinal(outBuf, n);
            var et = header.Concat(iv).Concat(outBuf[..n]).ToArray();
            var dec = GsaAuth.DecryptGcm(et, sk);
            if (dec.SequenceEqual(plain)) Ok("GCM token decrypt"); else Fail("GCM token decrypt");
        }
        catch (Exception ex) { Fail("GCM: " + ex.Message); }

        // 4) CSR creation
        try
        {
            var (rsa, csr) = CertificateFactory.CreateCsr();
            using (rsa) if (csr.Contains("BEGIN CERTIFICATE REQUEST")) Ok("CSR created"); else Fail("CSR");
        }
        catch (Exception ex) { Fail("CSR: " + ex.Message); }

        // 5) zsign present
        var zs = AppPaths.FindZsign(null);
        if (zs != null)
        {
            var (code, output) = await Zsign.RunAsync(zs, new[] { "-v" }, CancellationToken.None);
            Ok($"zsign found: {zs} → {output.Trim()}");
        }
        else Fail("zsign not found");

        // 5b) libimobiledevice native libraries load
        try
        {
            iMobileDevice.NativeLibraries.Load();
            Ok($"libimobiledevice loaded (found: {iMobileDevice.LibiMobileDevice.Instance.LibraryFound}), usbmuxd running: {SideLoad.Device.DeviceService.IsUsbmuxdRunning()}");
        }
        catch (Exception ex) { Fail("libimobiledevice: " + ex.Message); }

        // 5c) Authenticode checks used by the driver installer
        try
        {
            var dotnet = @"C:\Program Files\dotnet\dotnet.exe";
            bool msTrusted = SideLoad.Device.DriverInstaller.VerifyTrust(dotnet);
            bool msAsApple = SideLoad.Device.DriverInstaller.IsSignedByApple(dotnet);
            bool zsAsApple = zs != null && SideLoad.Device.DriverInstaller.IsSignedByApple(zs);
            if (msTrusted && !msAsApple && !zsAsApple) Ok("Authenticode: Microsoft file trusted but not Apple; unsigned zsign rejected");
            else Fail($"Authenticode: msTrusted={msTrusted} msAsApple={msAsApple} zsAsApple={zsAsApple}");
            Ok($"driver service installed: {SideLoad.Device.DriverInstaller.IsServiceInstalled()}, Store Apple Devices: {SideLoad.Device.DriverInstaller.IsStoreAppleDevicesInstalled()}");
        }
        catch (Exception ex) { Fail("Authenticode: " + ex.Message); }

        // 5b) iPhone app link: pair record over raw usbmuxd, config embedding into an .ipa
        try
        {
            var devices = SideLoad.Device.DeviceService.ListAsync().GetAwaiter().GetResult();
            var usb = devices.FirstOrDefault(d => !d.Network);
            if (usb == null) Ok("pairing file: no USB device connected (skipped)");
            else
            {
                var pf = Plist.ParseDict(SideLoad.Device.Usbmux.ReadPairingFile(usb.Udid));
                if (pf.ContainsKey("HostPrivateKey") && pf.Str("UDID") == usb.Udid) Ok($"pairing file readable ({pf.Count} keys, UDID set)");
                else Fail("pairing file: missing HostPrivateKey/UDID");
            }

            var tmp = Path.Combine(Path.GetTempPath(), $"sl-inject-{Guid.NewGuid():N}");
            Directory.CreateDirectory(tmp);
            var ipa = Path.Combine(tmp, "a.ipa");
            using (var z = System.IO.Compression.ZipFile.Open(ipa, System.IO.Compression.ZipArchiveMode.Create))
                using (var w = new StreamWriter(z.CreateEntry("Payload/SideLoad.app/Info.plist").Open())) w.Write("<plist/>");
            MobileCompanion.InjectConfig(ipa, Path.Combine(tmp, "b.ipa"), Plist.ToXmlBytes(new Dictionary<string, object> { ["PCPort"] = 51888L }));
            using (var z = System.IO.Compression.ZipFile.OpenRead(Path.Combine(tmp, "b.ipa")))
            {
                if (z.GetEntry("Payload/SideLoad.app/SideLoadConfig.plist") != null) Ok($"config injected into .ipa; PC addresses: {MobileCompanion.LocalAddresses().Count}");
                else Fail("config not injected");
            }
            Directory.Delete(tmp, true);
        }
        catch (Exception ex) { Fail("iPhone link: " + ex.Message); }

        // 5c) SideLoad for iPhone: the copy the device card installs is GitHub's newest build
        try
        {
            var ipa = await MobileCompanion.GetIpaAsync(null, CancellationToken.None);
            Ok($"iPhone app: {(ipa == MobileCompanion.BundledIpa ? "bundled copy is GitHub's newest" : "downloaded newer build from GitHub")} ({new FileInfo(ipa).Length / 1024} KB)");
        }
        catch (Exception ex) { Fail("iPhone app download: " + ex.Message); }

        // 6) live: anisette + GSA init for a non-existent account
        var settings = Settings.Load();
        if (Environment.GetEnvironmentVariable("SIDELOAD_ANISETTE") is { Length: > 0 } ani) settings.AnisetteUrl = ani;
        try
        {
            var anisette = new Anisette(settings);
            var headers = await anisette.GetHeadersAsync();
            var again = await anisette.GetHeadersAsync();
            if (again["X-Apple-I-MD"] == headers["X-Apple-I-MD"]) Ok("anisette headers reused"); else Fail("anisette headers requested twice");
            Ok($"anisette headers from {settings.AnisetteUrl}: {string.Join(", ", headers.Keys)}");
            var auth = new GsaAuth(anisette);
            try
            {
                await auth.SignInAsync("sideload-selftest-nonexistent@example.com", "x", _ => Task.FromResult<string?>(null));
                Fail("GSA sign-in unexpectedly succeeded");
            }
            catch (UserException ex) when (ex.Message.StartsWith("Apple refused"))
            {
                Fail("GSA: " + ex.Message);
            }
            catch (UserException ex)
            {
                Ok("GSA init answered with an account error (request format accepted): " + ex.Message);
            }
        }
        catch (Exception ex) { Fail("live: " + ex); }

        sb.AppendLine(failures == 0 ? "ALL PASSED" : $"{failures} FAILED");
        await File.WriteAllTextAsync(Path.Combine(AppPaths.Data, "selftest.txt"), sb.ToString());
        return failures;
    }
}
