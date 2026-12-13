import CryptoKit
import Foundation
import Network
import UIKit

/// LiveContainer (github.com/LiveContainer/LiveContainer): one sideloaded app that runs any number of other
/// apps inside it, so only LiveContainer counts toward the free Apple ID's 3 apps.
///
/// SideLoad installs LiveContainer like any app, hands it the signing certificate
/// (livecontainer://certificate?cert=<p12 base64>&password=…, the same link SideStore uses) so it can sign the
/// apps it runs, and sends it .ipa files with livecontainer://install?url=… served from a tiny local web server.
enum LiveContainer {
    static let ipaURL = URL(string: "https://github.com/LiveContainer/LiveContainer/releases/latest/download/LiveContainer.ipa")!
    static let p12Password = "sideload"
    private static let sentKey = "lc.certificateSent"

    static func isLiveContainer(_ bundleId: String) -> Bool { bundleId.lowercased().hasPrefix("com.kdt.livecontainer") }

    static func fingerprint(_ der: Data) -> String { SHA256.hash(data: der).map { String(format: "%02x", $0) }.joined() }

    /// True when LiveContainer already has this certificate.
    static func hasCertificate(_ der: Data?) -> Bool {
        guard let der else { return false }
        return UserDefaults.standard.string(forKey: sentKey) == fingerprint(der)
    }

    static func markSent(_ der: Data) { UserDefaults.standard.set(fingerprint(der), forKey: sentKey) }

    /// Strict query encoding: LiveContainer decodes the value, then base64-decodes it.
    static func encode(_ s: String) -> String {
        s.addingPercentEncoding(withAllowedCharacters: .alphanumerics) ?? s
    }
}

extension AppModel {
    var liveContainerApp: InstalledApp? { apps.first { LiveContainer.isLiveContainer($0.originalBundleId) } }

    /// An .ipa was chosen: ask where it should go when LiveContainer is there, else install it.
    func choose(ipa url: URL) {
        if liveContainerApp != nil { pendingIPA = url } else { install(ipa: url) }
    }

    /// Downloads the newest LiveContainer from GitHub and installs it as a normal app.
    func installLiveContainer() {
        onDevice("Installing LiveContainer…") { model, progress in
            progress(0.01, "Downloading LiveContainer…")
            let (tmp, resp) = try await URLSession.shared.download(from: LiveContainer.ipaURL)
            guard (resp as? HTTPURLResponse)?.statusCode == 200 else { throw UserError("Can't download LiveContainer from GitHub. Try again later.") }
            let ipa = Paths.temp.appendingPathComponent("LiveContainer.ipa")
            try? FileManager.default.removeItem(at: ipa)
            try FileManager.default.moveItem(at: tmp, to: ipa)
            try await model.installCore(ipa: ipa, progress: progress)
            Log.write("LiveContainer is installed. Open it once, then use Settings → LiveContainer → Connect.")
        }
    }

    /// Opens LiveContainer with SideLoad's certificate so it can sign the apps it runs.
    @discardableResult
    func sendCertificateToLiveContainer() -> Bool {
        guard let rec = settings.certificate, let key = Keychain.get("cert.\(rec.teamId)") else {
            alert = "SideLoad has no certificate yet. Install LiveContainer (or any app) with SideLoad first."
            return false
        }
        guard let p12 = try? PKCS12Builder.make(certDER: rec.certDER, keyPKCS1: key, password: LiveContainer.p12Password),
              let url = URL(string: "livecontainer://certificate?cert=\(LiveContainer.encode(p12.base64EncodedString()))&password=\(LiveContainer.p12Password)")
        else { alert = "Couldn't prepare the certificate."; return false }
        UIApplication.shared.open(url) { ok in
            if ok {
                LiveContainer.markSent(rec.certDER)
                Log.write("Sent SideLoad's certificate to LiveContainer.")
            } else {
                Log.write("Couldn't open LiveContainer. Is it installed?")
                Task { @MainActor in self.alert = "Couldn't open LiveContainer. Install it in Settings → LiveContainer." }
            }
        }
        return true
    }

    /// Hands an .ipa to LiveContainer. The first time (or after a new certificate) LiveContainer gets the
    /// certificate first; the app follows when you come back to SideLoad.
    func addToLiveContainer(ipa url: URL) {
        if !LiveContainer.hasCertificate(settings.certificate?.certDER) {
            liveContainerPending = url
            Log.write("LiveContainer needs SideLoad's certificate first. Come back to SideLoad afterwards and the app follows.")
            if !sendCertificateToLiveContainer() { liveContainerPending = nil }
            return
        }
        Task { await sendToLiveContainer(url) }
    }

