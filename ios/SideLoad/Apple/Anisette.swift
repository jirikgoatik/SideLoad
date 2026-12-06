import Foundation

/// Anisette ("machine identity" headers Apple's servers require) from a public anisette v3 server,
/// exactly like the PC app: the server runs Apple's provisioning code, the identity stays on this iPhone.
final class Anisette {
    private var settings: Settings
    private let onIdentity: (AnisetteIdentity) -> Void
    /// Called when the chosen server was down and another one from the list took over.
    var onServerSwitch: ((String) -> Void)?
    private var serverClientInfo: String?
    private var serverUserAgent: String?

    init(settings: Settings, onIdentity: @escaping (AnisetteIdentity) -> Void) {
        self.settings = settings
        self.onIdentity = onIdentity
    }

    var clientInfo: String { settings.clientInfo.isEmpty ? (serverClientInfo ?? "") : settings.clientInfo }
    var userAgent: String { settings.clientUserAgent.isEmpty ? (serverUserAgent ?? "akd/1.0") : settings.clientUserAgent }
    private var server: String { settings.anisetteURL.trimmingCharacters(in: CharacterSet(charactersIn: "/")) }
    var serverURL: String { server }

    func headers() async throws -> [String: String] {
        try await ensureClientInfo()
        var id = settings.anisette
        if id == nil || id!.serverURL != server || id!.clientInfo != clientInfo || Keychain.string("anisette.adipb") == nil {
            id = try await provision()
        }
        if let h = try await requestHeaders(id!) { return h }
        Log.write("Anisette: identity invalid, provisioning again.")
        id = try await provision()
        guard let h = try await requestHeaders(id!) else { throw UserError("Anisette server returned no headers even after re-provisioning.") }
        return h
    }

    private func ensureClientInfo() async throws {
        guard serverClientInfo == nil else { return }
        do {
            try await fetchClientInfo()
        } catch {
            // the server is down: take the first other server from the list that answers
            let down = server
            if AnisetteServers.cached.count < 2 { try? await AnisetteServers.load() }
            for other in AnisetteServers.cached where other != down {
                guard await AnisetteServers.isUp(other) else { continue }
                Log.write("Anisette server \(down) isn't answering; switched to \(other).")
                settings.anisetteURL = other
                onServerSwitch?(other)
                try await fetchClientInfo()
                return
            }
            throw error
        }
    }

    private func fetchClientInfo() async throws {
        do {
            let (data, _) = try await HTTP.session.data(from: URL(string: "\(server)/v3/client_info")!)
            let json = try JSONSerialization.jsonObject(with: data) as? [String: Any]
            serverClientInfo = json?["client_info"] as? String
            serverUserAgent = json?["user_agent"] as? String
        } catch {
            throw UserError("Can't reach anisette server \(server): \(error.localizedDescription). Try another server in Settings.")
        }
    }

    private static func localUserId(_ identifier: Data) -> String { Crypto.sha256(identifier).hex }

    private static func deviceId(_ identifier: Data) -> String {
        let h = identifier.hex
        let c = Array(h)
        return "\(String(c[0..<8]))-\(String(c[8..<12]))-\(String(c[12..<16]))-\(String(c[16..<20]))-\(String(c[20...]))"
    }

    private static func clientTime() -> String {
        let f = ISO8601DateFormatter()
        f.formatOptions = [.withInternetDateTime]
        return f.string(from: Date())
    }

    private func provisioningHeaders(_ identifier: Data) -> [String: String] {
        ["X-Mme-Client-Info": clientInfo,
         "User-Agent": userAgent,
         "X-Apple-I-MD-LU": Self.localUserId(identifier),
         "X-Mme-Device-Id": Self.deviceId(identifier),
         "X-Apple-I-Client-Time": Self.clientTime(),
         "X-Apple-I-TimeZone": "UTC",
         "X-Apple-Locale": "en_US",
         "X-Apple-I-MD-RINFO": "17106176",
         "X-Apple-I-SRL-NO": "0",
         "Accept": "*/*"]
    }

