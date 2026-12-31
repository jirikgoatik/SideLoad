using System.Net.Http.Headers;
using System.Numerics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using Org.BouncyCastle.Crypto.Agreement.Srp;
using Org.BouncyCastle.Crypto.Engines;
using Org.BouncyCastle.Crypto.Modes;
using Org.BouncyCastle.Crypto.Parameters;
using SideLoad.Core;

namespace SideLoad.Apple;

/// <summary>Result of a successful Apple ID sign-in: what the developer services need.</summary>
public sealed record AppleSession(string AppleId, string Dsid, string XcodeToken, DateTime TokenExpiresUtc);

/// <summary>Asks the user for the two-factor code. Returns null when they cancel.</summary>
public delegate Task<string?> TwoFactorPrompt(string message);

/// <summary>
/// Apple ID sign-in through Apple's GrandSlam service (the one Xcode uses):
/// SRP-6a with Apple's password derivation, then two-factor authentication, then an Xcode app token.
/// </summary>
public sealed class GsaAuth
{
    private const string GsaUrl = "https://gsa.apple.com/grandslam/GsService2";
    private const string XcodeApp = "com.apple.gs.xcode.auth";

    private readonly Anisette _anisette;

    public GsaAuth(Anisette anisette) => _anisette = anisette;

    public async Task<AppleSession> SignInAsync(string appleId, string password, TwoFactorPrompt prompt, CancellationToken ct = default)
    {
        try { return await SignInOnceAsync(appleId, password, prompt, ct); }
        catch (StaleIdentityException ex)
        {
            // Apple doesn't like this anisette identity: make a new one and try once more
            Log.Write($"Apple refused this PC's anisette identity ({ex.Code}); making a new one.");
            _anisette.ResetIdentity();
            return await SignInOnceAsync(appleId, password, prompt, ct);
        }
    }

    /// <summary>Apple refused the client or its identity, not the password.</summary>
    private sealed class StaleIdentityException(long code)
        : UserException($"Apple refused the sign-in request ({code}). Your password is not the problem. Try another anisette server in Settings, or update SideLoad.")
    {
        public long Code { get; } = code;
    }

    private async Task<AppleSession> SignInOnceAsync(string appleId, string password, TwoFactorPrompt prompt, CancellationToken ct)
    {
        for (int attempt = 0; attempt < 3; attempt++)
        {
            var (status, spd) = await SrpAsync(appleId, password, ct);
            var au = status.Str("au");
            if (au is "trustedDeviceSecondaryAuth" or "secondaryAuth")
            {
                var dsid = spd.Str("adsid") ?? throw new UserException("Apple returned no adsid.");
                var idms = spd.Str("GsIdmsToken") ?? throw new UserException("Apple returned no GsIdmsToken.");
                bool ok = au == "trustedDeviceSecondaryAuth"
                    ? await TrustedDeviceAsync(dsid, idms, prompt, ct)
                    : await SmsAsync(dsid, idms, prompt, ct);
                if (!ok) throw new OperationCanceledException("Two-factor authentication cancelled.");
                continue; // sign in again; Apple now trusts this anisette identity
            }
            if (!string.IsNullOrEmpty(au))
                throw new UserException($"Apple requires an extra step SideLoad doesn't support ({au}). Sign in once at appleid.apple.com and try again.");

            return await FetchXcodeTokenAsync(appleId, spd, ct);
        }
        throw new UserException("Sign-in failed even after two-factor authentication.");
    }

    // ---------------- SRP ----------------

    private async Task<(Dictionary<string, object> status, Dictionary<string, object> spd)> SrpAsync(string appleId, string password, CancellationToken ct)
    {
        var srp = new SrpClient(appleId);
        var init = await GsaRequestAsync(new Dictionary<string, object>
        {
            ["A2k"] = srp.PublicA,
            ["ps"] = new List<object> { "s2k", "s2k_fo" },
            ["u"] = appleId,
            ["o"] = "init",
        }, ct);
        CheckStatus(init);

        var protocol = init.Str("sp") ?? "s2k";
        var salt = init.Data("s") ?? throw new UserException("Apple returned no salt.");
        var iterations = (int)(init.Int("i") ?? throw new UserException("Apple returned no iteration count."));
        var b = init.Data("B") ?? throw new UserException("Apple returned no B.");
        var c = init.Str("c") ?? throw new UserException("Apple returned no c.");

        var passwordKey = SrpClient.DerivePassword(password, salt, iterations, protocol);
        var m1 = srp.ProcessChallenge(salt, b, passwordKey);

        var complete = await GsaRequestAsync(new Dictionary<string, object>
        {
            ["c"] = c,
            ["M1"] = m1,
            ["u"] = appleId,
            ["o"] = "complete",
        }, ct);
        CheckStatus(complete);

        var m2 = complete.Data("M2") ?? throw new UserException("Apple returned no M2.");
        if (!srp.VerifyServer(m2))
            throw new UserException("Apple server verification failed (M2 mismatch).");

        var spdEnc = complete.Data("spd") ?? throw new UserException("Apple returned no spd.");
        var spdBytes = srp.DecryptCbc(spdEnc);
        var spd = Plist.ParseDict(spdBytes);
        var status = complete.Dict("Status") ?? new Dictionary<string, object>();
        return (status, spd);
    }

