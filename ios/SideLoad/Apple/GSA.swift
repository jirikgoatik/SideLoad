import Foundation

struct AppleSession: Codable {
    var appleId: String
    var dsid: String
    var xcodeToken: String
    var expires: Date
}

/// Asks the user for the six-digit code; nil = cancelled.
typealias TwoFactorPrompt = (_ message: String) async -> String?

/// Apple ID sign-in through GrandSlam (what Xcode uses): SRP-6a, two-factor, then an Xcode app token.
/// A straight port of GsaAuth.cs.
final class GSA {
    private static let gsaURL = URL(string: "https://gsa.apple.com/grandslam/GsService2")!
    private static let xcodeApp = "com.apple.gs.xcode.auth"
    private let anisette: Anisette

    init(anisette: Anisette) { self.anisette = anisette }

    /// Apple refused the client or its identity, not the password.
    private struct StaleIdentity: LocalizedError {
        let code: Int
        var errorDescription: String? {
            "Apple refused the sign-in request (\(code)). Your password is not the problem. Try another anisette server in Settings, or update SideLoad."
        }
    }

    func signIn(appleId: String, password: String, prompt: TwoFactorPrompt) async throws -> AppleSession {
        do { return try await signInOnce(appleId: appleId, password: password, prompt: prompt) } catch let e as StaleIdentity {
            // Apple doesn't like this anisette identity: make a new one and try once more
            Log.write("Apple refused this device's anisette identity (\(e.code)); making a new one.")
            anisette.resetIdentity()
            return try await signInOnce(appleId: appleId, password: password, prompt: prompt)
        }
    }

    private func signInOnce(appleId: String, password: String, prompt: TwoFactorPrompt) async throws -> AppleSession {
        for _ in 0..<3 {
            let (status, spd) = try await srp(appleId: appleId, password: password)
            let au = status.str("au") ?? ""
            if au == "trustedDeviceSecondaryAuth" || au == "secondaryAuth" {
                guard let dsid = spd.str("adsid"), let idms = spd.str("GsIdmsToken") else {
                    throw UserError("Apple returned no two-factor data.")
                }
                let ok = au == "trustedDeviceSecondaryAuth"
                    ? try await trustedDevice(dsid: dsid, idms: idms, prompt: prompt)
                    : try await sms(dsid: dsid, idms: idms, prompt: prompt)
                guard ok else { throw CancellationError() }
                continue
            }
            if !au.isEmpty {
                throw UserError("Apple requires an extra step SideLoad doesn't support (\(au)). Sign in once at appleid.apple.com and try again.")
            }
            return try await fetchXcodeToken(appleId: appleId, spd: spd)
        }
        throw UserError("Sign-in failed even after two-factor authentication.")
    }

    // MARK: SRP

    private func srp(appleId: String, password: String) async throws -> (PlistDict, PlistDict) {
        let client = SRPClient(username: appleId)
        let initResp = try await request(["A2k": client.publicA, "ps": ["s2k", "s2k_fo"], "u": appleId, "o": "init"])
        try checkStatus(initResp)

        let proto = initResp.str("sp") ?? "s2k"
        guard let salt = initResp.data("s"), let iterations = initResp.int("i"),
              let b = initResp.data("B"), let c = initResp.str("c") else { throw UserError("Apple returned no SRP parameters.") }

        let passwordKey = try SRPClient.derivePassword(password, salt: salt, iterations: iterations, protocol: proto)
        let m1 = try client.processChallenge(salt: salt, B: b, passwordKey: passwordKey)

        let complete = try await request(["c": c, "M1": m1, "u": appleId, "o": "complete"])
        try checkStatus(complete)
        guard let m2 = complete.data("M2"), client.verifyServer(m2) else { throw UserError("Apple server verification failed (M2 mismatch).") }
        guard let spdEnc = complete.data("spd") else { throw UserError("Apple returned no spd.") }
        let spd = try Plist.dict(try client.decryptCBC(spdEnc))
        return (complete.dict("Status") ?? [:], spd)
    }

    private func checkStatus(_ response: PlistDict) throws {
        let status = response.dict("Status") ?? response
        let ec = status.int("ec") ?? 0
        guard ec != 0 else { return }
        switch ec {
        case -20101, -22406: throw UserError("Incorrect Apple ID or password.")
        case -20970, -29004, -332000, -22405: throw StaleIdentity(code: Int(ec))
        case -20209: throw UserError("Apple says this Apple ID is locked (-20209). Unlock it at iforgot.apple.com; if it isn't locked, changing its password helps.")
        case -36607: throw UserError("Apple rejected sign-in from this anisette server (-36607). Try another server in Settings.")
        case -20751: throw UserError("Can't sign in (-20751): this Apple ID doesn't have two-factor authentication on.")
        default: throw UserError("Apple: \(status.str("em") ?? "") (\(ec))")
        }
    }

    private func request(_ parameters: PlistDict) async throws -> PlistDict {
        var cpd: PlistDict = ["bootstrap": "true", "icscrec": "true", "pbe": "false", "prkgen": "true",
                             "svct": "iCloud", "loc": "en_US", "capp": "Xcode"]
        for (k, v) in try await anisette.headers() where k != Anisette.routingInfo { cpd[k] = v }
        var req: PlistDict = ["cpd": cpd]
        parameters.forEach { req[$0] = $1 }
        let body: PlistDict = ["Header": ["Version": "1.0.1"], "Request": req]

        var r = URLRequest(url: Self.gsaURL)
        r.httpMethod = "POST"
        r.setValue("text/x-xml-plist", forHTTPHeaderField: "Accept")
        anisette.addClientHeaders(&r)
        r.setValue("text/x-xml-plist", forHTTPHeaderField: "Content-Type")
        r.httpBody = try Plist.xml(body)
        let (data, resp) = try await HTTP.session.data(for: r)
        guard let dict = try? Plist.dict(data) else {
            throw UserError("Apple GSA returned an unexpected response (\((resp as? HTTPURLResponse)?.statusCode ?? 0)).")
        }
        return dict.dict("Response") ?? dict
    }