    private func provision() async throws -> AnisetteIdentity {
        Log.write("Anisette: provisioning a new identity via \(server)…")
        let identifier = Data.random(16)

        var lookup = URLRequest(url: URL(string: "https://gsa.apple.com/grandslam/GsService2/lookup")!)
        provisioningHeaders(identifier).forEach { lookup.setValue($1, forHTTPHeaderField: $0) }
        let (bagData, _) = try await HTTP.session.data(for: lookup)
        let bag = try Plist.dict(bagData)
        guard let urls = bag.dict("urls"),
              let startURL = urls.str("midStartProvisioning"),
              let endURL = urls.str("midFinishProvisioning") else { throw UserError("Apple lookup returned no provisioning URLs.") }

        let wsURL = URL(string: (server + "/v3/provisioning_session")
            .replacingOccurrences(of: "https://", with: "wss://")
            .replacingOccurrences(of: "http://", with: "ws://"))!
        let ws = HTTP.session.webSocketTask(with: wsURL)
        ws.resume()
        defer { ws.cancel(with: .normalClosure, reason: nil) }

        var adiPb: String?
        while adiPb == nil {
            let message = try await ws.receive()
            let text: String
            switch message {
            case .string(let s): text = s
            case .data(let d): text = String(data: d, encoding: .utf8) ?? ""
            @unknown default: text = ""
            }
            guard let msg = try JSONSerialization.jsonObject(with: text.utf8Data) as? [String: Any] else {
                throw UserError("Anisette server sent an invalid message.")
            }
            switch msg["result"] as? String {
            case "GiveIdentifier":
                try await send(ws, ["identifier": identifier.base64EncodedString()])
            case "GiveStartProvisioningData":
                let resp = try await postApplePlist(startURL, ["Header": PlistDict(), "Request": PlistDict()], identifier)
                guard let spim = resp.dict("Response")?.str("spim") else { throw UserError("Apple returned no spim.") }
                try await send(ws, ["spim": spim])
            case "GiveEndProvisioningData":
                guard let cpim = msg["cpim"] as? String else { throw UserError("Anisette server neposlal cpim.") }
                let resp = try await postApplePlist(endURL, ["Header": PlistDict(), "Request": ["cpim": cpim]], identifier)
                guard let r = resp.dict("Response"), let ptm = r.str("ptm"), let tk = r.str("tk") else {
                    throw UserError("Apple returned no ptm/tk.")
                }
                try await send(ws, ["ptm": ptm, "tk": tk])
            case "ProvisioningSuccess":
                guard let pb = msg["adi_pb"] as? String else { throw UserError("Anisette server neposlal adi_pb.") }
                adiPb = pb
            default:
                throw UserError("Anisette provisioning failed: \(msg["result"] ?? text)")
            }
        }

        Keychain.setString(adiPb, for: "anisette.adipb")
        let id = AnisetteIdentity(identifier: identifier.base64EncodedString(), serverURL: server, clientInfo: clientInfo)
        settings.anisette = id
        onIdentity(id)
        Log.write("Anisette: identity provisioned.")
        return id
    }

    private func send(_ ws: URLSessionWebSocketTask, _ obj: [String: String]) async throws {
        let data = try JSONSerialization.data(withJSONObject: obj)
        try await ws.send(.string(String(data: data, encoding: .utf8)!))
    }

    private func postApplePlist(_ url: String, _ body: PlistDict, _ identifier: Data) async throws -> PlistDict {
        var req = URLRequest(url: URL(string: url)!)
        req.httpMethod = "POST"
        provisioningHeaders(identifier).forEach { req.setValue($1, forHTTPHeaderField: $0) }
        req.setValue("text/x-xml-plist", forHTTPHeaderField: "Content-Type")
        req.httpBody = try Plist.xml(body)
        let (data, resp) = try await HTTP.session.data(for: req)
        if let http = resp as? HTTPURLResponse, !(200..<300).contains(http.statusCode) {
            throw UserError("Apple provisioning server returned \(http.statusCode).")
        }
        return try Plist.dict(data)
    }

    private func requestHeaders(_ id: AnisetteIdentity) async throws -> [String: String]? {
        guard let adiPb = Keychain.string("anisette.adipb"), let identifier = Data(base64Encoded: id.identifier) else { return nil }
        var req = URLRequest(url: URL(string: "\(server)/v3/get_headers")!)
        req.httpMethod = "POST"
        req.setValue("application/json", forHTTPHeaderField: "Content-Type")
        req.httpBody = try JSONSerialization.data(withJSONObject: ["identifier": id.identifier, "adi_pb": adiPb])
        let (data, _) = try await HTTP.session.data(for: req)
        guard let json = try? JSONSerialization.jsonObject(with: data) as? [String: Any] else {
            throw UserError("Anisette server returned an invalid response.")
        }
        guard let md = json["X-Apple-I-MD"] as? String, let mdm = json["X-Apple-I-MD-M"] as? String else {
            Log.write("Anisette get_headers: \(json["result"] ?? "") \(json["message"] ?? "")")
            return nil
        }
        return ["X-Apple-I-MD": md,
                "X-Apple-I-MD-M": mdm,
                "X-Apple-I-MD-RINFO": "17106176",
                "X-Apple-I-MD-LU": Self.localUserId(identifier),
                "X-Mme-Device-Id": Self.deviceId(identifier),
                "X-Apple-I-SRL-NO": "0",
                "X-Apple-I-Client-Time": Self.clientTime(),
                "X-Apple-I-TimeZone": "UTC",
                "X-Apple-Locale": "en_US",
                "X-MMe-Client-Info": clientInfo]
    }
}

enum HTTP {
    static let session: URLSession = {
        let c = URLSessionConfiguration.ephemeral
        c.httpCookieAcceptPolicy = .never
        c.httpShouldSetCookies = false
        c.timeoutIntervalForRequest = 60
        return URLSession(configuration: c)
    }()
}
