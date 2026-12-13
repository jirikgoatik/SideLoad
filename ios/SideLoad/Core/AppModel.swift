import Foundation
import SwiftUI
import UIKit

/// Toast state shared by all screens (same idea as the PC app's status toast).
struct Activity: Equatable {
    enum State: Equatable { case working, done, failed, cancelled }
    var title: String
    var progress: Double
    var state: State
}

@MainActor
final class AppModel: ObservableObject {
    @Published var settings = Settings.load()
    @Published private(set) var apps: [InstalledApp] = InstalledApp.loadAll()
    @Published private(set) var isSyncing = false         // pulling/pushing apps with the PC
    @Published private(set) var pcName: String?          // nil = PC offline / not linked
    @Published private(set) var pcSeesDevice = false     // the PC has this iPhone connected and can refresh it
    /// Refresh goes through the computer only while it's online and has this iPhone connected.
    var canRefreshViaPC: Bool { pcName != nil && pcSeesDevice }
    @Published private(set) var session: AppleSession?
    @Published var activity: Activity?
    @Published var twoFactorRequest: String?             // shows the code sheet
    @Published var pinRequest = false                    // shows the pairing PIN sheet
    @Published var alert: String?
    @Published var pendingIPA: URL?          // chosen .ipa waiting for "own app or LiveContainer"
    var liveContainerPending: URL?           // sent to LiveContainer once it has the certificate
    @Published private(set) var vpnOn = VPN.isOn
    @Published var showVPNGuide = false                  // "turn on LocalDevVPN" sheet
    @Published private(set) var vpnAddressesOK = !VPN.needsSubnetSetup
    @Published var showAddressGuide = false              // iOS 26.4+: LocalDevVPN addresses in the Wi-Fi subnet
    @Published private(set) var updateAvailable = false  // a newer SideLoad build is on GitHub
    @Published private(set) var latestVersion: String?   // e.g. "1.1.52", from the release title
    var deviceReady: Bool { vpnOn && vpnAddressesOK }

    let pc = PCLink()
    /// Rebuilt when the server in Settings changes (it holds its own copy of the settings).
    private var anisetteCache: Anisette?
    private var anisette: Anisette {
        let wanted = settings.anisetteURL.trimmingCharacters(in: CharacterSet(charactersIn: "/"))
        if let a = anisetteCache, a.serverURL == wanted { return a }
        let a = Anisette(settings: settings) { [weak self] id in
            Task { @MainActor in self?.settings.anisette = id; self?.settings.save() }
        }
        a.onServerSwitch = { [weak self] url in
            Task { @MainActor in self?.settings.anisetteURL = url; self?.settings.save() }
        }
        anisetteCache = a
        return a
    }
    private var twoFactorContinuation: CheckedContinuation<String?, Never>?
    private nonisolated let pinChannel = PinChannel()
    private var work: Task<Void, Never>?
    private var vpnPending: (title: String, body: Work)?
    private var vpnPoll: Timer?
    typealias Work = (AppModel, @escaping (Double, String) -> Void) async throws -> Void

    var udid: String { Keychain.string("device.udid") ?? PairingStore.udid ?? "" }
    var deviceName: String { UIDevice.current.name }
    var isBusy: Bool { activity?.state == .working }
    var hasPassword: Bool { Keychain.string("apple.password") != nil }
    var isLinkedToPC: Bool { Keychain.string("pc.token") != nil }

    init() {
        importBootstrapIfNewer()
        Task { await configurePC(); await refreshPCState() }
        Task { await checkForUpdate() }
    }

    // MARK: updating SideLoad itself (newest GitHub Actions build, signed and installed right here)

    static let latestIpaURL = URL(string: "https://github.com/jirikgoatik/SideLoad/releases/download/ios-latest/SideLoad-iOS.ipa")!
    private static let latestReleaseAPI = URL(string: "https://api.github.com/repos/jirikgoatik/SideLoad/releases/tags/ios-latest")!
    /// Commit this build was made from (CI writes it into Info.plist).
    static var appVersion: String { Bundle.main.object(forInfoDictionaryKey: "CFBundleShortVersionString") as? String ?? "" }
    static var buildCommit: String? { Bundle.main.object(forInfoDictionaryKey: "SideLoadCommit") as? String }