    // MARK: two-factor

    private func twoFactorRequest(_ method: String, _ url: String, dsid: String, idms: String) async throws -> URLRequest {
        var r = URLRequest(url: URL(string: url)!)
        r.httpMethod = method
        anisette.addClientHeaders(&r)
        r.setValue("en-us", forHTTPHeaderField: "Accept-Language")
        r.setValue("\(dsid):\(idms)".utf8Data.base64EncodedString(), forHTTPHeaderField: "X-Apple-Identity-Token")
        for (k, v) in try await anisette.headers() { r.setValue(v, forHTTPHeaderField: k) }
        return r
    }

    private func trustedDevice(dsid: String, idms: String, prompt: TwoFactorPrompt) async throws -> Bool {
        Log.write("Apple requires two-factor authentication – sending a code to your devices.")
        var trigger = try await twoFactorRequest("GET", "https://gsa.apple.com/auth/verify/trusteddevice", dsid: dsid, idms: idms)
        trigger.setValue("text/x-xml-plist", forHTTPHeaderField: "Accept")
        _ = try await HTTP.session.data(for: trigger)

        guard let code = await prompt("A six-digit code appeared on your Apple devices. Enter it here:")?
            .trimmingCharacters(in: .whitespaces), !code.isEmpty else { return false }

        var validate = try await twoFactorRequest("GET", "https://gsa.apple.com/grandslam/GsService2/validate", dsid: dsid, idms: idms)
        validate.setValue("text/x-xml-plist", forHTTPHeaderField: "Accept")
        validate.setValue(code, forHTTPHeaderField: "security-code")
        let (data, resp) = try await HTTP.session.data(for: validate)
        if let dict = try? Plist.dict(data) {
            if ((dict.dict("Status") ?? dict).int("ec") ?? 0) != 0 { throw UserError("The verification code wasn't accepted. Try again.") }
        } else if let http = resp as? HTTPURLResponse, !(200..<300).contains(http.statusCode) {
            throw UserError("The verification code wasn't accepted. Try again.")
        }
        return true
    }

    private func sms(dsid: String, idms: String, prompt: TwoFactorPrompt) async throws -> Bool {
        Log.write("Apple requires SMS verification – sending a code to your trusted phone number.")
        var body: [String: Any] = ["phoneNumber": ["id": 1], "mode": "sms"]
        var send = try await twoFactorRequest("PUT", "https://gsa.apple.com/auth/verify/phone/", dsid: dsid, idms: idms)
        send.setValue("application/json, text/javascript, */*", forHTTPHeaderField: "Accept")
        send.setValue("application/json", forHTTPHeaderField: "Content-Type")
        send.httpBody = try JSONSerialization.data(withJSONObject: body)
        let (_, sendResp) = try await HTTP.session.data(for: send)
        if let http = sendResp as? HTTPURLResponse, !(200..<300).contains(http.statusCode) {
            throw UserError("Apple couldn't send the SMS (\(http.statusCode)).")
        }

        guard let code = await prompt("You got an SMS with a six-digit code. Enter it here:")?
            .trimmingCharacters(in: .whitespaces), !code.isEmpty else { return false }
        body["securityCode"] = ["code": code]
        var verify = try await twoFactorRequest("POST", "https://gsa.apple.com/auth/verify/phone/securitycode", dsid: dsid, idms: idms)
        verify.setValue("application/json, text/javascript, */*", forHTTPHeaderField: "Accept")
        verify.setValue("application/json", forHTTPHeaderField: "Content-Type")
        verify.httpBody = try JSONSerialization.data(withJSONObject: body)
        let (_, resp) = try await HTTP.session.data(for: verify)
        if let http = resp as? HTTPURLResponse, !(200..<300).contains(http.statusCode) {
            throw UserError("The SMS code wasn't accepted. Try again.")
        }
        return true
    }

    // MARK: Xcode token

    private func fetchXcodeToken(appleId: String, spd: PlistDict) async throws -> AppleSession {
        guard let dsid = spd.str("adsid"), let idms = spd.str("GsIdmsToken"),
              let sk = spd.data("sk"), let c = spd.data("c") else { throw UserError("Apple returned no session data.") }
        let checksum = Crypto.hmacSHA256(key: sk, ("apptokens" + dsid + Self.xcodeApp).utf8Data)
        let resp = try await request(["app": [Self.xcodeApp], "c": c, "checksum": checksum, "o": "apptokens", "t": idms, "u": dsid])
        try checkStatus(resp)
        guard let et = resp.data("et") else { throw UserError("Apple returned no Xcode token.") }
        let plain = try Crypto.decryptAppleGCM(et, key: sk)
        guard let t = try Plist.dict(plain).dict("t")?.dict(Self.xcodeApp), let token = t.str("token") else {
            throw UserError("The Xcode token is missing from the response.")
        }
        let expiry = (t["expiry"] as? NSNumber).map { Date(timeIntervalSince1970: $0.doubleValue / 1000) } ?? Date().addingTimeInterval(12 * 3600)
        Log.write("Signed in to Apple ID.")
        return AppleSession(appleId: appleId, dsid: dsid, xcodeToken: token, expires: expiry)
    }
}
