import Foundation
import UIKit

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

    /// A VPN tunnel is active (LocalDevVPN shows up as a utun interface with scoped proxy settings).
    static var isOn: Bool {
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