    func checkForUpdate() async {
        var req = URLRequest(url: Self.latestReleaseAPI)
        req.setValue("SideLoad-iOS", forHTTPHeaderField: "User-Agent")
        req.setValue("application/vnd.github+json", forHTTPHeaderField: "Accept")
        guard let (data, resp) = try? await URLSession.shared.data(for: req),
              (resp as? HTTPURLResponse)?.statusCode == 200,
              let json = try? JSONSerialization.jsonObject(with: data) as? [String: Any],
              let latest = json["target_commitish"] as? String else { return }
        updateAvailable = Self.buildCommit.map { $0 != latest } ?? true
        latestVersion = (json["name"] as? String)?.firstMatch(of: /\d+\.\d+(\.\d+)?/).map { String($0.0) }
    }

    /// Downloads the newest SideLoad, signs it with this Apple ID and installs it over itself. No computer needed.
    func updateSelf() {
        onDevice("Updating SideLoad…") { model, progress in
            progress(0.01, "Downloading the newest SideLoad…")
            let (tmp, resp) = try await URLSession.shared.download(from: Self.latestIpaURL)
            guard (resp as? HTTPURLResponse)?.statusCode == 200 else { throw UserError("Can't download the update. Try again later.") }
            let ipa = Paths.ipas.appendingPathComponent("SideLoad-update.ipa")
            try? FileManager.default.removeItem(at: ipa)
            try FileManager.default.moveItem(at: tmp, to: ipa)
            try await model.installCore(ipa: ipa, progress: progress, keepBundleId: Bundle.main.bundleIdentifier)
            model.updateAvailable = false
        }
    }

    // MARK: bootstrap from the PC

    /// The PC embeds SideLoadConfig.plist every time it installs this app; take it over when it's newer.
    private func importBootstrapIfNewer() {
        guard let b = Bootstrap.fromBundle() else { return }
        let last = UserDefaults.standard.double(forKey: "bootstrap.created")
        guard b.created.timeIntervalSince1970 > last else { return }

        if !b.udid.isEmpty { Keychain.setString(b.udid, for: "device.udid") }
        if let t = b.teamId { settings.teamId = t; settings.teamName = b.teamName }
        if let pf = b.pairingFile { try? PairingStore.save(pf) }
        if let rp = b.rpPairingFile { RPPairingStore.save(rp); Log.write("Got a RemotePairing record from the computer.") }
        if let der = b.certificateDER, let key = b.certificateKeyDER, let team = b.teamId {
            settings.certificate = CertificateRecord(teamId: team, certificateId: b.certificateId ?? "",
                                                     serialNumber: b.certificateSerial ?? "", certDER: der,
                                                     expires: CertificateFactory.notAfter(der) ?? .distantFuture)
            Keychain.set(key, for: "cert.\(team)")
        }
        if !b.pcToken.isEmpty {
            Keychain.setString(b.pcToken, for: "pc.token")
            if let d = try? JSONEncoder().encode(PCInfo(name: b.pcName, hosts: b.pcHosts, port: b.pcPort)) {
                UserDefaults.standard.set(d, forKey: "pc.info")
            }
        }
        settings.save()
        UserDefaults.standard.set(b.created.timeIntervalSince1970, forKey: "bootstrap.created")
        Log.write("Took over settings from computer \(b.pcName).")
    }

    private func configurePC() async {
        let info = UserDefaults.standard.data(forKey: "pc.info").flatMap { try? JSONDecoder().decode(PCInfo.self, from: $0) }
        await pc.configure(info, token: Keychain.string("pc.token"))
    }

    /// Finds the PC and, when it answers, brings both app lists in step:
    /// PC apps (with their .ipa) are copied here so this iPhone can refresh them alone,
    /// apps installed or refreshed here are reported to the PC, and removals go both ways.
    /// Just checks whether the PC is online and sees this iPhone (cheap; the My apps screen repeats it).
    func probePC() async {
        pcName = await pc.probe(udid: udid)
        pcSeesDevice = await pc.seesDevice
    }

