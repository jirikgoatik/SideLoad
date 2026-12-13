import Foundation
import Network
import IDevice

/// Talks to this very iPhone's installd through LocalDevVPN: the VPN reflects packets sent to 10.7.0.1
/// back into the device, so the phone's own services look like a paired computer is connecting.
///
/// Like SideStore: iOS 17.4+ uses a RemotePairing tunnel to port 49152 → RSD → AFC + installation_proxy
/// (paired once on this iPhone, or with an imported *_rp.plist). Older iOS: lockdown with the PC's pair record.
final class DeviceLink {
    /// LocalDevVPN's Device IP (see VPN.peerIP).
    static var tunnelIP: String { VPN.peerIP }
    static let rpFallbackPort: UInt16 = 49152
    static let lockdownPort: UInt16 = 62078

    /// The UDID the device itself reported on the last RemotePairing connection (nil = unknown).
    private(set) static var connectedUDID: String?

    /// Called (on a background thread) when the device shows a pairing PIN; return nil to cancel.
    var askForPIN: (() -> String?)?

    // MARK: public API

    func install(ipa: URL, progress: @escaping (Double) -> Void) async throws {
        try await Task.detached(priority: .userInitiated) { [self] in
            try withServices { afc, ip, misagent in
                try check(afc_make_directory(afc, "PublicStaging"))
                func attempt() throws {
                    let remote = "PublicStaging/sideload-\(UUID().uuidString.prefix(8)).ipa"
                    try upload(afc: afc, local: ipa, remote: remote) { progress($0 * 0.5) }
                    let box = Unmanaged.passRetained(ProgressBox { p in progress(0.5 + Double(p) / 200.0) })
                    defer { box.release() }
                    try check(installation_proxy_install_with_callback(ip, remote, nil, { value, ctx in
                        guard let ctx else { return }
                        Unmanaged<ProgressBox>.fromOpaque(ctx).takeUnretainedValue().report(value)
                    }, box.toOpaque()))
                }
                do {
                    try attempt()
                } catch where "\(error)".contains("maximum number of installed apps") {
                    // Like AltStore/SideStore: profiles of apps that are gone stay on the device and still count
                    // toward the free Apple ID's 3 apps. Remove those and try once more.
                    guard Self.removeInactiveProfiles(ip: ip, misagent: misagent) > 0 else { throw error }
                    Log.write("Trying the install again…")
                    try attempt()
                }
            }
        }.value
    }

    /// Removes development provisioning profiles whose app is no longer installed. Returns how many were removed.
    static func removeInactiveProfiles(ip: OpaquePointer, misagent connect: MisagentConnect) -> Int {
        // installed user apps
        var installed = Set<String>()
        var out: UnsafeMutableRawPointer?
        var n: Int = 0
        if let e = installation_proxy_get_apps(ip, "User", nil, 0, &out, &n) {
            Log.write("Profiles: can't list apps: \(Self.message(e))"); return 0
        }
        if let out {
            let arr = out.assumingMemoryBound(to: plist_t?.self)
            for i in 0..<n {
                if let item = plist_dict_get_item(arr[i], "CFBundleIdentifier") {
                    var s: UnsafeMutablePointer<CChar>?
                    plist_get_string_val(item, &s)
                    if let s { installed.insert(String(cString: s)); plist_mem_free(s) }
                }
            }
            idevice_plist_array_free(arr, numericCast(n))
        }
        guard !installed.isEmpty else { Log.write("Profiles: no installed apps found, leaving profiles alone."); return 0 }

        let client: OpaquePointer
        do { client = try connect() } catch { Log.write("Profiles: can't reach the profile service: \(error.localizedDescription)"); return 0 }
        defer { misagent_client_free(client) }

        var profiles: UnsafeMutablePointer<UnsafeMutablePointer<UInt8>?>?
        var lens: UnsafeMutablePointer<Int>?
        var count: Int = 0
        if let e = misagent_copy_all(client, &profiles, &lens, &count) {
            Log.write("Profiles: can't list profiles: \(Self.message(e))"); return 0
        }
        var stale: [(uuid: String, app: String)] = []
        if let profiles, let lens {
            for i in 0..<count {
                guard let p = profiles[i] else { continue }
                let data = Data(bytes: p, count: lens[i])
                guard let start = data.range(of: Data("<?xml".utf8)), let end = data.range(of: Data("</plist>".utf8), in: start.lowerBound..<data.endIndex),
                      let plist = try? PropertyListSerialization.propertyList(from: data[start.lowerBound..<end.upperBound], format: nil) as? [String: Any],
                      let uuid = plist["UUID"] as? String,
                      let ent = plist["Entitlements"] as? [String: Any],
                      let appId = ent["application-identifier"] as? String,
                      ent["get-task-allow"] as? Bool == true else { continue }
                // "TEAMID.bundle.id" → "bundle.id"
                let bundle = appId.split(separator: ".", maxSplits: 1).last.map(String.init) ?? appId
                if bundle.contains("*") || installed.contains(bundle) { continue }
                stale.append((uuid, bundle))
            }
            misagent_free_profiles(profiles, lens, count)
        }
        var removed = 0
        for p in stale {
            if let e = misagent_remove(client, p.uuid) { Log.write("Profiles: can't remove \(p.app): \(Self.message(e))"); continue }
            Log.write("Removed the leftover profile of \(p.app) (the app isn't installed any more).")
            removed += 1
        }
        if stale.isEmpty { Log.write("Profiles: no leftover profiles; all \(installed.count) apps are installed.") }
        return removed
    }

