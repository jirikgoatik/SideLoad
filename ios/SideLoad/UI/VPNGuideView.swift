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
