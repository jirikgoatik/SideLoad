import Foundation

struct PCApp: Codable, Identifiable {
    var id: String { bundleId }
    let name: String
    let version: String
    let bundleId: String
    let originalBundleId: String
    let expires: Date
    let installed: Date
}

struct PCCertificate: Codable {
    let teamId: String
    let certificateId: String
    let serial: String
    let certDER: Data
    let keyDER: Data
    let expires: Date
}

/// Talks to the SideLoad Windows app over the local network (its small HTTP API on port 51888).
/// The PC address and a shared token come from the bootstrap the PC embedded when it installed this app.
actor PCLink {
    private var info: PCInfo?
    private var token: String?
    private var activeHost: String?

    private static let session: URLSession = {
        let c = URLSessionConfiguration.ephemeral
        c.timeoutIntervalForRequest = 600
        c.timeoutIntervalForResource = 1800
        c.waitsForConnectivity = false
        return URLSession(configuration: c)
    }()

    private static let decoder: JSONDecoder = {
        let d = JSONDecoder()
        d.dateDecodingStrategy = .iso8601
        d.dataDecodingStrategy = .base64
        return d
    }()

    func configure(_ info: PCInfo?, token: String?) {
        self.info = info
        self.token = token
        activeHost = nil
    }

    var isConfigured: Bool { info != nil && !(token ?? "").isEmpty }

    /// Finds a reachable address (tries all known ones at once). Returns the PC's name, or nil when offline.
    /// Whether the PC saw this iPhone (cable or Wi-Fi sync) at the last probe: only then can it refresh apps.
    private(set) var seesDevice = false

    func probe(udid: String = "") async -> String? {
        guard let info, let token, !token.isEmpty else { return nil }
        let hosts = activeHost.map { [$0] + info.hosts.filter { $0 != activeHost } } ?? info.hosts
        return await withTaskGroup(of: (String, String, Bool)?.self) { group in
            for host in hosts {
                group.addTask {
                    let q = udid.addingPercentEncoding(withAllowedCharacters: .urlQueryAllowed) ?? ""
                    var r = URLRequest(url: URL(string: "http://\(host):\(info.port)/api/hello?udid=\(q)")!)
                    r.timeoutInterval = 2.5
                    r.setValue(token, forHTTPHeaderField: "X-SideLoad-Token")
                    guard let (data, resp) = try? await Self.session.data(for: r),
                          (resp as? HTTPURLResponse)?.statusCode == 200,
                          let json = try? JSONSerialization.jsonObject(with: data) as? [String: Any] else { return nil }
                    return (host, json["name"] as? String ?? info.name, json["connected"] as? Bool ?? false)
                }
            }
            for await result in group {
                if let (host, name, connected) = result {
                    group.cancelAll()
                    activeHost = host
                    seesDevice = connected
                    return name
                }
            }
            activeHost = nil
            seesDevice = false
            return nil
        }
    }

    func apps(udid: String) async throws -> [PCApp] {
        try Self.decoder.decode([PCApp].self, from: try await call("GET", "apps", ["udid": udid]))
    }

    func downloadIPA(bundleId: String, udid: String, to url: URL) async throws {
        let data = try await call("GET", "ipa", ["bundleId": bundleId, "udid": udid])
        try data.write(to: url, options: .atomic)
    }

    /// The PC signs and installs it (over USB or Wi-Fi sync). Returns the new expiry.
    func refresh(bundleId: String, udid: String) async throws -> Date? {
        let data = try await call("POST", "refresh", ["bundleId": bundleId, "udid": udid])
        return (try? JSONSerialization.jsonObject(with: data) as? [String: Any])?["expires"]
            .flatMap { $0 as? String }.flatMap { ISO8601DateFormatter().date(from: $0) }
    }

    func install(ipa: URL, udid: String) async throws {
        _ = try await call("POST", "install", ["udid": udid, "name": ipa.lastPathComponent], body: try Data(contentsOf: ipa))
    }

    /// Reports an app installed or refreshed on this iPhone; `ipa` (the unsigned copy) when the PC doesn't have it yet.
    func sync(_ app: InstalledApp, udid: String, deviceName: String, ipa: URL?) async throws {
        let iso = ISO8601DateFormatter()
        var q = ["udid": udid, "deviceName": deviceName, "bundleId": app.bundleId, "originalBundleId": app.originalBundleId,
                 "name": app.name, "version": app.version, "installed": iso.string(from: app.installed),
                 "expires": iso.string(from: app.expires)]
        if let t = app.teamId { q["teamId"] = t }
        _ = try await call("POST", "sync", q, body: try ipa.map { try Data(contentsOf: $0, options: .mappedIfSafe) })
    }

    /// The app was uninstalled here: the PC drops it from its list.
    func forget(bundleId: String, udid: String) async throws {
        _ = try await call("POST", "forget", ["bundleId": bundleId, "udid": udid])
    }

    func certificate(teamId: String) async throws -> PCCertificate? {
        let data = try await call("GET", "certificate", ["teamId": teamId])
        return try? Self.decoder.decode(PCCertificate.self, from: data)
    }

    /// Tells the PC about a certificate created here, so both keep signing with the same one.
    func share(certificate c: PCCertificate) async throws {
        let enc = JSONEncoder()
        enc.dateEncodingStrategy = .iso8601
        enc.dataEncodingStrategy = .base64
        _ = try await call("POST", "certificate", [:], body: try enc.encode(c), contentType: "application/json")
    }

    private func call(_ method: String, _ path: String, _ query: [String: String], body: Data? = nil,
                      contentType: String = "application/octet-stream") async throws -> Data {
        guard let info, let token else { throw UserError("Not linked to SideLoad on a computer.") }
        if activeHost == nil, await probe() == nil {
            throw UserError("Computer \(info.name) isn't reachable. Open SideLoad on it and stay on the same Wi-Fi.")
        }
        var comps = URLComponents(string: "http://\(activeHost!):\(info.port)/api/\(path)")!
        comps.queryItems = query.map { URLQueryItem(name: $0, value: $1) }
        var r = URLRequest(url: comps.url!)
        r.httpMethod = method
        r.setValue(token, forHTTPHeaderField: "X-SideLoad-Token")
        if let body {
            r.httpBody = body
            r.setValue(contentType, forHTTPHeaderField: "Content-Type")
        }
        let (data, resp) = try await Self.session.data(for: r)
        let status = (resp as? HTTPURLResponse)?.statusCode ?? 0
        guard status == 200 else {
            let msg = (try? JSONSerialization.jsonObject(with: data) as? [String: Any])?["error"] as? String
            throw UserError(msg ?? "Computer answered with error \(status).")
        }
        return data
    }
}