    static func message(_ e: UnsafeMutablePointer<IdeviceFfiError>) -> String {
        defer { idevice_error_free(e) }
        return e.pointee.message.map { String(cString: $0) } ?? "error \(e.pointee.code)"
    }


    /// Quick reachability test for the status card (VPN on and pairing valid).
    func test() async throws {
        try await Task.detached { [self] in try withServices { _, _, _ in } }.value
    }

    // MARK: connection

    typealias MisagentConnect = () throws -> OpaquePointer
    typealias Body = (OpaquePointer, OpaquePointer, @escaping MisagentConnect) throws -> Void

    private func withServices(_ body: Body) throws {
        guard #available(iOS 17.4, *) else {
            if #available(iOS 17.0, *) { try withCoreDeviceProxy(body) } else { try withLockdown(body) }
            return
        }
        // Like SideStore + iloader: a RemotePairing record (asked for once through lockdown with the PC's
        // pair record), then a RemotePairing tunnel to port 49152 → RSD → AFC + installer.
        if RPPairingStore.load() == nil, PairingStore.exists { prepareViaLockdown() }
        var reached = false
        if RPPairingStore.load() != nil {
            do {
                try withRemotePairing { afc, ip, mis in reached = true; try body(afc, ip, mis) }
                return
            } catch where !reached && PairingStore.exists {
                Log.write("Device: RemotePairing failed (\(error.localizedDescription)); trying CoreDeviceProxy.")
            }
        }
        guard PairingStore.exists else {
            throw UserError("No pairing file yet. Connect this iPhone to SideLoad on your computer once (USB), or load a pairing file in Settings.")
        }
        do {
            try withCoreDeviceProxy { afc, ip, mis in reached = true; try body(afc, ip, mis) }
        } catch where !reached {
            Log.write("Device: CoreDeviceProxy failed (\(error.localizedDescription)); trying plain lockdown.")
            try withLockdown(body)
        }
    }

    /// Lockdown over LocalDevVPN with the PC's pair record: turn on Wi-Fi debugging (what Xcode / iloader
    /// do; iOS refuses network services without it) and ask remotepairingd for a RemotePairing record.
    private func prepareViaLockdown() {
        Log.write("Device: setting up RemotePairing through lockdown (\(Self.tunnelIP))…")
        do {
            // 1. EnableWifiDebugging (best effort; lockdownd_connect frees the provider itself on error)
            if let provider = try? lockdownProvider() {
                var ld: OpaquePointer?
                if let e = lockdownd_connect(provider, &ld) {
                    Log.write("Device: lockdown connect: \(describe(e))")
                } else {
                    defer { lockdownd_client_free(ld); idevice_provider_free(provider) }
                    if let pf = loadPairRecord() {
                        defer { idevice_pairing_file_free(pf) }
                        if let e = lockdownd_start_session(ld, pf) {
                            Log.write("Device: lockdown session: \(describe(e))")
                        } else {
                            let v = plist_new_bool(1)
                            defer { plist_free(v) }
                            if let e = lockdownd_set_value(ld, "EnableWifiDebugging", v, "com.apple.mobile.wireless_lockdown") {
                                Log.write("Device: Wi-Fi debugging: \(describe(e))")
                            } else {
                                Log.write("Device: Wi-Fi debugging on.")
                            }
                        }
                    }
                }
            }
            // 2. RemotePairing record through com.apple.dt.remotepairingdeviced.lockdown
            let provider = try lockdownProvider()
            defer { idevice_provider_free(provider) }
            var handle: OpaquePointer?
            try check(remote_pairing_lockdown_connect(provider, "SideLoad", &handle), hint: "(remotepairing service)")
            defer { remote_pairing_lockdown_free(handle) }
            var rpf: OpaquePointer?
            try check(rp_pairing_file_generate("SideLoad-\(UUID().uuidString.prefix(6))", &rpf))
            defer { rp_pairing_file_free(rpf) }
            try check(remote_pairing_lockdown_pair(handle, rpf, nil), hint: "(remotepairing pair)")
            var out: UnsafeMutablePointer<UInt8>?
            var len: UInt = 0
            try check(rp_pairing_file_to_bytes(rpf, &out, &len))
            if let out { RPPairingStore.save(Data(bytes: out, count: Int(len))); idevice_data_free(out, len) }
            Log.write("Device: RemotePairing record saved.")
        } catch {
            Log.write("Device: RemotePairing setup failed (\(error.localizedDescription)).")
        }
    }

    /// Asks lockdown (through the tunnel) for this device's real UDID.
    private func readUDID(adapter: OpaquePointer?, handshake: OpaquePointer?) -> String? {
        var ld: OpaquePointer?
        if let e = lockdownd_connect_rsd(adapter, handshake, &ld) { Log.write("Device: can't read UDID: \(describe(e))"); return nil }
        defer { lockdownd_client_free(ld) }
        var node: plist_t?
        if let e = lockdownd_get_value(ld, "UniqueDeviceID", nil, &node) { Log.write("Device: can't read UDID: \(describe(e))"); return nil }
        defer { plist_free(node) }
        var s: UnsafeMutablePointer<CChar>?
        plist_get_string_val(node, &s)
        guard let s else { return nil }
        defer { plist_mem_free(s) }
        return String(cString: s)
    }

    private func loadPairRecord() -> OpaquePointer? {
        guard let data = try? Data(contentsOf: PairingStore.url) else { return nil }
        var pf: OpaquePointer?
        let e = data.withUnsafeBytes { idevice_pairing_file_from_bytes($0.bindMemory(to: UInt8.self).baseAddress, UInt(data.count), &pf) }
        if let e { idevice_error_free(e); return nil }
        return pf
    }

    /// TCP provider to this iPhone's lockdownd through LocalDevVPN (takes its own copy of the pair record).
    private func lockdownProvider() throws -> OpaquePointer {
        guard let pf = loadPairRecord() else {
            throw UserError("Pairing file missing. Connect this iPhone to SideLoad on your computer once (USB).")
        }
        var addr = Self.makeAddress(Self.tunnelIP, Self.lockdownPort)
        var provider: OpaquePointer?
        let err = withUnsafePointer(to: &addr) { p in
            p.withMemoryRebound(to: sockaddr.self, capacity: 1) { idevice_tcp_provider_new($0, pf, "SideLoad", &provider) }
        }
        try check(err, hint: "Turn on LocalDevVPN and try again.")
        return provider!
    }

    private func describe(_ e: UnsafeMutablePointer<IdeviceFfiError>) -> String {
        defer { idevice_error_free(e) }
        return e.pointee.message.map { String(cString: $0) } ?? "error \(e.pointee.code)"
    }

    private func withCoreDeviceProxy(_ body: Body) throws {
        guard let data = try? Data(contentsOf: PairingStore.url) else {
            throw UserError("Pairing file missing. Install SideLoad to this iPhone from a computer, which adds it.")
        }
        var pf: OpaquePointer?
        try data.withUnsafeBytes { try check(idevice_pairing_file_from_bytes($0.bindMemory(to: UInt8.self).baseAddress, UInt(data.count), &pf)) }
        var addr = Self.makeAddress(Self.tunnelIP, Self.lockdownPort)
        var provider: OpaquePointer?
        let err = withUnsafePointer(to: &addr) { p in
            p.withMemoryRebound(to: sockaddr.self, capacity: 1) { idevice_tcp_provider_new($0, pf, "SideLoad", &provider) }
        }
        try check(err, hint: "Turn on LocalDevVPN and try again.")
        defer { idevice_provider_free(provider) }

        Log.write("Device: starting CoreDeviceProxy via \(Self.tunnelIP)…")
        var proxy: OpaquePointer?
        try check(core_device_proxy_connect(provider, &proxy), hint: "(CoreDeviceProxy)")
        var rsdPort: UInt16 = 0
        try check(core_device_proxy_get_server_rsd_port(proxy, &rsdPort))
        var adapter: OpaquePointer?
        try check(core_device_proxy_create_tcp_adapter(proxy, &adapter))   // takes over the proxy
        defer { adapter_free(adapter) }

        Log.write("Device: tunnel up, RSD on port \(rsdPort).")
        var stream: OpaquePointer?
        try check(adapter_connect(adapter, rsdPort, &stream), hint: "(RSD)")
        var handshake: OpaquePointer?
        try check(rsd_handshake_new(stream, &handshake))                     // takes over the stream
        defer { rsd_handshake_free(handshake) }

        var afc: OpaquePointer?
        var ip: OpaquePointer?
        try check(afc_client_connect_rsd(adapter, handshake, &afc), hint: "(AFC)")
        defer { afc_client_free(afc) }
        try check(installation_proxy_connect_rsd(adapter, handshake, &ip), hint: "(installer)")
        defer { installation_proxy_client_free(ip) }
        Log.write("Device: connected to AFC and the installer.")
        try body(afc!, ip!, { var m: OpaquePointer?; try check(misagent_connect_rsd(adapter, handshake, &m)); return m! })
    }

    private func withRemotePairing(_ body: Body) throws {
        guard let data = RPPairingStore.load() else { throw UserError("No RemotePairing record.") }
        var pairing: OpaquePointer?
        try data.withUnsafeBytes { try check(rp_pairing_file_from_bytes($0.bindMemory(to: UInt8.self).baseAddress, UInt(data.count), &pairing)) }
        defer { rp_pairing_file_free(pairing) }

        let port = Self.rpFallbackPort          // remotepairingd listens on 49152 (Bonjour doesn't cross the tunnel)
        Log.write("Device: RemotePairing tunnel via \(Self.tunnelIP):\(port)…")
        var addr = Self.makeAddress(Self.tunnelIP, port)
        var adapter: OpaquePointer?
        var handshake: OpaquePointer?

        let pinBox = Unmanaged.passRetained(PinBox(ask: askForPIN))
        defer { pinBox.release() }
        let err = withUnsafePointer(to: &addr) { p in
            p.withMemoryRebound(to: sockaddr.self, capacity: 1) { sa in
                tunnel_create_rppairing(sa, socklen_t(MemoryLayout<sockaddr_in>.size), "SideLoad", pairing,
                                        { ctx in
                                            guard let ctx else { return nil }
                                            return Unmanaged<PinBox>.fromOpaque(ctx).takeUnretainedValue().pin()
                                        }, pinBox.toOpaque(), &adapter, &handshake)
            }
        }
        try check(err, hint: "Turn on LocalDevVPN and try again.")
        defer { rsd_handshake_free(handshake); adapter_free(adapter) }
        Log.write("Device: RemotePairing tunnel up.")
        Self.connectedUDID = readUDID(adapter: adapter, handshake: handshake) ?? Self.connectedUDID

        // the pairing file may have been created or updated by pair-setup: keep it
        var out: UnsafeMutablePointer<UInt8>?
        var len: UInt = 0
        if rp_pairing_file_to_bytes(pairing, &out, &len) == nil, let out {
            RPPairingStore.save(Data(bytes: out, count: Int(len)))
            idevice_data_free(out, len)
        }

        var afc: OpaquePointer?
        var ip: OpaquePointer?
        try check(afc_client_connect_rsd(adapter, handshake, &afc))
        defer { afc_client_free(afc) }
        try check(installation_proxy_connect_rsd(adapter, handshake, &ip))
        defer { installation_proxy_client_free(ip) }
        try body(afc!, ip!, { var m: OpaquePointer?; try check(misagent_connect_rsd(adapter, handshake, &m)); return m! })
    }

    private func withLockdown(_ body: Body) throws {
        guard let data = try? Data(contentsOf: PairingStore.url) else {
            throw UserError("Pairing file missing. Install SideLoad to this iPhone from a computer, which adds it.")
        }
        var pf: OpaquePointer?
        try data.withUnsafeBytes { try check(idevice_pairing_file_from_bytes($0.bindMemory(to: UInt8.self).baseAddress, UInt(data.count), &pf)) }
        var addr = Self.makeAddress(Self.tunnelIP, Self.lockdownPort)
        var provider: OpaquePointer?
        let err = withUnsafePointer(to: &addr) { p in
            p.withMemoryRebound(to: sockaddr.self, capacity: 1) { idevice_tcp_provider_new($0, pf, "SideLoad", &provider) }
        }
        try check(err, hint: "Turn on LocalDevVPN and try again.")
        defer { idevice_provider_free(provider) }

        // keep the lockdown session alive while we work
        var hb: OpaquePointer?
        try check(heartbeat_connect(provider, &hb))
        Log.write("Connected to this iPhone (lockdown via \(Self.tunnelIP)).")
        let alive = HeartbeatKeeper(hb)
        alive.start()
        defer { alive.stop() }

        var afc: OpaquePointer?
        var ip: OpaquePointer?
        try check(afc_client_connect(provider, &afc))
        defer { afc_client_free(afc) }
        try check(installation_proxy_connect(provider, &ip))
        defer { installation_proxy_client_free(ip) }
        try body(afc!, ip!, { var m: OpaquePointer?; try check(misagent_connect(provider, &m)); return m! })
    }

    private func upload(afc: OpaquePointer, local: URL, remote: String, progress: (Double) -> Void) throws {
        let fh = try FileHandle(forReadingFrom: local)
        defer { try? fh.close() }
        let total = (try? FileManager.default.attributesOfItem(atPath: local.path)[.size] as? Int) ?? 1
        var file: OpaquePointer?
        try check(afc_file_open(afc, remote, AfcWrOnly, &file))
        var sent = 0
        do {
            while true {
                let chunk = fh.readData(ofLength: 4 * 1024 * 1024)
                if chunk.isEmpty { break }
                try chunk.withUnsafeBytes { try check(afc_file_write(file, $0.bindMemory(to: UInt8.self).baseAddress, chunk.count)) }
                sent += chunk.count
                progress(Double(sent) / Double(max(total, 1)))
            }
        } catch {
            _ = afc_file_close(file)
            throw error
        }
        try check(afc_file_close(file))
    }

    // MARK: helpers

    private static func makeAddress(_ ip: String, _ port: UInt16) -> sockaddr_in {
        var a = sockaddr_in()
        a.sin_len = UInt8(MemoryLayout<sockaddr_in>.size)
        a.sin_family = sa_family_t(AF_INET)
        a.sin_port = port.bigEndian
        inet_pton(AF_INET, ip, &a.sin_addr)
        return a
    }
}

