import Foundation
import Zsign
import OpenSSL

struct SignJob {
    var app: URL                 // unpacked .app folder
    var profile: Data
    var p12: URL
    var p12Password: String
    var bundleId: String?
    var removeExtensions: Bool
    var removeWatch: Bool
    var certDER: Data? = nil     // for checking the result
    var teamId: String? = nil
}

/// Signs an unpacked app on the iPhone with zsign (same tool the PC uses), after adjusting the bundle
/// the way the PC does: new bundle id (extensions follow), optionally without extensions / Watch app.
enum Signer {
    static func sign(_ job: SignJob) throws {
        let fm = FileManager.default
        if let info = (try? PropertyListSerialization.propertyList(from: Data(contentsOf: job.app.appendingPathComponent("Info.plist")), format: nil)) as? [String: Any],
           let exe = info["CFBundleExecutable"] as? String, MachO.isEncrypted(job.app.appendingPathComponent(exe)) {
            throw UserError("This .ipa is encrypted (taken straight from the App Store), so iOS won't run it re-signed. Use a decrypted .ipa.")
        }
        if job.removeExtensions {
            for d in ["PlugIns", "Extensions"] { try? fm.removeItem(at: job.app.appendingPathComponent(d)) }
        }
        if job.removeWatch {
            for d in ["Watch", "com.apple.WatchPlaceholder"] { try? fm.removeItem(at: job.app.appendingPathComponent(d)) }
        }
        if let newId = job.bundleId { try rewriteBundleIds(app: job.app, to: newId) }
        // the main app's bundle ID must be exactly the profile's App ID, or installd rejects it (0xe8008015)
        if let want = job.bundleId {
            let info = (try? PropertyListSerialization.propertyList(from: Data(contentsOf: job.app.appendingPathComponent("Info.plist")), format: nil)) as? [String: Any]
            let have = info?["CFBundleIdentifier"] as? String ?? "?"
            guard have == want else { throw UserError("Signing problem: the app's bundle ID is \(have), expected \(want).") }
            Log.write("Signing \(have).")
        }

        let profileURL = job.app.deletingLastPathComponent().appendingPathComponent("sign.mobileprovision")
        try job.profile.write(to: profileURL)
        defer { try? fm.removeItem(at: profileURL) }

        // zsign calls the completion block unconditionally when it finishes, so it must not be nil (that crashed the app).
        // Zsign-Package's `removeProvision` is inverted: only `true` writes embedded.mobileprovision into the app
        // (Feather passes `!removeProvisioning`). Without it iOS rejects every app with 0xe8008015.
        let ok = Zsign.sign(appPath: job.app.path, provisionPath: profileURL.path,
                            p12Path: job.p12.path, p12Password: job.p12Password,
                            removeProvision: true,
                            completion: { success in Log.write(success ? "zsign: signed." : "zsign: signing failed.") })
        guard ok else { throw UserError("Signing failed (zsign). Check the certificate in Settings → Log.") }
        verify(job)
    }

    /// Checks what zsign produced: the profile inside the app, the App ID in the executable's entitlements
    /// and the certificate in its signature. installd rejects any mismatch with 0xe8008015.
    private static func verify(_ job: SignJob) {
        var problems: [String] = []
        let embedded = try? Data(contentsOf: job.app.appendingPathComponent("embedded.mobileprovision"))
        if embedded == nil {
            // safety net: put the profile in ourselves (it's covered by CodeResources only as an omitted file)
            try? job.profile.write(to: job.app.appendingPathComponent("embedded.mobileprovision"))
            problems.append("zsign left out embedded.mobileprovision (added it)")
        } else if embedded != job.profile { problems.append("embedded.mobileprovision is not the new profile") }

        let info = (try? PropertyListSerialization.propertyList(from: Data(contentsOf: job.app.appendingPathComponent("Info.plist")), format: nil)) as? [String: Any]
        guard let exe = info?["CFBundleExecutable"] as? String else { Log.write("Signature check: Info.plist has no CFBundleExecutable."); return }
        // nested bundles left in the app (each needs its own valid signature)
        let fm = FileManager.default
        var nested: [String] = []
        for dir in ["PlugIns", "Extensions", "Watch", "AppClips", "Frameworks"] {
            let items = (try? fm.contentsOfDirectory(atPath: job.app.appendingPathComponent(dir).path)) ?? []
            if !items.isEmpty { nested.append("\(dir): \(items.count)") }
        }
        if !nested.isEmpty { Log.write("Bundle contains " + nested.joined(separator: ", ") + ".") }
        let sig = MachO.signature(job.app.appendingPathComponent(exe), cert: job.certDER)
        if sig.slices == 0 { problems.append("the executable has no code signature") }
        if let team = job.teamId, let id = job.bundleId {
            let want = "\(team).\(id)"
            if sig.appIds.isEmpty { problems.append("no entitlements in the signature") }
            else if sig.appIds.contains(where: { $0 != want }) { problems.append("signature's App ID is \(sig.appIds.joined(separator: ", ")), expected \(want)") }
        }
        if job.certDER != nil, sig.slices > 0, sig.certMatches < sig.slices { problems.append("the executable isn't signed with this certificate (\(sig.certMatches)/\(sig.slices) slices)") }
        if !sig.extraEntitlements.isEmpty { Log.write("Signature: entitlements \(sig.extraEntitlements.sorted().joined(separator: ", ")).") }
        if problems.isEmpty {
            Log.write("Signature check OK (\(sig.slices) slice\(sig.slices == 1 ? "" : "s"), profile, App ID, certificate).")
        } else {
            // log only: a wrong guess here must never block an install that would work
            Log.write("Signature check: " + problems.joined(separator: "; ") + ".")
        }
    }