    private static void CheckStatus(Dictionary<string, object> response)
    {
        var status = response.Dict("Status") ?? response;
        var ec = status.Int("ec") ?? 0;
        if (ec == 0) return;
        var em = status.Str("em") ?? "";
        throw ec switch
        {
            -20101 => new UserException("Incorrect Apple ID or password."),
            -22406 => new UserException("Incorrect Apple ID or password."),
            -20970 or -29004 or -332000 or -22405 => new StaleIdentityException(ec),
            -20209 => new UserException("Apple says this Apple ID is locked (-20209). Unlock it at iforgot.apple.com; if it isn't locked, changing its password helps."),
            -36607 => new UserException("Apple rejected sign-in from this anisette server (-36607). Try another server in Settings."),
            -20751 => new UserException("Can't sign in (-20751): this Apple ID doesn't have two-factor authentication on, or it has to be finished on an Apple device."),
            _ => new UserException($"Apple: {em} ({ec})"),
        };
    }

    private async Task<Dictionary<string, object>> CpdAsync(CancellationToken ct)
    {
        var cpd = new Dictionary<string, object>
        {
            ["bootstrap"] = "true",
            ["icscrec"] = "true",
            ["pbe"] = "false",
            ["prkgen"] = "true",
            ["svct"] = "iCloud",
            ["loc"] = "en_US",
            ["capp"] = "Xcode",
        };
        foreach (var kv in await _anisette.GetHeadersAsync(ct))
            if (kv.Key != Anisette.RoutingInfo) cpd[kv.Key] = kv.Value;
        return cpd;
    }

    private async Task<Dictionary<string, object>> GsaRequestAsync(Dictionary<string, object> parameters, CancellationToken ct)
    {
        var request = new Dictionary<string, object> { ["cpd"] = await CpdAsync(ct) };
        foreach (var kv in parameters) request[kv.Key] = kv.Value;
        var body = new Dictionary<string, object>
        {
            ["Header"] = new Dictionary<string, object> { ["Version"] = "1.0.1" },
            ["Request"] = request,
        };

        using var req = new HttpRequestMessage(HttpMethod.Post, GsaUrl);
        req.Headers.TryAddWithoutValidation("Accept", "text/x-xml-plist");
        _anisette.AddClientHeaders(req);
        req.Content = new ByteArrayContent(Plist.ToXmlBytes(body));
        req.Content.Headers.ContentType = new MediaTypeHeaderValue("text/x-xml-plist");

        using var resp = await Http.Client.SendAsync(req, ct);
        var bytes = await resp.Content.ReadAsByteArrayAsync(ct);
        Dictionary<string, object> dict;
        try { dict = Plist.ParseDict(bytes); }
        catch { throw new UserException($"Apple GSA returned an unexpected response ({(int)resp.StatusCode})."); }
        return dict.Dict("Response") ?? dict;
    }

    // ---------------- two-factor ----------------

    private async Task<HttpRequestMessage> TwoFactorRequestAsync(HttpMethod method, string url, string dsid, string idms, CancellationToken ct)
    {
        var req = new HttpRequestMessage(method, url);
        var identity = Convert.ToBase64String(Encoding.UTF8.GetBytes($"{dsid}:{idms}"));
        _anisette.AddClientHeaders(req);
        req.Headers.TryAddWithoutValidation("Accept-Language", "en-us");
        req.Headers.TryAddWithoutValidation("X-Apple-Identity-Token", identity);
        foreach (var kv in await _anisette.GetHeadersAsync(ct))
            req.Headers.TryAddWithoutValidation(kv.Key, kv.Value);
        return req;
    }

