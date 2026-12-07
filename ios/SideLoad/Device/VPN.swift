import Foundation
import UIKit
import Darwin

/// LocalDevVPN has no URL scheme, so another app can't switch it on directly. SideLoad
/// detects whether a VPN tunnel is up, and either runs the user's "Start LocalDevVPN"
/// shortcut (LocalDevVPN ships that action for the Shortcuts app) or shows how to turn it on.
enum VPN {
    static let appStoreURL = URL(string: "itms-apps://apps.apple.com/app/id6755608044")!
    static let shortcutName = "Start LocalDevVPN"

    /// Whether the user said they made the shortcut, so the Turn On button can run it.
    static var hasShortcut: Bool {
        get { UserDefaults.standard.bool(forKey: "vpn.shortcut") }
        set { UserDefaults.standard.set(newValue, forKey: "vpn.shortcut") }
    }

    /// A VPN tunnel is active. LocalDevVPN brings up a utun interface with an IPv4 address
    /// (10.7.0.0, or one next to the Wi-Fi address); the system's own utun interfaces only carry IPv6.
    /// Scoped proxy settings are checked too, for VPNs that show up only there.
    static var isOn: Bool { tunnelAddress != nil || scopedVPN }

    /// The IPv4 address of the first running tunnel interface, for the log.
    static var tunnelAddress: String? {
        var list: UnsafeMutablePointer<ifaddrs>?
        guard getifaddrs(&list) == 0, let first = list else { return nil }
        defer { freeifaddrs(list) }
        for p in sequence(first: first, next: { $0.pointee.ifa_next }) {
            let ifa = p.pointee
            let name = String(cString: ifa.ifa_name)
            guard ["utun", "ipsec", "ppp", "tun"].contains(where: { name.hasPrefix($0) }),
                  let addr = ifa.ifa_addr, addr.pointee.sa_family == UInt8(AF_INET),
                  ifa.ifa_flags & UInt32(IFF_UP) != 0 else { continue }
            var host = [CChar](repeating: 0, count: Int(NI_MAXHOST))
            guard getnameinfo(addr, socklen_t(addr.pointee.sa_len), &host, socklen_t(host.count), nil, 0, NI_NUMERICHOST) == 0 else { continue }
            return "\(name) \(String(cString: host))"
        }
        return nil
    }

    // MARK: iOS 26.4+: the tunnel must sit inside the Wi-Fi subnet

    struct IPv4 { let name: String; let addr: UInt32; let mask: UInt32 }

    /// IPv4 addresses of the running interfaces (host byte order).
    static func ipv4Interfaces() -> [IPv4] {
        var list: UnsafeMutablePointer<ifaddrs>?
        guard getifaddrs(&list) == 0, let first = list else { return [] }
        defer { freeifaddrs(list) }
        var out: [IPv4] = []
        for p in sequence(first: first, next: { $0.pointee.ifa_next }) {
            let ifa = p.pointee
            guard let a = ifa.ifa_addr, a.pointee.sa_family == UInt8(AF_INET), ifa.ifa_flags & UInt32(IFF_UP) != 0 else { continue }
            let addr = a.withMemoryRebound(to: sockaddr_in.self, capacity: 1) { UInt32(bigEndian: $0.pointee.sin_addr.s_addr) }
            let mask = ifa.ifa_netmask.map { m in m.withMemoryRebound(to: sockaddr_in.self, capacity: 1) { UInt32(bigEndian: $0.pointee.sin_addr.s_addr) } } ?? 0
            out.append(IPv4(name: String(cString: ifa.ifa_name), addr: addr, mask: mask))
        }
        return out
    }

    static var wifi: IPv4? { ipv4Interfaces().first { $0.name == "en0" } }
    static var tunnel: IPv4? { ipv4Interfaces().first { n in ["utun", "ipsec", "ppp", "tun"].contains { n.name.hasPrefix($0) } } }

    /// iOS 26.4 and later only let lockdown in from an address in the Wi-Fi subnet.
    static var subnetRuleApplies: Bool {
        ProcessInfo.processInfo.isOperatingSystemAtLeast(OperatingSystemVersion(majorVersion: 26, minorVersion: 4, patchVersion: 0))
    }

    /// The tunnel is up but its addresses are outside the Wi-Fi subnet, so installing will be refused.
    static var needsSubnetSetup: Bool {
        guard subnetRuleApplies, let w = wifi, w.mask != 0, let t = tunnel else { return false }
        return t.addr & w.mask != w.addr & w.mask
    }

    /// Two addresses near the top of the Wi-Fi subnet for LocalDevVPN (Tunnel IP, Device IP),
    /// away from the phone's own address. Routers hand out addresses from the bottom, so these are usually free.
    static var suggestion: (tunnel: String, device: String, wifi: String, mask: String)? {
        guard let w = wifi, w.mask != 0 else { return nil }
        let net = w.addr & w.mask, broadcast = net | ~w.mask
        guard broadcast - net > 32 else { return nil }
        var t = broadcast - 15, d = broadcast - 14
        if t == w.addr || d == w.addr { t -= 4; d -= 4 }
        return (text(t), text(d), text(w.addr), text(w.mask))
    }

    static func text(_ a: UInt32) -> String { "\(a >> 24 & 255).\(a >> 16 & 255).\(a >> 8 & 255).\(a & 255)" }

    /// The address SideLoad connects to: LocalDevVPN's Device IP. Typed in Settings, or taken over from the
    /// suggestion once the tunnel runs on the suggested Tunnel IP, otherwise LocalDevVPN's default 10.7.0.1.
    static var peerIP: String {
        let typed = UserDefaults.standard.string(forKey: "vpn.peerIP")?.trimmingCharacters(in: .whitespaces) ?? ""
        if !typed.isEmpty { return typed }
        if let s = suggestion, let t = tunnel, text(t.addr) == s.tunnel { return s.device }
        return "10.7.0.1"
    }

    private static var scopedVPN: Bool {
        guard let settings = CFNetworkCopySystemProxySettings()?.takeRetainedValue() as? [String: Any],
              let scoped = settings["__SCOPED__"] as? [String: Any] else { return false }
        return scoped.keys.contains { key in
            ["utun", "tun", "tap", "ipsec", "ppp"].contains { key.hasPrefix($0) }
        }
    }

    /// Runs the shortcut; Shortcuts then returns to sideload://vpn (or sideload://vpn-failed).
    static func runShortcut() {
        var c = URLComponents(string: "shortcuts://x-callback-url/run-shortcut")!
        c.queryItems = [
            URLQueryItem(name: "name", value: shortcutName),
            URLQueryItem(name: "x-success", value: "sideload://vpn"),
            URLQueryItem(name: "x-error", value: "sideload://vpn-failed"),
            URLQueryItem(name: "x-cancel", value: "sideload://vpn-failed"),
        ]
        UIApplication.shared.open(c.url!)
    }

    static func openShortcutsApp() { UIApplication.shared.open(URL(string: "shortcuts://")!) }
}