    /// Called when SideLoad becomes active again.
    func resumeLiveContainer() {
        guard let url = liveContainerPending, LiveContainer.hasCertificate(settings.certificate?.certDER) else { return }
        liveContainerPending = nil
        Task {
            try? await Task.sleep(nanoseconds: 600_000_000)
            await sendToLiveContainer(url)
        }
    }

    private func sendToLiveContainer(_ url: URL) async {
        let name = (try? IPA.read(url).0.name) ?? url.deletingPathExtension().lastPathComponent
        do {
            let server = try LocalIPAServer(file: url)
            let port = try await server.start()
            LocalIPAServer.current = server
            let file = AppModel.safe(url.deletingPathExtension().lastPathComponent) + ".ipa"
            let ipaURL = "http://127.0.0.1:\(port)/\(file)"
            guard let open = URL(string: "livecontainer://install?url=\(LiveContainer.encode(ipaURL))") else { return }
            server.keepAliveInBackground()
            Log.write("Sending \(name) to LiveContainer…")
            let ok = await UIApplication.shared.open(open)
            if !ok {
                server.stop()
                alert = "Couldn't open LiveContainer. Install it in Settings → LiveContainer."
            }
        } catch {
            Log.write("Error: can't send \(name) to LiveContainer: \(error.localizedDescription)")
            alert = "Couldn't send \(name) to LiveContainer: \(error.localizedDescription)"
        }
    }
}

/// Serves one file over http://127.0.0.1 so LiveContainer can download it (it allows local networking).
final class LocalIPAServer: @unchecked Sendable {
    static var current: LocalIPAServer?

    private let file: URL
    private let listener: NWListener
    private let queue = DispatchQueue(label: "sideload.ipa-server")
    private var task: UIBackgroundTaskIdentifier = .invalid
    private var stopTimer: DispatchWorkItem?

    init(file: URL) throws {
        self.file = file
        let params = NWParameters.tcp
        params.requiredInterfaceType = .loopback
        listener = try NWListener(using: params, on: .any)
    }

    func start() async throws -> UInt16 {
        try await withCheckedThrowingContinuation { (cont: CheckedContinuation<UInt16, Error>) in
            var resumed = false
            listener.stateUpdateHandler = { [weak self] state in
                guard !resumed else { return }
                switch state {
                case .ready: resumed = true; cont.resume(returning: self?.listener.port?.rawValue ?? 0)
                case .failed(let e): resumed = true; cont.resume(throwing: e)
                case .cancelled: resumed = true; cont.resume(throwing: CancellationError())
                default: break
                }
            }
            listener.newConnectionHandler = { [weak self] c in self?.serve(c) }
            listener.start(queue: queue)
        }
    }

    /// LiveContainer downloads while SideLoad is in the background: ask iOS for time, stop after 10 minutes.
    @MainActor func keepAliveInBackground() {
        task = UIApplication.shared.beginBackgroundTask(withName: "Send to LiveContainer") { [weak self] in self?.stop() }
        let stop = DispatchWorkItem { [weak self] in self?.stop() }
        stopTimer = stop
        DispatchQueue.main.asyncAfter(deadline: .now() + 600, execute: stop)
    }

    func stop() {
        listener.cancel()
        DispatchQueue.main.async { [self] in
            stopTimer?.cancel()
            if task != .invalid { UIApplication.shared.endBackgroundTask(task); task = .invalid }
            if LocalIPAServer.current === self { LocalIPAServer.current = nil }
        }
    }

    private func serve(_ c: NWConnection) {
        c.start(queue: queue)
        c.receive(minimumIncompleteLength: 1, maximumLength: 65536) { [weak self] data, _, _, _ in
            guard let self else { c.cancel(); return }
            let request = String(decoding: data ?? Data(), as: UTF8.self)
            guard let size = (try? self.file.resourceValues(forKeys: [.fileSizeKey]))?.fileSize,
                  let fh = try? FileHandle(forReadingFrom: self.file) else { c.cancel(); return }
            let header = "HTTP/1.1 200 OK\r\nContent-Type: application/octet-stream\r\nContent-Length: \(size)\r\nConnection: close\r\n\r\n"
            c.send(content: Data(header.utf8), completion: .contentProcessed { _ in
                if request.hasPrefix("HEAD") { try? fh.close(); c.cancel(); return }
                self.pump(fh, c)
            })
        }
    }

    private func pump(_ fh: FileHandle, _ c: NWConnection) {
        guard let chunk = try? fh.read(upToCount: 1 << 20), !chunk.isEmpty else {
            try? fh.close()
            c.send(content: nil, contentContext: .finalMessage, isComplete: true, completion: .contentProcessed { _ in c.cancel() })
            Log.write("LiveContainer downloaded the app; it installs it now.")
            stop()
            return
        }
        c.send(content: chunk, completion: .contentProcessed { [weak self] error in
            if error != nil { try? fh.close(); c.cancel(); return }
            self?.pump(fh, c)
        })
    }
}