    private async Task<bool> TrustedDeviceAsync(string dsid, string idms, TwoFactorPrompt prompt, CancellationToken ct)
    {
        Log.Write("Apple requires two-factor authentication – sending a code to your devices.");
        using (var trigger = await TwoFactorRequestAsync(HttpMethod.Get, "https://gsa.apple.com/auth/verify/trusteddevice", dsid, idms, ct))
        {
            trigger.Headers.TryAddWithoutValidation("Accept", "text/x-xml-plist");
            using var _ = await Http.Client.SendAsync(trigger, ct);
        }

        var code = await prompt("A six-digit code appeared on your iPhone, iPad or Mac. Enter it here:");
        if (string.IsNullOrWhiteSpace(code)) return false;

        using var validate = await TwoFactorRequestAsync(HttpMethod.Get, "https://gsa.apple.com/grandslam/GsService2/validate", dsid, idms, ct);
        validate.Headers.TryAddWithoutValidation("Accept", "text/x-xml-plist");
        validate.Headers.TryAddWithoutValidation("security-code", code.Trim());
        using var resp = await Http.Client.SendAsync(validate, ct);
        var bytes = await resp.Content.ReadAsByteArrayAsync(ct);
        try
        {
            var dict = Plist.ParseDict(bytes);
            var ec = (dict.Dict("Status") ?? dict).Int("ec") ?? 0;
            if (ec != 0) throw new UserException("The verification code wasn't accepted. Try again.");
        }
        catch (FormatException)
        {
            if (!resp.IsSuccessStatusCode) throw new UserException("The verification code wasn't accepted. Try again.");
        }
        return true;
    }

    private async Task<bool> SmsAsync(string dsid, string idms, TwoFactorPrompt prompt, CancellationToken ct)
    {
        Log.Write("Apple requires SMS verification – sending a code to your trusted phone number.");
        var body = new JsonObject { ["phoneNumber"] = new JsonObject { ["id"] = 1 }, ["mode"] = "sms" };
        using (var send = await TwoFactorRequestAsync(HttpMethod.Put, "https://gsa.apple.com/auth/verify/phone/", dsid, idms, ct))
        {
            send.Headers.TryAddWithoutValidation("Accept", "application/json, text/javascript, */*");
            send.Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json");
            using var r = await Http.Client.SendAsync(send, ct);
            if (!r.IsSuccessStatusCode)
                throw new UserException($"Apple couldn't send the SMS ({(int)r.StatusCode}).");
        }

        var code = await prompt("You got an SMS with a six-digit code. Enter it here:");
        if (string.IsNullOrWhiteSpace(code)) return false;

        body["securityCode"] = new JsonObject { ["code"] = code.Trim() };
        using var verify = await TwoFactorRequestAsync(HttpMethod.Post, "https://gsa.apple.com/auth/verify/phone/securitycode", dsid, idms, ct);
        verify.Headers.TryAddWithoutValidation("Accept", "application/json, text/javascript, */*");
        verify.Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json");
        using var resp = await Http.Client.SendAsync(verify, ct);
        if (!resp.IsSuccessStatusCode)
            throw new UserException("The SMS code wasn't accepted. Try again.");
        return true;
    }

    // ---------------- Xcode token ----------------

    private async Task<AppleSession> FetchXcodeTokenAsync(string appleId, Dictionary<string, object> spd, CancellationToken ct)
    {
        var dsid = spd.Str("adsid") ?? throw new UserException("Apple returned no adsid.");
        var idms = spd.Str("GsIdmsToken") ?? throw new UserException("Apple returned no GsIdmsToken.");
        var sk = spd.Data("sk") ?? throw new UserException("Apple returned no sk.");
        var c = spd.Data("c") ?? throw new UserException("Apple returned no c.");

        var checksum = HMACSHA256.HashData(sk, Encoding.UTF8.GetBytes("apptokens" + dsid + XcodeApp));
        var resp = await GsaRequestAsync(new Dictionary<string, object>
        {
            ["app"] = new List<object> { XcodeApp },
            ["c"] = c,
            ["checksum"] = checksum,
            ["o"] = "apptokens",
            ["t"] = idms,
            ["u"] = dsid,
        }, ct);
        CheckStatus(resp);

        var et = resp.Data("et") ?? throw new UserException("Apple returned no Xcode token.");
        var plain = DecryptGcm(et, sk);
        var tokens = Plist.ParseDict(plain).Dict("t")?.Dict(XcodeApp) ?? throw new UserException("The Xcode token is missing from the response.");
        var token = tokens.Str("token") ?? throw new UserException("The Xcode token is empty.");
        var expiry = tokens.Int("expiry") is long ms ? DateTimeOffset.FromUnixTimeMilliseconds(ms).UtcDateTime : DateTime.UtcNow.AddHours(12);
        Log.Write($"Signed in as {appleId}.");
        return new AppleSession(appleId, dsid, token, expiry);
    }

    /// <summary>"XYZ" header (3 bytes, also the AAD) + 16-byte IV + AES-256-GCM ciphertext and tag.</summary>
    internal static byte[] DecryptGcm(byte[] data, byte[] key)
    {
        if (data.Length < 3 + 16 + 16) throw new UserException("Encrypted token is too short.");
        var header = data[..3];
        var iv = data[3..19];
        var ciphertext = data[19..];
        var gcm = new GcmBlockCipher(new AesEngine());
        gcm.Init(false, new AeadParameters(new KeyParameter(key), 128, iv, header));
        var output = new byte[gcm.GetOutputSize(ciphertext.Length)];
        int len = gcm.ProcessBytes(ciphertext, 0, ciphertext.Length, output, 0);
        len += gcm.DoFinal(output, len);
        return output[..len];
    }
}

