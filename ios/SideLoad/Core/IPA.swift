import Foundation
import UIKit
import ZIPFoundation

struct IPAInfo {
    let name: String
    let bundleId: String
    let version: String
    let minimumOS: String?
}

enum IPA {
    /// Reads Payload/X.app/Info.plist (and optionally the largest icon) straight from the archive.
    static func read(_ url: URL) throws -> (IPAInfo, UIImage?) {
        let archive: Archive
        do { archive = try Archive(url: url, accessMode: .read) }
        catch { throw UserError("The file isn't a valid .ipa (zip).") }

        guard let infoEntry = archive.first(where: { e in
            let p = e.path.split(separator: "/")
            return p.count == 3 && p[0] == "Payload" && p[1].hasSuffix(".app") && p[2] == "Info.plist"
        }) else { throw UserError("The .ipa is missing Payload/*.app/Info.plist.") }

        let info = try Plist.dict(extract(archive, infoEntry))
        guard let bundleId = info.str("CFBundleIdentifier") else { throw UserError("Info.plist has no CFBundleIdentifier.") }
        let name = info.str("CFBundleDisplayName") ?? info.str("CFBundleName") ?? bundleId
        let parsed = IPAInfo(name: name, bundleId: bundleId,
                             version: info.str("CFBundleShortVersionString") ?? info.str("CFBundleVersion") ?? "",
                             minimumOS: info.str("MinimumOSVersion"))

        // icon: names from CFBundleIcons, biggest matching PNG directly in the .app (UIImage decodes Apple's CgBI PNGs)
        let appDir = String(infoEntry.path.dropLast("Info.plist".count))
        var names: [String] = []
        for key in ["CFBundleIcons", "CFBundleIcons~ipad"] {
            if let primary = info.dict(key)?.dict("CFBundlePrimaryIcon") {
                names += primary.arr("CFBundleIconFiles")?.compactMap { $0 as? String } ?? []
                if let n = primary.str("CFBundleIconName") { names.append(n) }
            }
        }
        names += info.arr("CFBundleIconFiles")?.compactMap { $0 as? String } ?? []
        if names.isEmpty { names = ["AppIcon"] }
        let icons = archive.filter { e in
            guard e.path.hasPrefix(appDir), !e.path.dropFirst(appDir.count).contains("/"), e.path.lowercased().hasSuffix(".png") else { return false }
            let file = String(e.path.dropFirst(appDir.count))
            return names.contains { file.hasPrefix(($0 as NSString).deletingPathExtension) }
        }.sorted { $0.uncompressedSize > $1.uncompressedSize }
        var icon: UIImage?
        for e in icons {
            if let d = try? extract(archive, e), let img = UIImage(data: d) { icon = img; break }
        }
        return (parsed, icon)
    }

    private static func extract(_ archive: Archive, _ entry: Entry) throws -> Data {
        var data = Data()
        _ = try archive.extract(entry) { data.append($0) }
        return data
    }

    /// Unpacks an .ipa into a folder and returns the .app inside Payload.
    static func unpack(_ ipa: URL, into dir: URL) throws -> URL {
        try? FileManager.default.removeItem(at: dir)
        try FileManager.default.createDirectory(at: dir, withIntermediateDirectories: true)
        try FileManager.default.unzipItem(at: ipa, to: dir)
        let payload = dir.appendingPathComponent("Payload")
        guard let app = try FileManager.default.contentsOfDirectory(at: payload, includingPropertiesForKeys: nil)
            .first(where: { $0.pathExtension == "app" }) else { throw UserError("The .ipa contains no app (.app).") }
        return app
    }

    /// Packs Payload/<app> back into an .ipa.
    static func pack(app: URL, to ipa: URL) throws {
        let staging = ipa.deletingLastPathComponent().appendingPathComponent("pack-\(UUID().uuidString)")
        let payload = staging.appendingPathComponent("Payload")
        try FileManager.default.createDirectory(at: payload, withIntermediateDirectories: true)
        defer { try? FileManager.default.removeItem(at: staging) }
        try FileManager.default.copyItem(at: app, to: payload.appendingPathComponent(app.lastPathComponent))
        try? FileManager.default.removeItem(at: ipa)
        try FileManager.default.zipItem(at: payload, to: ipa, shouldKeepParent: true, compressionMethod: .deflate)
    }

    /// This app itself as an unsigned-ish .ipa (for refreshing SideLoad on the iPhone).
    static func packSelf(to ipa: URL) throws {
        try pack(app: Bundle.main.bundleURL, to: ipa)
    }
}
