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

    /// Since 25 Dec 2026 Apple answers -20970 ("account information was entered incorrectly") to clients that don't
    /// name the app they sign in for. These go with every request to gsa.apple.com and the developer services,
    /// including the ones that provision the identity (an identity made without them is refused with -332000).
    static let xcodeHeaders = ["X-Apple-Client-App-Name": "Xcode",
                               "X-Apple-I-Client-Bundle-Id": "com.apple.dt.Xcode",
                               "X-Xcode-Version": "27.0 (27A5218g)",
                               "X-Apple-App-Info": "com.apple.gs.xcode.auth",
                               "X-Apple-I-SRL-NO": "C02000000000"]

    /// Only two-factor requests carry this one; sign-in is refused (-22405) when it doesn't match the identity.
    static let routingInfo = "X-Apple-I-MD-RINFO"

    /// What an identity was made with; a different value means it has to be provisioned again.
    private var identityTag: String { clientInfo + "|xcode-1" }

    /// Headers every request to Apple starts with: who we are, and for which app.
    func addClientHeaders(_ r: inout URLRequest) {
        r.setValue(userAgent, forHTTPHeaderField: "User-Agent")
        r.setValue(clientInfo, forHTTPHeaderField: "X-Mme-Client-Info")
        for (k, v) in Self.xcodeHeaders { r.setValue(v, forHTTPHeaderField: k) }
    }

    /// Forget the identity: the next request provisions a new one (Apple then asks for a two-factor code).
    func resetIdentity() { settings.anisette = nil; cachedHeaders = nil }

    /// Servers that run the same provisioning code: an identity made on one works on all of them. When the chosen one
    /// is overloaded the next is asked right away. A server that isn't listed here is never swapped for another.
    private static let interchangeableServers = ["https://ani.iloader.app", "https://new.ani.sidestore.io", "https://ani.sidestore.io",
                                                 "https://ani.sidestore.app", "https://ani.sidestore.zip"]
    private var lastGood: String?

    // One set of headers is good for a while (iloader uses it for 60 s too); an install makes about six requests.
    private static let headersLifetime: TimeInterval = 60
    private var cachedHeaders: (headers: [String: String], key: String, made: Date)?

    private func serversToAsk() -> [String] {
        guard Self.interchangeableServers.contains(server) else { return [server] }
        var list = [server] + Self.interchangeableServers.filter { $0 != server }
        if let good = lastGood, let i = list.firstIndex(of: good) { list.remove(at: i); list.insert(good, at: 0) }
        return list
    }

    private func keep(_ h: [String: String], _ id: AnisetteIdentity) -> [String: String] {
        cachedHeaders = (h, id.identifier + "|" + server, Date())
        return h
    }

    func headers() async throws -> [String: String] {
        try await ensureClientInfo()
        var id = settings.anisette
        if id == nil || id!.serverURL != server || id!.clientInfo != identityTag || Keychain.string("anisette.adipb") == nil {
            id = try await provision()
        }
        if let c = cachedHeaders, c.key == id!.identifier + "|" + server,
           (0..<Self.headersLifetime).contains(Date().timeIntervalSince(c.made)) { return c.headers }
        if let h = try await requestHeaders(id!) { return keep(h, id!) }
        Log.write("Anisette: identity invalid, provisioning again.")
        id = try await provision()
        guard let h = try await requestHeaders(id!) else { throw UserError("Anisette server returned no headers even after re-provisioning.") }
        return keep(h, id!)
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

    private func provisioningHeaders(_ identifier: Data) -> [String: String] {
        ["X-Mme-Client-Info": clientInfo,
         "User-Agent": userAgent,
         "X-Apple-I-MD-LU": Self.localUserId(identifier),
         "X-Mme-Device-Id": Self.deviceId(identifier),
         "Accept": "text/x-xml-plist"].merging(Self.xcodeHeaders) { a, _ in a }
    }

    /// The public servers now and then fail to finish an identity; a second or third try works.
    private func provision() async throws -> AnisetteIdentity {
        for _ in 0..<2 {
            do { return try await provisionOnce() } catch {
                if Task.isCancelled { throw error }
                Log.write("Anisette: \(error.localizedDescription) Trying again…")
                try await Task.sleep(nanoseconds: 1_500_000_000)
            }
        }
        return try await provisionOnce()
    }

    private func provisionOnce() async throws -> AnisetteIdentity {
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
                guard let cpim = msg["cpim"] as? String else { throw UserError("Anisette server sent no cpim.") }
                let resp = try await postApplePlist(endURL, ["Header": PlistDict(), "Request": ["cpim": cpim]], identifier)
                guard let r = resp.dict("Response"), let ptm = r.str("ptm"), let tk = r.str("tk") else {
                    throw UserError("Apple returned no ptm/tk.")
                }
                try await send(ws, ["ptm": ptm, "tk": tk])
            case "ProvisioningSuccess":
                guard let pb = msg["adi_pb"] as? String else { throw UserError("Anisette server sent no adi_pb.") }
                adiPb = pb
            default:
                throw UserError("Anisette server \(server) couldn't create an identity (\(msg["result"] ?? text)). Try another server in Settings.")
            }
        }

        Keychain.setString(adiPb, for: "anisette.adipb")
        let id = AnisetteIdentity(identifier: identifier.base64EncodedString(), serverURL: server, clientInfo: identityTag)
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
        let body = try JSONSerialization.data(withJSONObject: ["identifier": id.identifier, "adi_pb": adiPb])
        var why = ""
        for round in 1...5 {
            for host in serversToAsk() {
                var req = URLRequest(url: URL(string: "\(host)/v3/get_headers")!)
                req.httpMethod = "POST"
                req.timeoutInterval = 8
                req.setValue("application/json", forHTTPHeaderField: "Content-Type")
                req.httpBody = body
                var result = ""
                do {
                    let (data, resp) = try await HTTP.session.data(for: req)
                    let json = (try? JSONSerialization.jsonObject(with: data) as? [String: Any]) ?? [:]
                    if let md = json["X-Apple-I-MD"] as? String, let mdm = json["X-Apple-I-MD-M"] as? String {
                        lastGood = host
                        return ["X-Apple-I-MD": md,
                                "X-Apple-I-MD-M": mdm,
                                "X-Mme-Device-Id": Self.deviceId(identifier),
                                Self.routingInfo: (json[Self.routingInfo] as? String) ?? "17106176"]
                    }
                    result = json["result"] as? String ?? "HTTP \((resp as? HTTPURLResponse)?.statusCode ?? 0)"
                    why = "\(result) \(json["message"] as? String ?? "")".trimmingCharacters(in: .whitespaces)
                } catch {
                    if Task.isCancelled { throw error }
                    why = error.localizedDescription
                }
                Log.write("Anisette get_headers from \(host.replacingOccurrences(of: "https://", with: "")): \(why)")
                // only the server that made the identity can say it's no longer good
                if result == "GetHeadersError" && host == server { return nil }
            }
            // overloaded servers say nothing about the identity: keep it (a new one would need a new two-factor code)
            if round < 5 { try await Task.sleep(nanoseconds: UInt64(round) * 1_000_000_000) }
        }
        throw UserError("Anisette server \(server) is overloaded (\(why)). Try again in a minute or pick another server in Settings.")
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