    func refreshPCState() async {
        await probePC()
        guard pcName != nil, !udid.isEmpty, !isSyncing else { return }
        isSyncing = true
        defer { isSyncing = false }
        // its own task: leaving the screen or ending pull-to-refresh must not cancel half-done copies
        let result = await Task { () -> Error? in
            do { try await self.syncWithPC(); return nil } catch { return error }
        }.value
        if let result { Log.write("Sync with computer: \(result.localizedDescription)") }
    }

    private func syncWithPC() async throws {
        // removals made here while the PC was away
        var pending = Self.pendingForget
        for id in pending { if (try? await pc.forget(bundleId: id, udid: udid)) != nil { pending.removeAll { $0 == id } } }
        Self.pendingForget = pending

        let selfId = Bundle.main.bundleIdentifier ?? ""
        let remote = try await pc.apps(udid: udid).filter { $0.bundleId != selfId && !pending.contains($0.bundleId) }
        var changed = false

        // 1) PC → iPhone: new apps, newer installs (fresh .ipa), later expiry
        for p in remote {
            let local = apps.first { $0.bundleId == p.bundleId }
            let needsIPA = local == nil || !FileManager.default.fileExists(atPath: local!.ipaURL.path)
                || (p.installed > local!.installed.addingTimeInterval(60) && p.version != local!.version)
            var record = local ?? InstalledApp(name: p.name, version: p.version, originalBundleId: p.originalBundleId, bundleId: p.bundleId,
                                               ipaFile: "\(Self.safe(p.originalBundleId)).ipa", iconFile: nil, teamId: settings.teamId,
                                               installed: p.installed, expires: p.expires, viaPC: true)
            if needsIPA {
                let tmp = Paths.temp.appendingPathComponent("pc-\(UUID().uuidString).ipa")
                defer { try? FileManager.default.removeItem(at: tmp) }
                do { try await pc.downloadIPA(bundleId: p.bundleId, udid: udid, to: tmp) }
                catch { Log.write("Can't copy \(p.name) from the computer: \(error.localizedDescription)"); continue }
                let dest = record.ipaURL
                try? FileManager.default.removeItem(at: dest)
                try FileManager.default.moveItem(at: tmp, to: dest)
                if let read = try? IPA.read(dest) {
                    let (info, icon) = read
                    record.name = info.name
                    record.version = info.version
                    if let png = icon?.pngData() {
                        let file = "\(Self.safe(p.bundleId)).png"
                        try? png.write(to: Paths.icons.appendingPathComponent(file))
                        record.iconFile = file
                    }
                }
                Log.write("\(record.name): copied from the computer.")
            }
            if p.expires > record.expires { record.expires = p.expires; record.installed = p.installed }
            record.viaPC = true
            if record != local {
                apps.removeAll { $0.bundleId == p.bundleId }
                apps.append(record)
                changed = true
            }
        }

        // 2) gone from the PC (uninstalled there): drop here too
        let remoteIds = Set(remote.map(\.bundleId))
        for a in apps where a.viaPC && !remoteIds.contains(a.bundleId) {
            apps.removeAll { $0.bundleId == a.bundleId }
            try? FileManager.default.removeItem(at: a.ipaURL)
            Log.write("\(a.name): removed on the computer.")
            changed = true
        }

        // 3) iPhone → PC: apps the PC doesn't know (with their .ipa), newer refreshes done here
        for a in apps {
            let p = remote.first { $0.bundleId == a.bundleId }
            guard p == nil || a.expires > p!.expires.addingTimeInterval(60) else { continue }
            let sendIPA = p == nil || p!.version != a.version
            do {
                try await pc.sync(a, udid: udid, deviceName: deviceName, ipa: sendIPA ? a.ipaURL : nil)
                if let i = apps.firstIndex(where: { $0.bundleId == a.bundleId }), !apps[i].viaPC { apps[i].viaPC = true; changed = true }
            } catch { Log.write("Can't send \(a.name) to the computer: \(error.localizedDescription)") }
        }
        if changed { InstalledApp.saveAll(apps) }
    }

