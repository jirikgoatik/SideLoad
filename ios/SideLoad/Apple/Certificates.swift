import Foundation
import Security

/// Minimal DER encoder, enough for a PKCS#10 certificate request.
enum DER {
    static func tlv(_ tag: UInt8, _ content: Data) -> Data {
        var out = Data([tag])
        let n = content.count
        if n < 0x80 { out.append(UInt8(n)) }
        else {
            var len = withUnsafeBytes(of: UInt32(n).bigEndian) { Data($0) }
            while len.first == 0 { len.removeFirst() }
            out.append(0x80 | UInt8(len.count))
            out.append(len)
        }
        out.append(content)
        return out
    }
    static func seq(_ parts: Data...) -> Data { tlv(0x30, parts.reduce(Data(), +)) }
    static func set(_ parts: Data...) -> Data { tlv(0x31, parts.reduce(Data(), +)) }
    static func int(_ v: UInt8) -> Data { tlv(0x02, Data([v])) }
    static let null = Data([0x05, 0x00])
    static func utf8(_ s: String) -> Data { tlv(0x0C, s.utf8Data) }
    static func printable(_ s: String) -> Data { tlv(0x13, s.utf8Data) }
    static func bitString(_ d: Data) -> Data { tlv(0x03, Data([0]) + d) }

    static func oid(_ dotted: String) -> Data {
        let parts = dotted.split(separator: ".").compactMap { UInt64($0) }
        var body = Data([UInt8(parts[0] * 40 + parts[1])])
        for p in parts.dropFirst(2) {
            var stack: [UInt8] = [UInt8(p & 0x7F)]
            var v = p >> 7
            while v > 0 { stack.insert(UInt8(v & 0x7F) | 0x80, at: 0); v >>= 7 }
            body.append(contentsOf: stack)
        }
        return tlv(0x06, body)
    }
}

enum CertificateFactory {
    /// New RSA-2048 key and a CSR for it ("CN=SideLoad, O=SideLoad, C=US", same subject as the PC app).
    /// Returns the private key as PKCS#1 DER and the CSR as PEM.
    static func createKeyAndCSR() throws -> (privateKeyDER: Data, csrPEM: String) {
        var error: Unmanaged<CFError>?
        let attrs: [String: Any] = [kSecAttrKeyType as String: kSecAttrKeyTypeRSA,
                                    kSecAttrKeySizeInBits as String: 2048]
        guard let key = SecKeyCreateRandomKey(attrs as CFDictionary, &error),
              let pub = SecKeyCopyPublicKey(key),
              let pubDER = SecKeyCopyExternalRepresentation(pub, &error) as Data?,
              let privDER = SecKeyCopyExternalRepresentation(key, &error) as Data? else {
            throw UserError("Can't create the certificate key: \(error?.takeRetainedValue().localizedDescription ?? "?")")
        }

        func rdn(_ oid: String, _ value: Data) -> Data { DER.set(DER.seq(DER.oid(oid), value)) }
        let subject = DER.seq(rdn("2.5.4.6", DER.printable("US")),
                              rdn("2.5.4.10", DER.utf8("SideLoad")),
                              rdn("2.5.4.3", DER.utf8("SideLoad")))
        let spki = DER.seq(DER.seq(DER.oid("1.2.840.113549.1.1.1"), DER.null), DER.bitString(pubDER))
        let info = DER.seq(DER.int(0), subject, spki, Data([0xA0, 0x00]))

        guard let sig = SecKeyCreateSignature(key, .rsaSignatureMessagePKCS1v15SHA256, info as CFData, &error) as Data? else {
            throw UserError("CSR nejde podepsat.")
        }
        let csr = DER.seq(info, DER.seq(DER.oid("1.2.840.113549.1.1.11"), DER.null), DER.bitString(sig))
        return (privDER, pem(csr, "CERTIFICATE REQUEST"))
    }

    static func pem(_ der: Data, _ label: String) -> String {
        let b64 = der.base64EncodedString(options: [.lineLength64Characters, .endLineWithLineFeed])
        return "-----BEGIN \(label)-----\n\(b64)\n-----END \(label)-----\n"
    }

    /// Expiry of a DER certificate (via the Security framework's summary is not available on iOS, so parse notAfter).
    static func notAfter(_ certDER: Data) -> Date? {
        // TBSCertificate → validity SEQUENCE { notBefore, notAfter }: find the 2nd UTCTime/GeneralizedTime.
        let b = [UInt8](certDER)
        var found: [Date] = []
        var i = 0
        while i < b.count - 2, found.count < 2 {
            if b[i] == 0x17 || b[i] == 0x18, Int(b[i + 1]) <= 17, i + 2 + Int(b[i + 1]) <= b.count {
                let len = Int(b[i + 1])
                if let s = String(bytes: b[(i + 2)..<(i + 2 + len)], encoding: .ascii), s.hasSuffix("Z") {
                    let f = DateFormatter()
                    f.timeZone = TimeZone(identifier: "UTC")
                    f.locale = Locale(identifier: "en_US_POSIX")
                    f.dateFormat = b[i] == 0x17 ? "yyMMddHHmmss'Z'" : "yyyyMMddHHmmss'Z'"
                    if let d = f.date(from: s) { found.append(d); i += 2 + len; continue }
                }
            }
            i += 1
        }
        return found.count == 2 ? found[1] : nil
    }
}

/// What's inside a .mobileprovision (a CMS-signed plist): pulled out by locating the XML.
struct ProvisioningProfile {
    let name: String
    let teamId: String
    let bundleId: String
    let expires: Date
    let devices: [String]
    let certificates: [Data]
    let isWildcard: Bool

    /// Made for this device and this signing certificate? (An old profile from another device can lack either.)
    func fits(udid: String, certDER: Data?) -> Bool {
        let deviceOK = devices.isEmpty || devices.contains { $0.caseInsensitiveCompare(udid) == .orderedSame }
        let certOK = certDER == nil || certificates.isEmpty || certificates.contains(certDER!)
        return deviceOK && certOK
    }

    init(_ data: Data) throws {
        guard let start = data.range(of: "<?xml".utf8Data), let end = data.range(of: "</plist>".utf8Data) else {
            throw UserError("Can't read the provisioning profile.")
        }
        let plist = try Plist.dict(data.subdata(in: start.lowerBound..<end.upperBound))
        name = plist.str("Name") ?? ""
        teamId = (plist.arr("TeamIdentifier")?.first as? String) ?? ""
        let appId = plist.dict("Entitlements")?.str("application-identifier") ?? ""
        bundleId = appId.hasPrefix(teamId + ".") ? String(appId.dropFirst(teamId.count + 1)) : appId
        isWildcard = bundleId.hasSuffix("*")
        expires = plist["ExpirationDate"] as? Date ?? .distantPast
        devices = plist.arr("ProvisionedDevices")?.compactMap { $0 as? String } ?? []
        certificates = plist.arr("DeveloperCertificates")?.compactMap { $0 as? Data } ?? []
    }
}