    /// Main app gets `newId`; nested bundles keep their suffix ("old.widget" → "new.widget").
    private static func rewriteBundleIds(app: URL, to newId: String) throws {
        let infoURL = app.appendingPathComponent("Info.plist")
        guard var info = try PropertyListSerialization.propertyList(from: Data(contentsOf: infoURL), format: nil) as? [String: Any],
              let oldId = info["CFBundleIdentifier"] as? String else { throw UserError("Can't read the app's Info.plist.") }
        guard oldId != newId else { return }
        info["CFBundleIdentifier"] = newId
        try PropertyListSerialization.data(fromPropertyList: info, format: .binary, options: 0).write(to: infoURL)

        // compare real paths: the enumerator may report /private/var/… for /var/…, and handling the main
        // Info.plist twice would turn "app.TEAM" into "app.TEAM.TEAM"
        let mainPath = infoURL.resolvingSymlinksInPath().standardizedFileURL.path
        let e = FileManager.default.enumerator(at: app, includingPropertiesForKeys: nil)
        while let url = e?.nextObject() as? URL {
            guard url.lastPathComponent == "Info.plist", url.resolvingSymlinksInPath().standardizedFileURL.path != mainPath,
                  var d = (try? PropertyListSerialization.propertyList(from: Data(contentsOf: url), format: nil)) as? [String: Any] else { continue }
            var changed = false
            if let id = d["CFBundleIdentifier"] as? String, id.hasPrefix(oldId + "."), !id.hasPrefix(newId + "."), id != newId {
                d["CFBundleIdentifier"] = newId + id.dropFirst(oldId.count); changed = true
            }
            if let wk = d["WKCompanionAppBundleIdentifier"] as? String, wk == oldId { d["WKCompanionAppBundleIdentifier"] = newId; changed = true }
            if changed { try? PropertyListSerialization.data(fromPropertyList: d, format: .binary, options: 0).write(to: url) }
        }
    }
}

/// Builds a PKCS#12 from a certificate and its RSA key (iOS has no API to export one; zsign wants a p12).
enum PKCS12Builder {
    static func make(certDER: Data, keyPKCS1: Data, password: String) throws -> Data {
        var keyPtr: UnsafePointer<UInt8>? = nil
        var certPtr: UnsafePointer<UInt8>? = nil
        let pkey: OpaquePointer? = keyPKCS1.withUnsafeBytes { raw in
            keyPtr = raw.bindMemory(to: UInt8.self).baseAddress
            return d2i_PrivateKey(EVP_PKEY_RSA, nil, &keyPtr, raw.count)
        }
        guard let pkey else { throw UserError("Can't load the certificate key.") }
        defer { EVP_PKEY_free(pkey) }
        let cert: OpaquePointer? = certDER.withUnsafeBytes { raw in
            certPtr = raw.bindMemory(to: UInt8.self).baseAddress
            return d2i_X509(nil, &certPtr, raw.count)
        }
        guard let cert else { throw UserError("Can't load the certificate.") }
        defer { X509_free(cert) }

        guard let p12 = PKCS12_create(password, "SideLoad", pkey, cert, nil, 0, 0, 0, 0, 0) else {
            throw UserError("Can't pack the certificate into a .p12.")
        }
        defer { PKCS12_free(p12) }
        let len = i2d_PKCS12(p12, nil)
        guard len > 0 else { throw UserError("Can't pack the certificate into a .p12.") }
        var out = Data(count: Int(len))
        out.withUnsafeMutableBytes { raw in
            var p: UnsafeMutablePointer<UInt8>? = raw.bindMemory(to: UInt8.self).baseAddress
            _ = i2d_PKCS12(p12, &p)
        }
        return out
    }
}