    /// Uninstalls the PC hasn't heard about yet.
    private static var pendingForget: [String] {
        get { UserDefaults.standard.stringArray(forKey: "pc.forget") ?? [] }
        set { UserDefaults.standard.set(newValue, forKey: "pc.forget") }
    }

    // MARK: account

    func signIn(appleId: String, password: String, remember: Bool) {
        run("Signing in…") { model, _ in
            let s = try await model.gsa().signIn(appleId: appleId, password: password, prompt: model.promptTwoFactor)
            let api = DeveloperAPI(anisette: model.anisette, session: s)
            let teams = try await api.listTeams()
            guard let team = teams.first(where: { $0.id == model.settings.teamId }) ?? teams.first else {
                throw UserError("Your Apple ID has no developer team.")
            }
            model.session = s
            model.settings.appleId = appleId
            model.settings.teamId = team.id
            model.settings.teamName = team.name
            model.settings.save()
            Keychain.setString(remember ? password : nil, for: "apple.password")
            Log.write("Team: \(team.name) (\(team.id)).")
        }
    }

    func signOut() {
        session = nil
        Keychain.setString(nil, for: "apple.password")
    }

    private func gsa() -> GSA { GSA(anisette: anisette) }

    private func ensureSession() async throws -> AppleSession {
        if let s = session, s.expires > Date().addingTimeInterval(60) { return s }
        guard !settings.appleId.isEmpty, let pw = Keychain.string("apple.password") else {
            throw UserError("Sign in with your Apple ID (tap the avatar in the top right).")
        }
        let s = try await gsa().signIn(appleId: settings.appleId, password: pw, prompt: promptTwoFactor)
        session = s
        return s
    }

    nonisolated func promptTwoFactor(_ message: String) async -> String? {
        await withCheckedContinuation { c in
            Task { @MainActor in
                self.twoFactorContinuation = c
                self.twoFactorRequest = message
            }
        }
    }

    func answerTwoFactor(_ code: String?) {
        twoFactorRequest = nil
        twoFactorContinuation?.resume(returning: code)
        twoFactorContinuation = nil
    }

    /// Called from the device thread when iOS shows a pairing PIN: blocks that thread until the user answers.
    nonisolated func askPairingPIN() -> String? {
        Task { @MainActor in self.pinRequest = true }
        return pinChannel.wait()
    }

    func answerPIN(_ pin: String?) {
        pinRequest = false
        pinChannel.answer(pin)
    }

    // MARK: install / refresh on the iPhone

    func install(ipa url: URL) {
        onDevice("Installing…") { model, progress in
            try await model.installCore(ipa: url, progress: progress)
        }
    }

    func refresh(_ app: InstalledApp) {
        onDevice("Refreshing \(app.name)…") { model, progress in
            try await model.installCore(ipa: app.ipaURL, progress: progress, existing: app)
        }
    }

    func refreshAll() {
        let due = apps.filter { $0.remaining < Double(settings.refreshDaysBefore) * 86400 }
        guard !due.isEmpty else { alert = "All apps are valid for at least \(settings.refreshDaysBefore) more days."; return }
        onDevice("Refreshing \(due.count) apps…") { model, progress in
            for app in due { try await model.installCore(ipa: app.ipaURL, progress: progress, existing: app) }
        }
    }

    /// SideLoad itself: packs its own bundle (with the PC's config inside) and re-signs it.
    func refreshSelf() {
        onDevice("Refreshing SideLoad…") { model, progress in
            let ipa = Paths.ipas.appendingPathComponent("SideLoad-self.ipa")
            progress(0.02, "Packing SideLoad…")
            try await Task.detached { try IPA.packSelf(to: ipa) }.value
            try await model.installCore(ipa: ipa, progress: progress, keepBundleId: Bundle.main.bundleIdentifier)
        }
    }


    private func deviceLink() -> DeviceLink {
        let link = DeviceLink()
        link.askForPIN = { [weak self] in self?.askPairingPIN() }
        return link
    }

