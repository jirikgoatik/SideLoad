import Foundation

/// What the Windows app puts into this app's bundle (SideLoadConfig.plist) when it installs it:
/// the shared signing certificate, the device pairing file, and how to reach the PC.
/// Re-imported whenever the PC installs or refreshes this app with a newer config.
struct Bootstrap {
    var created: Date
    var udid: String
    var deviceName: String
    var appleId: String
    var teamId: String?
    var teamName: String?
    var certificateDER: Data?
    var certificateKeyDER: Data?        // PKCS#1 RSA private key
    var certificateId: String?
    var certificateSerial: String?
    var pairingFile: Data?
    var rpPairingFile: Data?            // RemotePairing record the PC made over USB (iOS 17.4+)
    var pcName: String
    var pcHosts: [String]
    var pcPort: Int
    var pcToken: String

    static func fromBundle() -> Bootstrap? {
        guard let url = Bundle.main.url(forResource: "SideLoadConfig", withExtension: "plist"),
              let data = try? Data(contentsOf: url), let d = try? Plist.dict(data) else { return nil }
        return Bootstrap(
            created: d["Created"] as? Date ?? .distantPast,
            udid: d.str("UDID") ?? "",
            deviceName: d.str("DeviceName") ?? "iPhone",
            appleId: d.str("AppleID") ?? "",
            teamId: d.str("TeamID"),
            teamName: d.str("TeamName"),
            certificateDER: d.data("CertificateDER"),
            certificateKeyDER: d.data("CertificateKey"),
            certificateId: d.str("CertificateID"),
            certificateSerial: d.str("CertificateSerial"),
            pairingFile: d.data("PairingFile"),
            rpPairingFile: d.data("RPPairingFile"),
            pcName: d.str("PCName") ?? "Computer",
            pcHosts: d.arr("PCHosts")?.compactMap { $0 as? String } ?? [],
            pcPort: d.int("PCPort") ?? 51888,
            pcToken: d.str("PCToken") ?? "")
    }
}

/// Persisted PC connection details (token in the keychain).
struct PCInfo: Codable, Equatable {
    var name: String
    var hosts: [String]
    var port: Int
}

enum PairingStore {
    static let url = Paths.support.appendingPathComponent("pairing.plist")
    static var exists: Bool { FileManager.default.fileExists(atPath: url.path) }

    static func save(_ data: Data) throws {
        try data.write(to: url, options: [.atomic, .completeFileProtectionUntilFirstUserAuthentication])
    }

    static var udid: String? {
        guard let d = try? Data(contentsOf: url), let p = try? Plist.dict(d) else { return nil }
        return p.str("UDID")
    }

    /// A pairing file the user put into SideLoad's folder in the Files app / Finder (file sharing).
    static func importFromDocuments() -> Bool {
        let fm = FileManager.default
        guard let items = try? fm.contentsOfDirectory(at: Paths.documents, includingPropertiesForKeys: nil) else { return false }
        var found = false
        for u in items where u.pathExtension.lowercased() == "plist" && RPPairingStore.importFile(u) {
            found = true                        // a RemotePairing file (e.g. iloader's *_rp.plist)
        }
        if found { return true }
        for u in items where ["mobiledevicepairing", "plist"].contains(u.pathExtension.lowercased()) && u.lastPathComponent != "sideload.log" {
            if let d = try? Data(contentsOf: u), let p = try? Plist.dict(d), p["HostPrivateKey"] != nil || p["DeviceCertificate"] != nil {
                try? save(d)
                try? fm.removeItem(at: u)
                return true
            }
        }
        return false
    }
}
