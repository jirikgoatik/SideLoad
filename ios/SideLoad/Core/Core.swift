import Foundation

/// An error whose message is meant for the user (Czech), like UserException on the PC side.
struct UserError: LocalizedError {
    let message: String
    init(_ message: String) { self.message = message }
    var errorDescription: String? { message }
}

/// In-app log, shown under Settings → Log and kept in Documents/sideload.log.
@MainActor
final class Log: ObservableObject {
    static let shared = Log()
    @Published private(set) var lines: [String] = []

    nonisolated static func write(_ text: String) {
        let line = "\(stamp())  \(text)"
        fileQueue.sync { appendToFile(line) }          // on disk right away, so it survives a crash
        Task { @MainActor in shared.append(line) }
    }

    private func append(_ line: String) {
        lines.append(line)
        if lines.count > 2000 { lines.removeFirst(lines.count - 2000) }
    }

    private nonisolated static let fileQueue = DispatchQueue(label: "sideload.log")
    private nonisolated static let fileURL = Paths.documents.appendingPathComponent("sideload.log")

    private nonisolated static func stamp() -> String {
        let f = DateFormatter()
        f.dateFormat = "HH:mm:ss"
        return f.string(from: Date())
    }

    private nonisolated static func appendToFile(_ line: String) {
        guard let data = (line + "\n").data(using: .utf8) else { return }
        if let h = try? FileHandle(forWritingTo: fileURL) {
            h.seekToEndOfFile(); h.write(data); try? h.synchronize(); try? h.close()
        } else {
            try? data.write(to: fileURL)
        }
    }

    var text: String { lines.joined(separator: "\n") }
}

enum Paths {
    static let documents = FileManager.default.urls(for: .documentDirectory, in: .userDomainMask)[0]
    static let support: URL = {
        let u = FileManager.default.urls(for: .applicationSupportDirectory, in: .userDomainMask)[0]
            .appendingPathComponent("SideLoad", isDirectory: true)
        try? FileManager.default.createDirectory(at: u, withIntermediateDirectories: true)
        return u
    }()
    static let ipas: URL = dir("ipas")
    static let icons: URL = dir("icons")
    static var temp: URL { FileManager.default.temporaryDirectory }

    private static func dir(_ name: String) -> URL {
        let u = support.appendingPathComponent(name, isDirectory: true)
        try? FileManager.default.createDirectory(at: u, withIntermediateDirectories: true)
        return u
    }
}

// MARK: - property list helpers

typealias PlistDict = [String: Any]

enum Plist {
    static func xml(_ object: Any) throws -> Data {
        try PropertyListSerialization.data(fromPropertyList: object, format: .xml, options: 0)
    }

    static func dict(_ data: Data) throws -> PlistDict {
        guard let d = try PropertyListSerialization.propertyList(from: data, options: [], format: nil) as? PlistDict else {
            throw UserError("Response isn't a dictionary (plist).")
        }
        return d
    }
}

extension Dictionary where Key == String, Value == Any {
    func str(_ k: String) -> String? { self[k] as? String }
    func int(_ k: String) -> Int? {
        if let n = self[k] as? NSNumber { return n.intValue }
        if let s = self[k] as? String { return Int(s) }
        return nil
    }
    func data(_ k: String) -> Data? { self[k] as? Data }
    func dict(_ k: String) -> PlistDict? { self[k] as? PlistDict }
    func arr(_ k: String) -> [Any]? { self[k] as? [Any] }
}

extension Data {
    var hex: String { map { String(format: "%02x", $0) }.joined() }

    static func random(_ count: Int) -> Data {
        var d = Data(count: count)
        _ = d.withUnsafeMutableBytes { SecRandomCopyBytes(kSecRandomDefault, count, $0.baseAddress!) }
        return d
    }
}

extension String {
    var utf8Data: Data { Data(utf8) }
}