    func installCore(ipa source: URL, progress: @escaping (Double, String) -> Void,
                             existing: InstalledApp? = nil, keepBundleId: String? = nil) async throws {
        do {
            try await installCoreOnce(ipa: source, progress: progress, existing: existing, keepBundleId: keepBundleId)
        } catch {
            if let limit = Self.appLimitMessage(error) { throw UserError(limit) }
            // "A valid provisioning profile for this executable was not found": the profile was made for
            // another UDID (e.g. SideLoad was set up from a different iPhone/iPad). Use the UDID the device
            // reported over the tunnel and try once more with a new profile.
            let text = "\(error.localizedDescription) \(error)"
            guard text.contains("0xe8008015") || text.contains("valid provisioning profile"),
                  let real = DeviceLink.connectedUDID, real.caseInsensitiveCompare(udid) != .orderedSame else { throw error }
            Log.write("This device's UDID is \(real), not \(udid). Fixing it and trying again…")
            Keychain.setString(real, for: "device.udid")
            try await installCoreOnce(ipa: source, progress: progress, existing: existing, keepBundleId: keepBundleId)
        }
    }

    /// installd: "This device has reached the maximum number of installed apps using a free developer profile: {(…)}".
    /// Free Apple IDs may have 3 sideloaded apps on a device at once, counting other tools (SideStore, AltStore…).
    static func appLimitMessage(_ error: Error) -> String? {
        let text = "\(error.localizedDescription) \(error)"
        guard text.contains("maximum number of installed apps") else { return nil }
        var names: [String] = []
        for m in text.matches(of: /"[A-Z0-9]{10}\.([^"\\]+)/) {
            var id = String(m.1)
            if let r = id.range(of: #"\.[A-Z0-9]{10}$"#, options: .regularExpression) { id.removeSubrange(r) }
            let known: [(String, String)] = [("sideload", "SideLoad"), ("sidestore", "SideStore"), ("altstore", "AltStore"),
                                             ("feather", "Feather"), ("livecontainer", "LiveContainer")]
            let name = known.first { id.lowercased().contains($0.0) }?.1 ?? id
            if !names.contains(name) { names.append(name) }
        }
        let list = names.isEmpty ? "" : " Now installed: " + names.joined(separator: ", ") + "."
        return "A free Apple ID can have only 3 sideloaded apps on this device at once (apps from SideStore, AltStore and similar count too).\(list) Delete one you don't need, then try again. Can't find it? On iPad and iPhone it may be hidden: App Library → Hidden."
    }

    private func installCoreOnce(ipa source: URL, progress: @escaping (Double, String) -> Void,
                                 existing: InstalledApp?, keepBundleId: String?) async throws {
        progress(0.03, "Reading .ipa…")
        let (info, icon) = try IPA.read(source)
        guard !udid.isEmpty else { throw UserError("This iPhone's UDID is unknown. Install SideLoad from a computer once.") }

        // keep an unsigned copy for later refreshes
        let stored = existing?.ipaURL ?? Paths.ipas.appendingPathComponent("\(Self.safe(info.bundleId)).ipa")
        if source.standardizedFileURL != stored.standardizedFileURL {
            try? FileManager.default.removeItem(at: stored)
            try FileManager.default.copyItem(at: source, to: stored)
        }

        progress(0.06, "Signing in to Apple ID…")
        let s = try await ensureSession()
        let api = DeveloperAPI(anisette: anisette, session: s)
        guard let team = settings.teamId else { throw UserError("No team selected. Sign in again.") }

        progress(0.12, "Registering device…")
        let devices = try await api.listDevices(team: team)
        if !devices.contains(where: { $0.udid.caseInsensitiveCompare(udid) == .orderedSame }) {
            try await api.registerDevice(team: team, udid: udid, name: deviceName)
        }

        progress(0.18, "Preparing certificate…")
        let (p12, p12Password, certExpires) = try await ensureCertificate(api: api, team: team)

        progress(0.24, "Preparing App ID and profile…")
        let original = existing?.originalBundleId ?? info.bundleId
        // a known app keeps its bundle ID (also one the PC chose, e.g. "keep original bundle ID")
        let bundleId = keepBundleId ?? existing?.bundleId ?? (original.hasSuffix(".\(team)") ? original : "\(original).\(team)")
        let ids = try await api.listAppIDs(team: team)
        var appId = ids.first { $0.identifier.caseInsensitiveCompare(bundleId) == .orderedSame }
        if appId == nil {
            do { appId = try await api.addAppID(team: team, identifier: bundleId, name: Self.appIdName(info.name)) }
            catch let e as DeveloperAPIError {
                throw UserError("Can't create App ID: \(e.text). A free Apple ID allows 10 App IDs per 7 days.")
            }
        }
        let certDER = settings.certificate?.certDER
        var (profileData, profileId) = try await api.downloadProfileWithId(team: team, appIdId: appId!.id)
        var profile = try ProvisioningProfile(profileData)
        if !profile.fits(udid: udid, certDER: certDER), let profileId {
            // e.g. the App ID was made from another iPhone/iPad: its profile lacks this device or certificate
            Log.write("The profile for \(bundleId) was made for another device or certificate; asking Apple for a new one.")
            try? await api.deleteProfile(team: team, id: profileId)
            (profileData, _) = try await api.downloadProfileWithId(team: team, appIdId: appId!.id)
            profile = try ProvisioningProfile(profileData)
        }
        if !profile.fits(udid: udid, certDER: certDER) {
            throw UserError("Apple's profile doesn't include this device (\(udid)) or the signing certificate. Try again in a minute.")
        }

        progress(0.32, "Signing…")
        let work = Paths.temp.appendingPathComponent("sign-\(UUID().uuidString)")
        defer { try? FileManager.default.removeItem(at: work) }
        let signed = work.appendingPathComponent("signed.ipa")
        let opts = settings
        let signingCert = settings.certificate?.certDER
        try await Task.detached(priority: .userInitiated) {
            let app = try IPA.unpack(stored, into: work.appendingPathComponent("unpacked"))
            try Signer.sign(SignJob(app: app, profile: profileData, p12: p12, p12Password: p12Password, bundleId: bundleId,
                                    removeExtensions: opts.removeExtensions, removeWatch: opts.removeWatchApp,
                                    certDER: signingCert, teamId: team))
            try IPA.pack(app: app, to: signed)
        }.value

        progress(0.45, "Installing to iPhone…")
        try await deviceLink().install(ipa: signed) { p in
            Task { @MainActor in progress(0.45 + p * 0.55, p < 0.5 ? "Uploading…" : "Installing…") }
        }

        var iconFile: String?
        if let icon, let png = icon.pngData() {
            iconFile = "\(Self.safe(bundleId)).png"
            try? png.write(to: Paths.icons.appendingPathComponent(iconFile!))
        }
        let expires = min(profile.expires, certExpires)
        let record = InstalledApp(name: info.name, version: info.version, originalBundleId: original, bundleId: bundleId,
                                  ipaFile: stored.lastPathComponent, iconFile: iconFile ?? existing?.iconFile, teamId: team,
                                  installed: Date(), expires: expires, viaPC: existing?.viaPC ?? false)
        apps.removeAll { $0.bundleId == bundleId }
        if keepBundleId == nil { apps.append(record) }
        InstalledApp.saveAll(apps)
        if keepBundleId == nil { Task { await self.refreshPCState() } }   // tell the PC (new expiry / new app)
        Log.write("✔ \(info.name) installed, valid until \(expires.formatted(date: .abbreviated, time: .shortened)).")
    }

    // MARK: certificate (shared with the PC)

    private func ensureCertificate(api: DeveloperAPI, team: String) async throws -> (URL, String, Date) {
        let certs = try await api.listCertificates(team: team)
        func valid(_ r: CertificateRecord?) -> Bool {
            guard let r, r.teamId == team, r.expires > Date().addingTimeInterval(86400) else { return false }
            return certs.contains { Self.sameSerial($0.serialNumber, r.serialNumber) || (!r.certificateId.isEmpty && $0.id == r.certificateId) }
        }

        // 1) ours (from the PC's bootstrap or made here), 2) the PC's current one, 3) a new one
        if !valid(settings.certificate), let fromPC = try? await pc.certificate(teamId: team) {
            let r = CertificateRecord(teamId: team, certificateId: fromPC.certificateId, serialNumber: fromPC.serial,
                                      certDER: fromPC.certDER, expires: fromPC.expires)
            if valid(r) {
                settings.certificate = r
                Keychain.set(fromPC.keyDER, for: "cert.\(team)")
                settings.save()
                Log.write("Took over the certificate from the computer.")
            }
        }
        if !valid(settings.certificate) { try await createCertificate(api: api, team: team, existing: certs) }

        guard let rec = settings.certificate, let key = Keychain.get("cert.\(team)") else { throw UserError("Certificate missing.") }
        let password = "sideload"
        let p12 = Paths.support.appendingPathComponent("signing.p12")
        try PKCS12Builder.make(certDER: rec.certDER, keyPKCS1: key, password: password).write(to: p12, options: .atomic)
        return (p12, password, rec.expires)
    }

    private func createCertificate(api: DeveloperAPI, team: String, existing: [DevCertificate]) async throws {
        let (key, csr) = try CertificateFactory.createKeyAndCSR()
        var created: (id: String, serial: String)
        do {
            created = try await api.submitCSR(team: team, csrPEM: csr, machineName: "SideLoad")
        } catch is DeveloperAPIError {
            // the free account's limit: replace our own old "SideLoad" certificates (the PC gets the new one below)
            for c in existing where c.machineName == "SideLoad" { try await api.revokeCertificate(team: team, serial: c.serialNumber) }
            created = try await api.submitCSR(team: team, csrPEM: csr, machineName: "SideLoad")
        }
        let list = try await api.listCertificates(team: team)
        guard let cert = list.first(where: { Self.sameSerial($0.serialNumber, created.serial) || $0.id == created.id }),
              let der = cert.content else { throw UserError("Couldn't download the new certificate.") }
        let expires = CertificateFactory.notAfter(der) ?? Date().addingTimeInterval(365 * 86400)
        settings.certificate = CertificateRecord(teamId: team, certificateId: cert.id, serialNumber: cert.serialNumber, certDER: der, expires: expires)
        Keychain.set(key, for: "cert.\(team)")
        settings.save()
        Log.write("Created a new certificate.")
        // keep the PC in sync, otherwise its next install would replace ours again
        try? await pc.share(certificate: PCCertificate(teamId: team, certificateId: cert.id, serial: cert.serialNumber,
                                                       certDER: der, keyDER: key, expires: expires))
    }

    // MARK: through the PC

    func refreshViaPC(bundleId: String, name: String) {
        run("Computer is refreshing \(name)…") { model, progress in
            progress(0.1, "Computer is signing and installing…")
            let expires = try await model.pc.refresh(bundleId: bundleId, udid: model.udid)
            if let i = model.apps.firstIndex(where: { $0.bundleId == bundleId }), let expires {
                model.apps[i].expires = expires
                InstalledApp.saveAll(model.apps)
            }
            await model.refreshPCState()
        }
    }


    // MARK: LocalDevVPN

    /// Work that talks to this iPhone needs LocalDevVPN: when it's off, ask for it first and
    /// carry on by itself as soon as the tunnel is up.
    func onDevice(_ title: String, _ body: @escaping Work) {
        guard !isBusy else { Log.write("Busy, ignored: \(title)"); return }
        checkVPN()
        if deviceReady { run(title, body); return }
        vpnPending = (title, body)
        if !vpnOn {
            Log.write("LocalDevVPN is off; waiting for it before: \(title)")
            showVPNGuide = true
            if VPN.hasShortcut { VPN.runShortcut() }
        } else {
            Log.write("LocalDevVPN runs on \(VPN.tunnel.map { VPN.text($0.addr) } ?? "?"), outside the Wi-Fi subnet; iOS 26.4+ refuses that. Waiting before: \(title)")
            showAddressGuide = true
        }
    }

    func checkVPN() {
        let on = VPN.isOn
        if on != vpnOn { Log.write(on ? "LocalDevVPN detected (\(VPN.tunnelAddress ?? "scoped VPN"))." : "No VPN tunnel found.") }
        vpnOn = on
        vpnAddressesOK = !VPN.needsSubnetSetup
        if on && !vpnAddressesOK && showVPNGuide && vpnPending != nil { showVPNGuide = false; showAddressGuide = true }
        guard deviceReady else { return }
        vpnPoll?.invalidate(); vpnPoll = nil
        if showVPNGuide { showVPNGuide = false }
        if showAddressGuide { showAddressGuide = false }
        if let p = vpnPending {
            vpnPending = nil
            Log.write("LocalDevVPN is on; connecting to \(VPN.peerIP).")
            run(p.title, p.body)
        }
    }

    /// The Turn On button: runs the shortcut when there is one, otherwise shows the guide.
    func turnOnVPN() {
        if VPN.hasShortcut { VPN.runShortcut() } else { showVPNGuide = true }
    }

    /// While the guide is open, watch for the tunnel (the user switches apps and comes back).
    func guideAppeared() {
        vpnPoll?.invalidate()
        vpnPoll = Timer.scheduledTimer(withTimeInterval: 1, repeats: true) { [weak self] _ in
            Task { @MainActor in self?.checkVPN() }
        }
    }

    func guideClosed(continueAnyway: Bool) {
        vpnPoll?.invalidate(); vpnPoll = nil
        showVPNGuide = false
        showAddressGuide = false
        guard let p = vpnPending else { return }
        vpnPending = nil
        if continueAnyway { run(p.title, p.body) } else { Log.write("Cancelled, LocalDevVPN wasn't on: \(p.title)") }
    }

    /// sideload://vpn and sideload://vpn-failed, the Shortcuts app's callbacks.
    func handleVPNCallback(success: Bool) {
        checkVPN()
        if !vpnOn {
            if success { Log.write("Shortcut ran, but no VPN is up yet.") }
            else { Log.write("The \(VPN.shortcutName) shortcut didn't run.") }
            showVPNGuide = true
        }
    }

    // MARK: running work with the toast

    private func run(_ title: String, _ body: @escaping Work) {
        guard !isBusy else { Log.write("Busy, ignored: \(title)"); return }
        Log.write(title)
        withAnimation(.spring(response: 0.4, dampingFraction: 1)) { activity = Activity(title: title, progress: 0, state: .working) }
        work = Task {
            let progress: (Double, String) -> Void = { [weak self] p, text in
                self?.activity?.progress = p
                self?.activity?.title = text
            }
            do {
                try await body(self, progress)
                activity = Activity(title: "Done", progress: 1, state: .done)
            } catch is CancellationError {
                activity = Activity(title: "Cancelled", progress: 0, state: .cancelled)
            } catch {
                let msg = error.localizedDescription
                Log.write("Error: \(msg)")
                activity = Activity(title: msg, progress: 0, state: .failed)
            }
            try? await Task.sleep(nanoseconds: 4_000_000_000)
            if activity?.state != .working { withAnimation(.spring(response: 0.4, dampingFraction: 1)) { activity = nil } }
        }
    }

    func cancel() { work?.cancel() }

    // MARK: helpers

    static func safe(_ s: String) -> String { s.replacingOccurrences(of: "[^A-Za-z0-9._-]", with: "_", options: .regularExpression) }

    static func sameSerial(_ a: String, _ b: String) -> Bool {
        let x = a.drop { $0 == "0" }, y = b.drop { $0 == "0" }
        return !x.isEmpty && x.caseInsensitiveCompare(y) == .orderedSame
    }

    static func appIdName(_ name: String) -> String {
        let clean = name.replacingOccurrences(of: "[^A-Za-z0-9 ]", with: "", options: .regularExpression).trimmingCharacters(in: .whitespaces)
        return String(("SideLoad " + (clean.isEmpty ? "App" : clean)).prefix(50))
    }
}

/// Hands the PIN from the UI to the device thread that is waiting for it.
final class PinChannel: @unchecked Sendable {
    private let semaphore = DispatchSemaphore(value: 0)
    private let lock = NSLock()
    private var value: String?
    func wait() -> String? { semaphore.wait(); lock.lock(); defer { lock.unlock() }; return value }
    func answer(_ v: String?) { lock.lock(); value = v; lock.unlock(); semaphore.signal() }
}
