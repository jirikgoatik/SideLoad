import SwiftUI
import UniformTypeIdentifiers

struct InstallView: View {
    @EnvironmentObject var model: AppModel
    @State private var picking = false
    @State private var viaPC = false
    @State private var pulse = false

    private static let ipaType = UTType(filenameExtension: "ipa") ?? .data

    var body: some View {
        ScrollView {
            VStack(alignment: .leading, spacing: 18) {
                Text("SideLoad podepíše aplikaci tvým Apple ID a nainstaluje ji přímo do tohoto iPhonu.")
                    .font(.system(size: 15)).foregroundStyle(Palette.muted)

                // the "drop zone": tap to choose an .ipa
                Button { viaPC = false; picking = true } label: {
                    VStack(spacing: 14) {
                        ZStack {
                            Circle().fill(Palette.accent.opacity(0.12)).frame(width: 84, height: 84)
                            Image(systemName: "arrow.down")
                                .font(.system(size: 30, weight: .semibold))
                                .foregroundStyle(Palette.accent)
                                .offset(y: pulse ? 3 : -3)
                        }
                        Text("Vyber soubor .ipa").font(.system(size: 19, weight: .semibold)).foregroundStyle(.primary)
                        Text("ze Souborů, iCloudu nebo staženou ze Safari").font(.system(size: 14)).foregroundStyle(Palette.muted)
                    }
                    .frame(maxWidth: .infinity)
                    .padding(.vertical, 40)
                    .background(Palette.card, in: RoundedRectangle(cornerRadius: 20, style: .continuous))
                    .overlay(RoundedRectangle(cornerRadius: 20, style: .continuous)
                        .strokeBorder(Palette.faint.opacity(0.6), style: StrokeStyle(lineWidth: 1.5, dash: [7, 6])))
                }
                .buttonStyle(PressableStyle())
                .disabled(model.isBusy)

                if model.isLinkedToPC {
                    Button { viaPC = true; picking = true } label: {
                        Label("Nainstalovat přes počítač", systemImage: "desktopcomputer")
                    }
                    .buttonStyle(SecondaryButtonStyle())
                    .disabled(model.isBusy || model.pcName == nil)
                }

                StatusCard()

                VStack(alignment: .leading, spacing: 10) {
                    Fact(icon: "clock", text: "Bezplatné Apple ID: platnost 7 dní")
                    Fact(icon: "iphone", text: "Až 3 aplikace najednou (včetně SideLoadu)")
                    Fact(icon: "arrow.clockwise", text: "Obnova jde v iPhonu i přes počítač")
                }
                .padding(.top, 4)
            }
            .padding(20)
            .padding(.bottom, 80)
        }
        .background(Palette.background.ignoresSafeArea())
        .navigationTitle("Instalovat")
        .fileImporter(isPresented: $picking, allowedContentTypes: [Self.ipaType, .zip]) { result in
            guard case .success(let url) = result else { return }
            let access = url.startAccessingSecurityScopedResource()
            defer { if access { url.stopAccessingSecurityScopedResource() } }
            let local = Paths.temp.appendingPathComponent(url.lastPathComponent)
            try? FileManager.default.removeItem(at: local)
            guard (try? FileManager.default.copyItem(at: url, to: local)) != nil else { return }
            viaPC ? model.installViaPC(ipa: local) : model.install(ipa: local)
        }
        .onAppear {
            withAnimation(.easeInOut(duration: 1.6).repeatForever(autoreverses: true)) { pulse = true }
        }
    }
}

/// Whether the on-device install path is ready: Apple ID, pairing, VPN hint, PC link.
struct StatusCard: View {
    @EnvironmentObject var model: AppModel

    var body: some View {
        Card(padding: 0) {
            VStack(spacing: 0) {
                row(icon: "person.crop.circle", title: "Apple ID",
                    detail: model.settings.appleId.isEmpty ? "Nepřihlášeno" : model.settings.appleId,
                    color: model.hasPassword || model.session != nil ? Palette.good : Palette.warn)
                Divider().padding(.leading, 52)
                row(icon: "lock.shield", title: "LocalDevVPN",
                    detail: "Musí být zapnutá při instalaci a obnově", color: Palette.accent,
                    action: ("Zapnout", { UIApplication.shared.open(URL(string: "localdevvpn://enable?scheme=sideload")!) }))
                Divider().padding(.leading, 52)
                row(icon: "desktopcomputer", title: "Počítač",
                    detail: model.pcName.map { "\($0) · online" } ?? (model.isLinkedToPC ? "Offline – obnova jen v iPhonu" : "Nepropojeno"),
                    color: model.pcName != nil ? Palette.good : Palette.faint)
            }
        }
    }

    private func row(icon: String, title: String, detail: String, color: Color, action: (String, () -> Void)? = nil) -> some View {
        HStack(spacing: 14) {
            Image(systemName: icon).font(.system(size: 18)).foregroundStyle(Palette.muted).frame(width: 24)
            VStack(alignment: .leading, spacing: 2) {
                Text(title).font(.system(size: 15, weight: .medium))
                Text(detail).font(.system(size: 13)).foregroundStyle(Palette.muted).lineLimit(1)
            }
            Spacer()
            if let action { Button(action.0, action: action.1).buttonStyle(PillButtonStyle()) }
            else { StatusDot(color: color) }
        }
        .padding(.horizontal, 16).padding(.vertical, 12)
    }
}

struct Fact: View {
    let icon: String
    let text: String
    var body: some View {
        HStack(spacing: 10) {
            Image(systemName: icon).font(.system(size: 13)).foregroundStyle(Palette.muted).frame(width: 18)
            Text(text).font(.system(size: 13)).foregroundStyle(Palette.muted)
        }
    }
}

struct PressableStyle: ButtonStyle {
    func makeBody(configuration: Configuration) -> some View {
        configuration.label
            .scaleEffect(configuration.isPressed ? 0.98 : 1)
            .animation(.spring(response: 0.25, dampingFraction: 1), value: configuration.isPressed)
    }
}
