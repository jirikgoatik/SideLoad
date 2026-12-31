import Foundation
import Security

struct AnisetteIdentity: Codable, Equatable {
    var identifier: String      // base64, 16 bytes
    var serverURL: String
    var clientInfo: String
    // adi.pb lives in the keychain (key "anisette.adipb")
}

struct CertificateRecord: Codable {
    var teamId: String
    var certificateId: String
    var serialNumber: String
    var certDER: Data
    var expires: Date
    // private key (PKCS#1 DER) lives in the keychain (key "cert.<teamId>")
}

struct Settings: Codable {
    var appleId: String = ""
    var teamId: String?
    var teamName: String?
    var anisetteURL: String = "https://new.ani.sidestore.io"
    var clientInfo: String = Settings.defaultClientInfo
    var clientUserAgent: String = Settings.defaultClientUserAgent
    var anisette: AnisetteIdentity?
    var certificate: CertificateRecord?
    var removeExtensions: Bool = true
    var removeWatchApp: Bool = true
    var autoRefresh: Bool = true
    var refreshDaysBefore: Int = 2
    /// "Refresh via PC" first when the PC is reachable, otherwise on-device.
    var preferPC: Bool = false

    static let defaultClientInfo = "<MacBookPro17,1> <Mac OS X;27.2.1;26B131> <com.apple.AuthKit/1 (com.apple.akd/1.0)>"
    static let defaultClientUserAgent = "akd/1.0 CFNetwork/3896.200.61 Darwin/27.2.0"
    // defaults of earlier versions: replaced on load
    private static let oldClientInfo = "<Mac14,15> <Mac OS X;27.0.1;26A434> <com.apple.AuthKit/1 (com.apple.akd/1.0)>"
    private static let oldClientUserAgent = "akd/1.0 CFNetwork/3896.100.1.1.1 Darwin/27.0.0"

    private static let url = Paths.support.appendingPathComponent("settings.json")

    static func load() -> Settings {
        guard let d = try? Data(contentsOf: url), var s = try? JSONDecoder().decode(Settings.self, from: d) else { return Settings() }
        if s.clientInfo == oldClientInfo { s.clientInfo = defaultClientInfo }
        if s.clientUserAgent == oldClientUserAgent { s.clientUserAgent = defaultClientUserAgent }
        return s
    }

    func save() {
        if let d = try? JSONEncoder().encode(self) { try? d.write(to: Self.url, options: .atomic) }
    }
}

struct InstalledApp: Codable, Identifiable, Hashable {
    var id: String { bundleId }
    var name: String
    var version: String
    var originalBundleId: String
    var bundleId: String
    var ipaFile: String          // file name inside Paths.ipas
    var iconFile: String?        // file name inside Paths.icons
    var teamId: String?
    var installed: Date
    var expires: Date
    /// installed by the PC (we only know about it from the PC) vs. by this iPhone
    var viaPC: Bool = false

    var remaining: TimeInterval { expires.timeIntervalSinceNow }
    var ipaURL: URL { Paths.ipas.appendingPathComponent(ipaFile) }
    var iconURL: URL? { iconFile.map { Paths.icons.appendingPathComponent($0) } }

    static let storeURL = Paths.support.appendingPathComponent("apps.json")

    static func loadAll() -> [InstalledApp] {
        guard let d = try? Data(contentsOf: storeURL) else { return [] }
        let dec = JSONDecoder()
        return (try? dec.decode([InstalledApp].self, from: d)) ?? []
    }

    static func saveAll(_ apps: [InstalledApp]) {
        if let d = try? JSONEncoder().encode(apps) { try? d.write(to: storeURL, options: .atomic) }
    }
}

/// Small keychain wrapper for secrets (password, adi.pb, private keys, PC token).
enum Keychain {
    private static let service = "com.sideload.mobile"

    static func set(_ data: Data?, for key: String) {
        let query: [String: Any] = [kSecClass as String: kSecClassGenericPassword,
                                    kSecAttrService as String: service,
                                    kSecAttrAccount as String: key]
        SecItemDelete(query as CFDictionary)
        guard let data else { return }
        var add = query
        add[kSecValueData as String] = data
        add[kSecAttrAccessible as String] = kSecAttrAccessibleAfterFirstUnlockThisDeviceOnly
        SecItemAdd(add as CFDictionary, nil)
    }

    static func get(_ key: String) -> Data? {
        let query: [String: Any] = [kSecClass as String: kSecClassGenericPassword,
                                    kSecAttrService as String: service,
                                    kSecAttrAccount as String: key,
                                    kSecReturnData as String: true,
                                    kSecMatchLimit as String: kSecMatchLimitOne]
        var out: CFTypeRef?
        return SecItemCopyMatching(query as CFDictionary, &out) == errSecSuccess ? out as? Data : nil
    }

    static func setString(_ s: String?, for key: String) { set(s?.utf8Data, for: key) }
    static func string(_ key: String) -> String? { get(key).flatMap { String(data: $0, encoding: .utf8) } }
}