/// Throws the library's error as a readable message (and frees it).
func check(_ err: UnsafeMutablePointer<IdeviceFfiError>?, hint: String? = nil) throws {
    guard let err else { return }
    let message = err.pointee.message.map { String(cString: $0) } ?? "error \(err.pointee.code)"
    let code = err.pointee.code
    idevice_error_free(err)
    throw UserError("iPhone connection: \(message) (\(code))" + (hint.map { " \($0)" } ?? ""))
}

private final class ProgressBox {
    let report: (UInt64) -> Void
    init(_ report: @escaping (UInt64) -> Void) { self.report = report }
}

private final class PinBox {
    let ask: (() -> String?)?
    private var keep: UnsafeMutablePointer<CChar>?
    init(ask: (() -> String?)?) { self.ask = ask }
    func pin() -> UnsafePointer<CChar>? {
        guard let p = ask?() else { return nil }
        keep.map { free($0) }
        keep = strdup(p)
        return UnsafePointer(keep)
    }
    deinit { keep.map { free($0) } }
}

/// Answers lockdown's heartbeat ("marco"/"polo") on a background thread.
private final class HeartbeatKeeper {
    private let client: OpaquePointer?
    private var running = true
    private let lock = NSLock()
    init(_ client: OpaquePointer?) { self.client = client }

