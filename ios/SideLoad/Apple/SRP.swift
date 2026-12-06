import Foundation
import BigInt

/// SRP-6a client in the variant Apple's GrandSlam uses (RFC 5054 2048-bit group, SHA-256,
/// padded k and u, username left out of x but included in M1). Same maths as SrpClient.cs on the PC.
final class SRPClient {
    static let N = BigUInt(
        "AC6BDB41324A9A9BF166DE5E1389582FAF72B6651987EE07FC3192943DB56050A37329CBB4A099ED8193E0757767A13DD52312AB4B03310DCD7F48A9DA04FD50E8083969EDB767B0CF6095179A163AB3661A05FBD5FAAAE82918A9962F0B93B855F97993EC975EEAA80D740ADBF4FF747359D041D5C33EA71D281E446B14773BCA97B43A23FB801676BD207A436C6481F1D2B9078717461A5B9D32E688F87748544523B524B0D57D5EA77A2775D2ECFA032CFBDBF52FB3786160279004E57AE6AF874E7303CE53299CCC041C7BC308D82A5698F3A8D0C38271AE35F8E9DBFBB694B5C803D89F7AE435DE236D525F54759B65E372FCD68EF20FA7111F9E4AFF73",
        radix: 16)!
    static let g = BigUInt(2)
    static let width = 256

    private let username: String
    private let a: BigUInt
    let A: BigUInt
    private var m1: Data?
    private(set) var sessionKey: Data?

    var publicA: Data { Self.bytes(A) }

    init(username: String) {
        self.username = username
        a = BigUInt(Data.random(32))
        A = Self.g.power(a, modulus: Self.N)
    }

    static func derivePassword(_ password: String, salt: Data, iterations: Int, protocol proto: String) throws -> Data {
        let hash = Crypto.sha256(password.utf8Data)
        let input = proto == "s2k_fo" ? hash.hex.utf8Data : hash
        return try Crypto.pbkdf2SHA256(password: input, salt: salt, iterations: iterations)
    }

    func processChallenge(salt: Data, B bData: Data, passwordKey: Data) throws -> Data {
        let N = Self.N, g = Self.g
        let B = BigUInt(bData)
        guard B % N != 0 else { throw UserError("Neplatná odpověď serveru (B).") }

        let k = BigUInt(Crypto.sha256(Self.bytes(N), Self.pad(g)))
        let u = BigUInt(Crypto.sha256(Self.pad(A), Self.pad(B)))
        guard u != 0 else { throw UserError("Neplatná odpověď serveru (u).") }
        let x = BigUInt(Crypto.sha256(salt, Crypto.sha256(":".utf8Data, passwordKey)))

        let kgx = (k * g.power(x, modulus: N)) % N
        let base = (B % N + N - kgx) % N
        let S = base.power(a + u * x, modulus: N)
        let K = Crypto.sha256(Self.bytes(S))
        sessionKey = K

        let hN = [UInt8](Crypto.sha256(Self.bytes(N)))
        let hG = [UInt8](Crypto.sha256(Self.pad(g)))
        let xor = Data(zip(hN, hG).map { $0 ^ $1 })
        let m = Crypto.sha256(xor, Crypto.sha256(username.utf8Data), salt, Self.bytes(A), Self.bytes(B), K)
        m1 = m
        return m
    }

    func verifyServer(_ m2: Data) -> Bool {
        guard let m1, let K = sessionKey else { return false }
        return Crypto.sha256(Self.bytes(A), m1, K) == m2
    }

    func decryptCBC(_ data: Data) throws -> Data {
        guard let K = sessionKey else { throw UserError("SRP není dokončené.") }
        let key = Crypto.hmacSHA256(key: K, "extra data key:".utf8Data)
        let iv = Crypto.hmacSHA256(key: K, "extra data iv:".utf8Data).prefix(16)
        return try Crypto.aesCBCDecrypt(data, key: key, iv: Data(iv))
    }

    static func bytes(_ v: BigUInt) -> Data {
        let d = v.serialize()
        return d.isEmpty ? Data([0]) : d
    }

    static func pad(_ v: BigUInt) -> Data {
        let b = bytes(v)
        return b.count >= width ? b : Data(count: width - b.count) + b
    }
}
