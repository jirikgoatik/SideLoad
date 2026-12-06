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
