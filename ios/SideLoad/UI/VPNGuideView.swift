import SwiftUI

/// Shown when installing or refreshing needs LocalDevVPN and it's off. Closes by itself and
/// continues the waiting work as soon as the tunnel comes up.
struct VPNGuideView: View {
    @EnvironmentObject var model: AppModel
    @State private var hasShortcut = VPN.hasShortcut

    var body: some View {
        NavigationStack {
            ScrollView {
                VStack(alignment: .leading, spacing: 22) {
                    VStack(spacing: 12) {
                        Image(systemName: "lock.shield.fill")
                            .font(.system(size: 44)).foregroundStyle(Palette.logo)
                        Text("Turn On LocalDevVPN").font(.title2.bold())
                        Text("SideLoad installs apps through LocalDevVPN. iOS doesn't let one app switch on another app's VPN, so turn it on there.")
                            .font(.subheadline).foregroundStyle(Palette.muted).multilineTextAlignment(.center)
                    }
                    .frame(maxWidth: .infinity)

                    Card {
                        VStack(alignment: .leading, spacing: 14) {
                            step(1, "Open **LocalDevVPN**.")
                            step(2, "Tap **Connect**. The first time, allow adding the VPN configuration.")
                            step(3, "Come back to SideLoad. It continues by itself.")
                        }
                    }

                    HStack(spacing: 10) {
                        ProgressView()
                        Text("Waiting for the VPN…").font(.subheadline).foregroundStyle(Palette.muted)
                    }
                    .frame(maxWidth: .infinity)

                    Button { UIApplication.shared.open(VPN.appStoreURL) } label: {
                        Label("Get LocalDevVPN", systemImage: "arrow.down.app").frame(maxWidth: .infinity)
                    }
                    .systemButton()

                    VStack(alignment: .leading, spacing: 10) {
                        Text("TURN IT ON WITH ONE TAP").font(.footnote).foregroundStyle(Palette.muted)
                        Card {
                            VStack(alignment: .leading, spacing: 12) {
                                Text("In the Shortcuts app, make a shortcut named “\(VPN.shortcutName)” with LocalDevVPN’s “Start LocalDevVPN” action. SideLoad then runs it whenever the VPN is needed.")
                                    .font(.subheadline).foregroundStyle(Palette.muted)
                                Button("Open Shortcuts") { VPN.openShortcutsApp() }
                                Toggle("I made the shortcut", isOn: $hasShortcut)
                                    .onChange(of: hasShortcut) { VPN.hasShortcut = $0 }
                                if hasShortcut {
                                    Button { VPN.runShortcut() } label: {
                                        Text("Turn On Now").frame(maxWidth: .infinity)
                                    }
                                    .systemProminentButton()
                                }
                            }
                        }
                    }

                    Button("Continue Without VPN") { model.guideClosed(continueAnyway: true) }
                        .font(.subheadline).frame(maxWidth: .infinity)
                }
                .padding(20)
            }
            .background(Palette.background.ignoresSafeArea())
            .toolbar {
                ToolbarItem(placement: .cancellationAction) {
                    Button("Cancel") { model.guideClosed(continueAnyway: false) }
                }
            }
        }
        .onAppear { model.guideAppeared() }
        .interactiveDismissDisabled()
    }

    private func step(_ n: Int, _ text: LocalizedStringKey) -> some View {
        HStack(alignment: .firstTextBaseline, spacing: 12) {
            Text("\(n)").font(.subheadline.bold()).foregroundStyle(.white)
                .frame(width: 24, height: 24).background(Palette.accent, in: Circle())
            Text(text).font(.body)
        }
    }
}

/// iOS 26.4+ only accepts LocalDevVPN when its two addresses are inside the Wi-Fi subnet.
/// Shows ready-to-type addresses for this network; closes and continues once the tunnel uses them.
struct VPNAddressGuideView: View {
    @EnvironmentObject var model: AppModel
    private let s = VPN.suggestion

    var body: some View {
        NavigationStack {
            ScrollView {
                VStack(alignment: .leading, spacing: 22) {
                    VStack(spacing: 12) {
                        Image(systemName: "network.badge.shield.half.filled")
                            .font(.system(size: 44)).foregroundStyle(Palette.logo)
                        Text("Set LocalDevVPN’s Addresses").font(.title2.bold()).multilineTextAlignment(.center)
                        Text("Since iOS 26.4 the iPhone only accepts LocalDevVPN when its addresses are in your Wi-Fi network. Set this once per Wi-Fi network.")
                            .font(.subheadline).foregroundStyle(Palette.muted).multilineTextAlignment(.center)
                    }
                    .frame(maxWidth: .infinity)

                    if let s {
                        Card {
                            VStack(alignment: .leading, spacing: 14) {
                                step(1, "In **LocalDevVPN**, open **Settings**, section **Network Configuration**.")
                                step(2, "Enter these addresses:")
                                VStack(spacing: 8) {
                                    field("Tunnel IP", s.tunnel + "/32")
                                    field("Device IP", s.device + "/32")
                                }
                                .padding(.leading, 36)
                                step(3, "Turn on **Allow Intermediate Addresses**, tap **Done**, then disconnect and **Connect** again.")
                                step(4, "Come back to SideLoad. It continues by itself.")
                            }
                        }
                        Text("Your Wi-Fi: \(s.wifi), mask \(s.mask). These two addresses sit at the top of the network, where routers rarely hand out addresses. If another device already uses one, pick two other free addresses and type the Device IP in Settings → LocalDevVPN address.")
                            .font(.footnote).foregroundStyle(Palette.muted)
                    } else {
                        Card {
                            Text("Connect to Wi-Fi first. SideLoad then shows the two addresses to use for this network.")
                                .font(.subheadline)
                        }
                    }

                    HStack(spacing: 10) {
                        ProgressView()
                        Text("Waiting for LocalDevVPN…").font(.subheadline).foregroundStyle(Palette.muted)
                    }
                    .frame(maxWidth: .infinity)

                    Button("Continue Anyway") { model.guideClosed(continueAnyway: true) }
                        .font(.subheadline).frame(maxWidth: .infinity)
                }
                .padding(20)
            }
            .background(Palette.background.ignoresSafeArea())
            .toolbar {
                ToolbarItem(placement: .cancellationAction) {
                    Button("Cancel") { model.guideClosed(continueAnyway: false) }
                }
            }
        }
        .onAppear { model.guideAppeared() }
        .interactiveDismissDisabled()
    }

    private func step(_ n: Int, _ text: LocalizedStringKey) -> some View {
        HStack(alignment: .firstTextBaseline, spacing: 12) {
            Text("\(n)").font(.subheadline.bold()).foregroundStyle(.white)
                .frame(width: 24, height: 24).background(Palette.accent, in: Circle())
            Text(text).font(.body)
        }
    }

    private func field(_ label: String, _ value: String) -> some View {
        HStack {
            Text(label).font(.subheadline).foregroundStyle(Palette.muted)
            Spacer()
            Text(value).font(.system(.body, design: .monospaced)).textSelection(.enabled)
            Button { UIPasteboard.general.string = value.replacingOccurrences(of: "/32", with: "") } label: {
                Image(systemName: "doc.on.doc")
            }
            .accessibilityLabel("Copy \(label)")
        }
        .padding(10)
        .background(Palette.field, in: RoundedRectangle(cornerRadius: 10, style: .continuous))
    }
}