    func start() {
        Thread.detachNewThread { [self] in
            var interval: UInt64 = 15
            while isRunning {
                var next: UInt64 = 0
                if heartbeat_get_marco(client, interval, &next) != nil { break }
                if heartbeat_send_polo(client) != nil { break }
                interval = next > 0 ? next : 15
            }
        }
    }

    private var isRunning: Bool { lock.lock(); defer { lock.unlock() }; return running }

    func stop() {
        lock.lock(); running = false; lock.unlock()
        // the client is freed after the worker notices; leaking it is safer than freeing under it
    }
}

enum RPPairingStore {
    static let url = Paths.support.appendingPathComponent("rppairing.plist")
    static func load() -> Data? { try? Data(contentsOf: url) }
    static func save(_ d: Data) { try? d.write(to: url, options: [.atomic, .completeFileProtectionUntilFirstUserAuthentication]) }
    static func reset() { try? FileManager.default.removeItem(at: url) }

    /// Takes a RemotePairing file the user dropped in (iloader / SideStore make `*_rp.plist`).
    static func importFile(_ u: URL) -> Bool {
        guard let d = try? Data(contentsOf: u), !d.isEmpty else { return false }
        var pf: OpaquePointer?
        let err = d.withUnsafeBytes { rp_pairing_file_from_bytes($0.bindMemory(to: UInt8.self).baseAddress, UInt(d.count), &pf) }
        if let err { idevice_error_free(err); return false }
        rp_pairing_file_free(pf)
        save(d)
        try? FileManager.default.removeItem(at: u)
        return true
    }
}

/// The RemotePairing service advertises its port over Bonjour (_remotepairing._tcp) on the tunnel.
enum RemotePairingPort {
    static func discover(timeout: TimeInterval = 2.5) -> UInt16? {
        let done = DispatchSemaphore(value: 0)
        var port: UInt16?
        let queue = DispatchQueue(label: "rp-browse")
        let browser = NWBrowser(for: .bonjour(type: "_remotepairing._tcp", domain: "local."), using: .tcp)
        var connection: NWConnection?
        browser.browseResultsChangedHandler = { results, _ in
            guard connection == nil, let result = results.first else { return }
            let c = NWConnection(to: result.endpoint, using: .tcp)
            connection = c
            c.stateUpdateHandler = { state in
                if case .ready = state, case .hostPort(_, let p)? = c.currentPath?.remoteEndpoint {
                    port = p.rawValue
                    done.signal()
                }
            }
            c.start(queue: queue)
        }
        browser.start(queue: queue)
        _ = done.wait(timeout: .now() + timeout)
        browser.cancel()
        connection?.cancel()
        return port
    }
}
