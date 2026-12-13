import SwiftUI
import UniformTypeIdentifiers

@main
struct SideLoadApp: App {
    @StateObject private var model = AppModel()
    @Environment(\.scenePhase) private var phase
    @State private var splash = true

    var body: some Scene {
        WindowGroup {
            ZStack {
                RootView()
                if splash { SplashView { splash = false }.zIndex(1) }
            }
                .environmentObject(model)
                .environmentObject(Log.shared)
                .tint(Palette.accent)
                .onOpenURL { url in
                    // callbacks from the "Start LocalDevVPN" shortcut
                    if url.scheme == "sideload" {
                        model.handleVPNCallback(success: url.host == "vpn")
                        return
                    }
                    // .ipa shared from Files/Safari ("Open in SideLoad")
                    guard url.pathExtension.lowercased() == "ipa" else { return }
                    let local = Paths.temp.appendingPathComponent(url.lastPathComponent)
                    let access = url.startAccessingSecurityScopedResource()
                    defer { if access { url.stopAccessingSecurityScopedResource() } }
                    try? FileManager.default.removeItem(at: local)
                    if (try? FileManager.default.copyItem(at: url, to: local)) != nil { model.choose(ipa: local) }
                }
                .confirmationDialog("Where should this app go?",
                                    isPresented: Binding(get: { model.pendingIPA != nil }, set: { if !$0 { model.pendingIPA = nil } }),
                                    titleVisibility: .visible) {
                    Button("Add to LiveContainer (no app limit)") {
                        if let u = model.pendingIPA { model.pendingIPA = nil; model.addToLiveContainer(ipa: u) }
                    }
                    Button("Install as its own app (uses 1 of 3)") {
                        if let u = model.pendingIPA { model.pendingIPA = nil; model.install(ipa: u) }
                    }
                    Button("Cancel", role: .cancel) { model.pendingIPA = nil }
                }
        }
        .onChange(of: phase) { p in
            if p == .active { model.checkVPN(); model.resumeLiveContainer(); Task { await model.refreshPCState(); await model.checkForUpdate() } }
        }
    }
}

struct RootView: View {
    @EnvironmentObject var model: AppModel
    @State private var tab = 0
    @State private var showAccount = false

    var body: some View {
        TabView(selection: $tab) {
            NavigationStack { InstallView().toolbar { accountButton } }
                .tabItem { Label("Install", systemImage: "arrow.down.circle") }.tag(0)
            NavigationStack { AppsView().toolbar { accountButton } }
                .tabItem { Label("My apps", systemImage: "square.stack") }.tag(1)
                .badge(model.apps.count)
            NavigationStack { SettingsView().toolbar { accountButton } }
                .tabItem { Label("Settings", systemImage: "gearshape") }.tag(2)
        }
        .minimizingTabBar()
        .overlay(alignment: .bottom) { ToastView().padding(.bottom, 64) }
        .sheet(isPresented: $showAccount) { AccountView() }
        .sheet(isPresented: Binding(get: { model.showVPNGuide && !showAccount }, set: { if !$0 { model.guideClosed(continueAnyway: false) } })) {
            VPNGuideView()
        }
        .sheet(isPresented: Binding(get: { model.showAddressGuide && !showAccount }, set: { if !$0 { model.guideClosed(continueAnyway: false) } })) {
            VPNAddressGuideView()
        }
        // a sheet can't open over another one from here: while Account is open, it shows the code sheets itself
        .codeSheets(model, enabled: !showAccount)
        .alert("SideLoad", isPresented: Binding(get: { model.alert != nil }, set: { if !$0 { model.alert = nil } })) {
            Button("OK", role: .cancel) {}
        } message: { Text(model.alert ?? "") }
    }

    private var accountButton: some ToolbarContent {
        ToolbarItem(placement: .navigationBarTrailing) {
            Button { showAccount = true } label: { AvatarView(text: model.settings.appleId, size: 32) }
                .accessibilityLabel("Account")
        }
    }
}

