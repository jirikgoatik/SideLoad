import SwiftUI

struct AppsView: View {
    @EnvironmentObject var model: AppModel

    var body: some View {
        ScrollView {
            VStack(alignment: .leading, spacing: 12) {
                Text("Apps signed with a free Apple ID last 7 days. Refresh them here on the iPhone, or let your computer do it.")
                    .font(.system(size: 15)).foregroundStyle(Palette.muted)

                SelfRow()

                ForEach(model.apps.sorted { $0.expires < $1.expires }) { app in AppRow(app: app) }

                if model.isSyncing {
                    HStack(spacing: 8) {
                        ProgressView().controlSize(.small)
                        Text("Syncing with \(model.pcName ?? "computer")…").font(.system(size: 13)).foregroundStyle(Palette.muted)
                    }
                    .frame(maxWidth: .infinity)
                }

                if model.apps.isEmpty {
                    VStack(spacing: 8) {
                        Image(systemName: "square.stack").font(.system(size: 34)).foregroundStyle(Palette.faint)
                        Text("No apps yet").font(.system(size: 17, weight: .semibold))
                        Text("Installed apps show up here.").font(.system(size: 14)).foregroundStyle(Palette.muted)
                    }
                    .frame(maxWidth: .infinity).padding(.vertical, 40)
                }
            }
            .padding(20)
            .padding(.bottom, 80)
        }
        .background(Palette.background.ignoresSafeArea())
        .navigationTitle("My apps")
        .toolbar {
            ToolbarItem(placement: .navigationBarLeading) {
                Button { model.refreshAll() } label: { Image(systemName: "arrow.clockwise") }.disabled(model.isBusy)
            }
        }
        .refreshable { await model.refreshPCState() }
    }
}

/// Days/hours left plus a thin bar draining over the 7 days.
struct ExpiryView: View {
    let expires: Date
    var body: some View {
        let left = expires.timeIntervalSinceNow
        let fraction = max(0, min(1, left / (7 * 86400)))
        let color = left < 86400 ? Palette.bad : left < 2 * 86400 ? Palette.warn : Palette.good
        VStack(alignment: .leading, spacing: 5) {
            Text(Self.text(left)).font(.system(size: 12, weight: .semibold)).foregroundStyle(color)
            GeometryReader { g in
                ZStack(alignment: .leading) {
                    Capsule().fill(Palette.faint.opacity(0.25))
                    Capsule().fill(color).frame(width: g.size.width * fraction)
                }
            }
            .frame(height: 4)
        }
    }

    static func text(_ left: TimeInterval) -> String {
        if left <= 0 { return "Expired" }
        let d = Int(left / 86400), h = Int(left.truncatingRemainder(dividingBy: 86400) / 3600)
        return d > 0 ? "\(d) d \(h) h" : "\(h) h \(Int(left.truncatingRemainder(dividingBy: 3600) / 60)) min"
    }
}

struct AppRow: View {
    @EnvironmentObject var model: AppModel
    let app: InstalledApp

    var body: some View {
        Card {
            HStack(spacing: 14) {
                AppIconView(image: app.iconURL.flatMap { UIImage(contentsOfFile: $0.path) }, name: app.name)
                VStack(alignment: .leading, spacing: 4) {
                    Text(app.name).font(.system(size: 16, weight: .semibold)).lineLimit(1)
                    HStack(spacing: 5) {
                        if app.viaPC { Image(systemName: "desktopcomputer").font(.system(size: 10)) }
                        Text("\(app.version)  ·  \(app.bundleId)").lineLimit(1)
                    }
                    .font(.system(size: 12)).foregroundStyle(Palette.muted)
                    ExpiryView(expires: app.expires).padding(.top, 2)
                }
                Button("REFRESH") { model.refresh(app) }
                    .buttonStyle(PillButtonStyle())
                    .disabled(model.isBusy)
                Menu {
                    Button { model.refresh(app) } label: { Label("Refresh on iPhone", systemImage: "iphone") }
                    if model.isLinkedToPC {
                        Button { model.refreshViaPC(bundleId: app.bundleId, name: app.name) } label: {
                            Label("Refresh via computer", systemImage: "desktopcomputer")
                        }.disabled(model.pcName == nil)
                    }
                    Button(role: .destructive) { model.remove(app) } label: { Label("Uninstall", systemImage: "trash") }
                } label: {
                    MoreButtonLabel()
                }
                .disabled(model.isBusy)
            }
        }
    }
}

/// SideLoad itself also expires after 7 days on a free account.
struct SelfRow: View {
    @EnvironmentObject var model: AppModel
    var body: some View {
        Card {
            HStack(spacing: 14) {
                LogoMark(size: 56)
                VStack(alignment: .leading, spacing: 4) {
                    Text("SideLoad").font(.system(size: 16, weight: .semibold))
                    if let exp = selfExpiry { ExpiryView(expires: exp).padding(.top, 2) }
                    else { Text("This app").font(.system(size: 12)).foregroundStyle(Palette.muted) }
                }
                Button("REFRESH") { model.refreshSelf() }
                    .buttonStyle(PillButtonStyle())
                    .disabled(model.isBusy)
                if model.isLinkedToPC, let id = Bundle.main.bundleIdentifier {
                    Menu {
                        Button { model.refreshSelf() } label: { Label("Refresh on iPhone", systemImage: "iphone") }
                        Button { model.refreshViaPC(bundleId: id, name: "SideLoad") } label: {
                            Label("Refresh via computer", systemImage: "desktopcomputer")
                        }.disabled(model.pcName == nil)
                    } label: {
                        MoreButtonLabel()
                    }
                    .disabled(model.isBusy)
                }
            }
        }
    }

    /// Our own expiry = the embedded provisioning profile's.
    private var selfExpiry: Date? {
        guard let url = Bundle.main.url(forResource: "embedded", withExtension: "mobileprovision"),
              let d = try? Data(contentsOf: url), let p = try? ProvisioningProfile(d) else { return nil }
        return p.expires
    }
}
import SwiftUI

/// The round "…" next to REFRESH.
struct MoreButtonLabel: View {
    var body: some View {
        Image(systemName: "ellipsis")
            .font(.system(size: 14, weight: .bold))
            .foregroundStyle(Palette.accent)
            .frame(width: 30, height: 30)
            .liquidGlass(in: Circle(), tint: Palette.accent.opacity(0.14), interactive: true, fallback: Palette.accent.opacity(0.12))
            .contentShape(Circle())
    }
}
