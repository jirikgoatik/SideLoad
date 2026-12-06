import Foundation
import CryptoKit
import CommonCrypto

enum Crypto {
    static func sha256(_ parts: Data...) -> Data { sha256(parts) }

    static func sha256(_ parts: [Data]) -> Data {
        var h = SHA256()
        for p in parts { h.update(data: p) }
        return Data(h.finalize())
    }

    static func hmacSHA256(key: Data, _ message: Data) -> Data {
        Data(HMAC<SHA256>.authenticationCode(for: message, using: SymmetricKey(data: key)))
    }

    static func pbkdf2SHA256(password: Data, salt: Data, iterations: Int, length: Int = 32) throws -> Data {
        var out = Data(count: length)
        let status = out.withUnsafeMutableBytes { outPtr in
            password.withUnsafeBytes { pwPtr in
                salt.withUnsafeBytes { saltPtr in
                    CCKeyDerivationPBKDF(CCPBKDFAlgorithm(kCCPBKDF2),
                                         pwPtr.baseAddress?.assumingMemoryBound(to: Int8.self), password.count,
                                         saltPtr.baseAddress?.assumingMemoryBound(to: UInt8.self), salt.count,
                                         CCPseudoRandomAlgorithm(kCCPRFHmacAlgSHA256), UInt32(iterations),
                                         outPtr.baseAddress?.assumingMemoryBound(to: UInt8.self), length)
                }
            }
        }
        guard status == kCCSuccess else { throw UserError("PBKDF2 selhalo (\(status)).") }
        return out
    }

    static func aesCBCDecrypt(_ data: Data, key: Data, iv: Data) throws -> Data {
        var out = Data(count: data.count + kCCBlockSizeAES128)
        var moved = 0
        let outCount = out.count
        let status = out.withUnsafeMutableBytes { outPtr in
            data.withUnsafeBytes { inPtr in
                key.withUnsafeBytes { keyPtr in
                    iv.withUnsafeBytes { ivPtr in
                        CCCrypt(CCOperation(kCCDecrypt), CCAlgorithm(kCCAlgorithmAES), CCOptions(kCCOptionPKCS7Padding),
                                keyPtr.baseAddress, key.count, ivPtr.baseAddress,
                                inPtr.baseAddress, data.count, outPtr.baseAddress, outCount, &moved)
                    }
                }
            }
        }
        guard status == kCCSuccess else { throw UserError("Dešifrování odpovědi Apple selhalo (\(status)).") }
        return out.prefix(moved)
    }

    /// Apple's app-token blob: "XYZ" header (3 bytes, also the AAD), 16-byte IV, AES-256-GCM ciphertext + 16-byte tag.
    static func decryptAppleGCM(_ data: Data, key: Data) throws -> Data {
        guard data.count >= 3 + 16 + 16 else { throw UserError("Šifrovaný token je příliš krátký.") }
        let bytes = [UInt8](data)
        let header = Data(bytes[0..<3])
        let iv = Data(bytes[3..<19])
        let body = Data(bytes[19...])
        let box = try AES.GCM.SealedBox(nonce: AES.GCM.Nonce(data: iv),
                                        ciphertext: body.prefix(body.count - 16),
                                        tag: body.suffix(16))
        return try AES.GCM.open(box, using: SymmetricKey(data: key), authenticating: header)
    }
}