extension View {
    /// The 2FA code and pairing PIN sheets, attached to whichever screen is frontmost.
    func codeSheets(_ model: AppModel, enabled: Bool = true) -> some View {
        self
            .sheet(isPresented: Binding(get: { enabled && model.twoFactorRequest != nil },
                                        set: { if !$0 && model.twoFactorRequest != nil { model.answerTwoFactor(nil) } })) {
                CodeSheet(title: "Verification code", message: model.twoFactorRequest ?? "", length: 6) { model.answerTwoFactor($0) }
            }
            .sheet(isPresented: Binding(get: { enabled && model.pinRequest },
                                        set: { if !$0 && model.pinRequest { model.answerPIN(nil) } })) {
                CodeSheet(title: "Pair iPhone",
                          message: "Your iPhone is showing a code for pairing with SideLoad. Type it here (only needed once).",
                          length: 6) { model.answerPIN($0) }
            }
    }
}

struct AvatarView: View {
    let text: String
    var size: CGFloat = 32
    var body: some View {
        Circle()
            .fill(Palette.accent.opacity(0.15))
            .frame(width: size, height: size)
            .overlay(Text(text.isEmpty ? "?" : text.prefix(1).uppercased())
                .font(.system(size: size * 0.42, weight: .semibold, design: .rounded))
                .foregroundStyle(Palette.accent))
    }
}

/// Bottom toast that rises, shows progress, then leaves the way it came (like the PC app).
struct ToastView: View {
    @EnvironmentObject var model: AppModel
    var body: some View {
        if let a = model.activity {
            HStack(spacing: 12) {
                Group {
                    switch a.state {
                    case .working: ProgressView().controlSize(.small)
                    case .done: Image(systemName: "checkmark.circle.fill").foregroundStyle(Palette.good)
                    case .failed: Image(systemName: "exclamationmark.triangle.fill").foregroundStyle(Palette.bad)
                    case .cancelled: Image(systemName: "xmark.circle.fill").foregroundStyle(Palette.muted)
                    }
                }
                .font(.system(size: 18))
                .frame(width: 22)
                VStack(alignment: .leading, spacing: 6) {
                    Text(a.title).font(.system(size: 14, weight: .medium)).lineLimit(3)
                    if a.state == .working {
                        ProgressView(value: a.progress).tint(Palette.accent)
                    }
                }
                if a.state == .working {
                    Button("Cancel") { model.cancel() }.font(.system(size: 13, weight: .semibold))
                }
            }
            .padding(14)
            .liquidGlass(in: RoundedRectangle(cornerRadius: 18, style: .continuous), fallback: .regularMaterial)
            .shadow(color: .black.opacity(0.14), radius: 18, y: 6)
            .padding(.horizontal, 16)
            .transition(.move(edge: .bottom).combined(with: .opacity))
        }
    }
}

/// Six-digit code entry (Apple 2FA or the pairing PIN).
struct CodeSheet: View {
    let title: String
    let message: String
    let length: Int
    let done: (String?) -> Void
    @State private var code = ""
    @FocusState private var focused: Bool

    var body: some View {
        VStack(spacing: 18) {
            Capsule().fill(Palette.faint).frame(width: 36, height: 5).padding(.top, 8)
            Text(title).font(.system(size: 22, weight: .bold))
            Text(message).font(.system(size: 15)).foregroundStyle(Palette.muted).multilineTextAlignment(.center)
            TextField("", text: $code)
                .keyboardType(.numberPad)
                .textContentType(.oneTimeCode)
                .font(.system(size: 34, weight: .semibold, design: .monospaced))
                .multilineTextAlignment(.center)
                .padding(.vertical, 12)
                .background(Palette.field, in: RoundedRectangle(cornerRadius: 12, style: .continuous))
                .overlay(RoundedRectangle(cornerRadius: 12, style: .continuous).stroke(Palette.cardStroke))
                .focused($focused)
                .onChange(of: code) { v in
                    let digits = String(v.filter(\.isNumber).prefix(length))
                    if digits != v { code = digits }
                    if digits.count == length { done(digits) }
                }
            Button("Verify") { done(code) }.buttonStyle(PrimaryButtonStyle()).disabled(code.count != length)
            Button("Cancel", role: .cancel) { done(nil) }.foregroundStyle(Palette.muted)
            Spacer()
        }
        .padding(24)
        .presentationDetents([.medium])
        .onAppear { focused = true }
    }
}