/// <summary>
/// SRP-6a client with the variant Apple's GrandSlam uses (RFC 5054 2048-bit group, SHA-256,
/// padded k and u, username left out of x but included in M1).
/// </summary>
internal sealed class SrpClient
{
    private static readonly BigInteger N = FromBc(Srp6StandardGroups.rfc5054_2048.N);
    private static readonly BigInteger G = FromBc(Srp6StandardGroups.rfc5054_2048.G);
    private static readonly int Width = Bytes(N).Length; // 256

    private readonly string _username;
    private readonly BigInteger _a;
    private readonly BigInteger _A;
    private byte[]? _m1;
    private byte[]? _k;

    public byte[] PublicA => Bytes(_A);
    public byte[] SessionKey => _k ?? throw new InvalidOperationException();

    public SrpClient(string username, byte[]? privateA = null)
    {
        _username = username;
        _a = privateA != null ? FromBytes(privateA) : FromBytes(RandomNumberGenerator.GetBytes(32));
        _A = BigInteger.ModPow(G, _a, N);
    }

    public static byte[] DerivePassword(string password, byte[] salt, int iterations, string protocol)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(password));
        byte[] input = protocol == "s2k_fo" ? Encoding.ASCII.GetBytes(Convert.ToHexString(hash).ToLowerInvariant()) : hash;
        return Rfc2898DeriveBytes.Pbkdf2(input, salt, iterations, HashAlgorithmName.SHA256, 32);
    }

    public byte[] ProcessChallenge(byte[] salt, byte[] bBytes, byte[] passwordKey)
    {
        var B = FromBytes(bBytes);
        if (B % N == 0) throw new UserException("Invalid server response (B).");

        var k = FromBytes(H(Bytes(N), Pad(G)));
        var u = FromBytes(H(Pad(_A), Pad(B)));
        if (u == 0) throw new UserException("Invalid server response (u).");
        var x = FromBytes(H(salt, H(Encoding.UTF8.GetBytes(":"), passwordKey)));

        var gx = BigInteger.ModPow(G, x, N);
        var baseVal = Mod(B - k * gx, N);
        var S = BigInteger.ModPow(baseVal, _a + u * x, N);
        _k = H(Bytes(S));

        var hN = H(Bytes(N));
        var hG = H(Pad(G));
        var xor = new byte[hN.Length];
        for (int i = 0; i < xor.Length; i++) xor[i] = (byte)(hN[i] ^ hG[i]);

        _m1 = H(xor, H(Encoding.UTF8.GetBytes(_username)), salt, Bytes(_A), Bytes(B), _k);
        return _m1;
    }

    public bool VerifyServer(byte[] m2)
    {
        var expected = H(Bytes(_A), _m1!, _k!);
        return CryptographicOperations.FixedTimeEquals(expected, m2);
    }

    public byte[] DecryptCbc(byte[] data)
    {
        var key = HMACSHA256.HashData(SessionKey, Encoding.UTF8.GetBytes("extra data key:"));
        var iv = HMACSHA256.HashData(SessionKey, Encoding.UTF8.GetBytes("extra data iv:"))[..16];
        using var aes = Aes.Create();
        aes.Key = key;
        return aes.DecryptCbc(data, iv, PaddingMode.PKCS7);
    }

    // ---- helpers ----

    internal static byte[] H(params byte[][] parts)
    {
        using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        foreach (var p in parts) sha.AppendData(p);
        return sha.GetHashAndReset();
    }

    internal static BigInteger FromBytes(byte[] b) => new(b, isUnsigned: true, isBigEndian: true);

    internal static byte[] Bytes(BigInteger v) => v.IsZero ? new byte[] { 0 } : v.ToByteArray(isUnsigned: true, isBigEndian: true);

    internal static byte[] Pad(BigInteger v)
    {
        var b = Bytes(v);
        if (b.Length >= Width) return b;
        var r = new byte[Width];
        Buffer.BlockCopy(b, 0, r, Width - b.Length, b.Length);
        return r;
    }

    private static BigInteger Mod(BigInteger a, BigInteger m)
    {
        var r = a % m;
        return r < 0 ? r + m : r;
    }

    private static BigInteger FromBc(Org.BouncyCastle.Math.BigInteger v) => FromBytes(v.ToByteArrayUnsigned());

    // Exposed for the self-test: server side computations.
    internal static (BigInteger N, BigInteger G) Group => (N, G);
}
