import Foundation

/// The public anisette servers SideStore lists (same source as the PC app's server list).
/// Cached, so a fallback server is known even when the list itself can't be loaded.
enum AnisetteServers {
    static let listURL = URL(string: "https://servers.sidestore.io/servers.json")!
    static let defaultServer = "https://new.ani.sidestore.io"

    static var cached: [String] {
        get { UserDefaults.standard.stringArray(forKey: "anisette.servers") ?? [defaultServer] }
        set { UserDefaults.standard.set(newValue, forKey: "anisette.servers") }
    }

    /// Loads the list; Android-ADI servers (kind 0) are left out, Apple rejects them since Nov 2026.
    @discardableResult
    static func load() async throws -> [String] {
        let (data, _) = try await HTTP.session.data(from: listURL)
        guard let json = try JSONSerialization.jsonObject(with: data) as? [String: Any],
              let servers = json["servers"] as? [[String: Any]] else { throw UserError("The server list has an unknown format.") }
        let urls = servers
            .filter { ($0["kind"] as? Int ?? 0) != 0 }
            .sorted { ($0["kind"] as? Int ?? 0) > ($1["kind"] as? Int ?? 0) }
            .compactMap { $0["address"] as? String }
            .filter { $0.hasPrefix("https://") }
            .map { $0.trimmingCharacters(in: CharacterSet(charactersIn: "/")) }
        guard !urls.isEmpty else { throw UserError("The server list is empty.") }
        var unique: [String] = []
        for u in urls where !unique.contains(u) { unique.append(u) }
        cached = unique
        return unique
    }

    /// Whether a server answers its client_info endpoint (a quick health check).
    static func isUp(_ server: String, timeout: TimeInterval = 6) async -> Bool {
        guard let url = URL(string: server.trimmingCharacters(in: CharacterSet(charactersIn: "/")) + "/v3/client_info") else { return false }
        var req = URLRequest(url: url)
        req.timeoutInterval = timeout
        guard let (data, resp) = try? await HTTP.session.data(for: req),
              (resp as? HTTPURLResponse)?.statusCode == 200,
              let json = try? JSONSerialization.jsonObject(with: data) as? [String: Any] else { return false }
        return json["client_info"] != nil
    }
}
