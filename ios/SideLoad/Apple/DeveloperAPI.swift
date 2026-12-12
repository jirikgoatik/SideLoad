import Foundation

struct Team { let id, name, type: String }
struct DevDevice { let id, udid, name: String }
struct DevCertificate { let id, serialNumber, name: String; let machineName: String?; let content: Data? }
struct AppID { let id, identifier, name: String }

struct DeveloperAPIError: LocalizedError {
    let code: Int, text: String, action: String
    var errorDescription: String? { "Apple Developer: \(text) (\(code))" }
}

/// Apple's developer services (same QH65B2 API Xcode uses), port of DeveloperApi.cs.
final class DeveloperAPI {
    private static let base = "https://developerservices2.apple.com/services/QH65B2/"
    private static let clientId = "XABBG36SBA"
    private let anisette: Anisette
    private let session: AppleSession

    init(anisette: Anisette, session: AppleSession) {
        self.anisette = anisette
        self.session = session
    }

    func listTeams() async throws -> [Team] {
        let r = try await send("listTeams.action", team: nil)
        return (r.arr("teams") ?? []).compactMap { $0 as? PlistDict }
            .map { Team(id: $0.str("teamId") ?? "", name: $0.str("name") ?? "", type: $0.str("type") ?? "") }
    }

    func listDevices(team: String) async throws -> [DevDevice] {
        let r = try await send("ios/listDevices.action", team: team)
        return (r.arr("devices") ?? []).compactMap { $0 as? PlistDict }
            .map { DevDevice(id: $0.str("deviceId") ?? "", udid: $0.str("deviceNumber") ?? "", name: $0.str("name") ?? "") }
    }

    func registerDevice(team: String, udid: String, name: String) async throws {
        _ = try await send("ios/addDevice.action", team: team, ["deviceNumber": udid, "name": name])
    }

    func listCertificates(team: String) async throws -> [DevCertificate] {
        let r = try await send("ios/listAllDevelopmentCerts.action", team: team)
        return (r.arr("certificates") ?? []).compactMap { $0 as? PlistDict }.map {
            DevCertificate(id: $0.str("certificateId") ?? "",
                           serialNumber: $0.str("serialNumber") ?? $0.str("serialNum") ?? "",
                           name: $0.str("name") ?? "", machineName: $0.str("machineName"), content: $0.data("certContent"))
        }
    }

    func submitCSR(team: String, csrPEM: String, machineName: String) async throws -> (id: String, serial: String) {
        let r = try await send("ios/submitDevelopmentCSR.action", team: team,
                               ["csrContent": csrPEM, "machineId": UUID().uuidString, "machineName": machineName])
        guard let req = r.dict("certRequest") else { throw UserError("Apple didn't return the created certificate.") }
        return (req.str("certificateId") ?? "", req.str("serialNum") ?? req.str("serialNumber") ?? "")
    }

    func revokeCertificate(team: String, serial: String) async throws {
        _ = try await send("ios/revokeDevelopmentCert.action", team: team, ["serialNumber": serial])
    }

    func listAppIDs(team: String) async throws -> [AppID] {
        let r = try await send("ios/listAppIds.action", team: team)
        return (r.arr("appIds") ?? []).compactMap { $0 as? PlistDict }
            .map { AppID(id: $0.str("appIdId") ?? "", identifier: $0.str("identifier") ?? "", name: $0.str("name") ?? "") }
    }

    func addAppID(team: String, identifier: String, name: String) async throws -> AppID {
        let r = try await send("ios/addAppId.action", team: team, ["identifier": identifier, "name": name])
        guard let a = r.dict("appId") else { throw UserError("Apple didn't return the created App ID.") }
        return AppID(id: a.str("appIdId") ?? "", identifier: a.str("identifier") ?? identifier, name: a.str("name") ?? name)
    }

    func downloadProfile(team: String, appIdId: String) async throws -> Data {
        try await downloadProfileWithId(team: team, appIdId: appIdId).data
    }

    func downloadProfileWithId(team: String, appIdId: String) async throws -> (data: Data, id: String?) {
        let r = try await send("ios/downloadTeamProvisioningProfile.action", team: team, ["appIdId": appIdId])
        guard let pp = r.dict("provisioningProfile"), let p = pp.data("encodedProfile") else { throw UserError("Apple didn't return a provisioning profile.") }
        return (p, pp.str("provisioningProfileId"))
    }

    /// Deleting the team profile makes Apple build a fresh one (current devices and certificates) on the next download.
    func deleteProfile(team: String, id: String) async throws {
        _ = try await send("ios/deleteProvisioningProfile.action", team: team, ["provisioningProfileId": id])
    }

    private func send(_ action: String, team: String?, _ params: PlistDict = [:]) async throws -> PlistDict {
        var body: PlistDict = ["clientId": Self.clientId, "protocolVersion": "QH65B2", "requestId": UUID().uuidString]
        if let team { body["teamId"] = team }
        params.forEach { body[$0] = $1 }

        var r = URLRequest(url: URL(string: "\(Self.base)\(action)?clientId=\(Self.clientId)")!)
        r.httpMethod = "POST"
        r.setValue("Xcode", forHTTPHeaderField: "User-Agent")
        r.setValue("text/x-xml-plist", forHTTPHeaderField: "Accept")
        r.setValue("en-us", forHTTPHeaderField: "Accept-Language")
        r.setValue("com.apple.gs.xcode.auth", forHTTPHeaderField: "X-Apple-App-Info")
        r.setValue("11.2 (11B41)", forHTTPHeaderField: "X-Xcode-Version")
        r.setValue(session.dsid, forHTTPHeaderField: "X-Apple-I-Identity-Id")
        r.setValue(session.xcodeToken, forHTTPHeaderField: "X-Apple-GS-Token")
        for (k, v) in try await anisette.headers() { r.setValue(v, forHTTPHeaderField: k) }
        r.setValue("text/x-xml-plist", forHTTPHeaderField: "Content-Type")
        r.httpBody = try Plist.xml(body)

        let (data, resp) = try await HTTP.session.data(for: r)
        guard let dict = try? Plist.dict(data) else {
            throw UserError("Apple Developer API (\(action)) returned \((resp as? HTTPURLResponse)?.statusCode ?? 0).")
        }
        let code = dict.int("resultCode") ?? 0
        if code != 0 {
            throw DeveloperAPIError(code: code, text: dict.str("userString") ?? dict.str("resultString") ?? "unknown error", action: action)
        }
        return dict
    }
}
