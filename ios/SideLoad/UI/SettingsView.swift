import SwiftUI

struct SettingsView: View {
    @EnvironmentObject var model: AppModel

    var body: some View {
        ScrollView {
            VStack(alignment: .leading, spacing: 10) {
                SectionLabel(text: "Signing")
                Card(padding: 0) {
                    VStack(spacing: 0) {
                        toggle("Remove app extensions", "Widgets and share extensions. Saves App IDs on a free account.", $model.settings.removeExtensions)
                        Divider().padding(.leading, 16)
                        toggle("Remove Apple Watch app", nil, $model.settings.removeWatchApp)
                    }
                }

                SectionLabel(text: "Auto refresh")
                Card(padding: 0) {
                    VStack(spacing: 0) {
                        toggle("Remind me to refresh", "When an app has fewer days left than set below.", $model.settings.autoRefresh)
                        Divider().padding(.leading, 16)
                        Stepper(value: $model.settings.refreshDaysBefore, in: 1...6) {
                            Text("Refresh when less than \(model.settings.refreshDaysBefore) d left")
                                .font(.system(size: 15))
                        }
                        .padding(.horizontal, 16).padding(.vertical, 12)
                    }
                }

                SectionLabel(text: "Anisette server")
                Card {
                    VStack(alignment: .leading, spacing: 10) {
                        Text("Apple requires a “machine identity”. A public server computes it, same as on the computer.")
                            .font(.system(size: 13)).foregroundStyle(Palette.muted)
                        TextField("https://…", text: $model.settings.anisetteURL)
                            .textInputAutocapitalization(.never).autocorrectionDisabled()
                            .keyboardType(.URL)
                            .padding(10)
                            .background(Palette.field, in: RoundedRectangle(cornerRadius: 10, style: .continuous))
                            .overlay(RoundedRectangle(cornerRadius: 10, style: .continuous).stroke(Palette.cardStroke))
                    }
                }

                SectionLabel(text: "Pairing")
                Card(padding: 0) {
                    VStack(spacing: 0) {
                        Button {
                            RPPairingStore.reset()
                            model.alert = "Pairing deleted. The iPhone will show a code again on the next install."
                        } label: {
                            NavRow(icon: "link", title: "Pair again", subtitle: "When installing reports a pairing error")
                        }
                        Divider().padding(.leading, 52)
                        Button {
                            if PairingStore.importFromDocuments() { model.alert = "Pairing file loaded." }
                            else { model.alert = "There's no pairing file in SideLoad's folder (Files app)." }
                        } label: {
                            NavRow(icon: "doc.badge.plus", title: "Load pairing file", subtitle: "For iOS older than 17.4")
                        }
                    }
                }
                .buttonStyle(.plain)

                SectionLabel(text: "Diagnostics")
                Card(padding: 0) {
                    NavigationLink { LogView() } label: {
                        NavRow(icon: "doc.text.magnifyingglass", title: "Log", subtitle: "A detailed record of everything SideLoad does.")
                    }
                    .buttonStyle(.plain)
                }

                Text("SideLoad \(Bundle.main.object(forInfoDictionaryKey: "CFBundleShortVersionString") as? String ?? "")")
                    .font(.system(size: 12)).foregroundStyle(Palette.faint)
                    .frame(maxWidth: .infinity).padding(.top, 16)
            }
            .padding(20)
            .padding(.bottom, 80)
        }
        .background(Palette.background.ignoresSafeArea())
        .navigationTitle("Settings")
        .onChange(of: model.settings.removeExtensions) { _ in model.settings.save() }
        .onChange(of: model.settings.removeWatchApp) { _ in model.settings.save() }
        .onChange(of: model.settings.autoRefresh) { _ in model.settings.save() }
        .onChange(of: model.settings.refreshDaysBefore) { _ in model.settings.save() }
        .onDisappear { model.settings.save() }
    }

    private func toggle(_ title: String, _ subtitle: String?, _ value: Binding<Bool>) -> some View {
        Toggle(isOn: value) {
            VStack(alignment: .leading, spacing: 2) {
                Text(title).font(.system(size: 15))
                if let subtitle { Text(subtitle).font(.system(size: 12)).foregroundStyle(Palette.muted) }
            }
        }
        .tint(Palette.good)
        .padding(.horizontal, 16).padding(.vertical, 12)
    }
}

struct NavRow: View {
    let icon: String
    let title: String
    let subtitle: String
    var body: some View {
        HStack(spacing: 14) {
            Image(systemName: icon).font(.system(size: 17)).foregroundStyle(Palette.muted).frame(width: 24)
            VStack(alignment: .leading, spacing: 2) {
                Text(title).font(.system(size: 15)).foregroundStyle(.primary)
                Text(subtitle).font(.system(size: 12)).foregroundStyle(Palette.muted)
            }
            Spacer()
            Image(systemName: "chevron.right").font(.system(size: 13, weight: .semibold)).foregroundStyle(Palette.faint)
        }
        .padding(.horizontal, 16).padding(.vertical, 12)
        .contentShape(Rectangle())
    }
}

struct LogView: View {
    @EnvironmentObject var log: Log
    var body: some View {
        ScrollView {
            Text(log.text.isEmpty ? "Nothing yet." : log.text)
                .font(.system(size: 12, design: .monospaced))
                .textSelection(.enabled)
                .frame(maxWidth: .infinity, alignment: .leading)
                .padding(16)
        }
        .background(Palette.background.ignoresSafeArea())
        .navigationTitle("Log")
        .toolbar {
            ToolbarItem(placement: .navigationBarTrailing) {
                ShareLink(item: log.text) { Image(systemName: "square.and.arrow.up") }
            }
        }
    }
}

struct AccountView: View {
    @EnvironmentObject var model: AppModel
    @Environment(\.dismiss) private var dismiss
    @State private var appleId = ""
    @State private var password = ""
    @State private var remember = true

    var body: some View {
        NavigationStack {
            ScrollView {
                VStack(alignment: .leading, spacing: 16) {
                    Card {
                        HStack(spacing: 14) {
                            AvatarView(text: model.settings.appleId, size: 52)
                            VStack(alignment: .leading, spacing: 3) {
                                Text(model.session != nil ? "Signed in" : model.hasPassword ? "Saved account" : "Not signed in")
                                    .font(.system(size: 17, weight: .semibold))
                                Text(model.settings.teamName.map { "Team \($0)" } ?? "Sign in with the Apple ID that should sign your apps.")
                                    .font(.system(size: 13)).foregroundStyle(Palette.muted)
                            }
                        }
                    }

                    Card {
                        VStack(alignment: .leading, spacing: 12) {
                            field("Apple ID", text: $appleId, secure: false)
                            field("Password", text: $password, secure: true)
                            Toggle(isOn: $remember) {
                                VStack(alignment: .leading, spacing: 2) {
                                    Text("Remember password").font(.system(size: 15))
                                    Text("In the iPhone's keychain. Needed to refresh without asking.").font(.system(size: 12)).foregroundStyle(Palette.muted)
                                }
                            }.tint(Palette.good)
                            Button {
                                model.signIn(appleId: appleId.trimmingCharacters(in: .whitespaces), password: password, remember: remember)
                                password = ""
                            } label: {
                                Text("Sign In").frame(maxWidth: .infinity)
                            }
                            .systemProminentButton()
                            .disabled(appleId.isEmpty || password.isEmpty || model.isBusy)
                            if model.hasPassword || model.session != nil {
                                Button(role: .destructive) { model.signOut() } label: {
                                    Text("Sign Out").frame(maxWidth: .infinity)
                                }
                                .systemButton()
                            }
                        }
                    }

                    HStack(alignment: .top, spacing: 8) {
                        Image(systemName: "lock").font(.system(size: 12)).foregroundStyle(Palette.muted)
                        Text("Your password goes straight to Apple's servers only. The anisette server gets just this device's identity, not your details.")
                            .font(.system(size: 12)).foregroundStyle(Palette.muted)
                    }
                }
                .padding(20)
            }
            .background(Palette.background.ignoresSafeArea())
            .navigationTitle("Account")
            .navigationBarTitleDisplayMode(.inline)
            .toolbar { ToolbarItem(placement: .confirmationAction) { Button("Done") { dismiss() } } }
            .onAppear { appleId = model.settings.appleId }
            .codeSheets(model)
            // signed in: nothing left to do here
            .onChange(of: model.session != nil) { signedIn in if signedIn { dismiss() } }
        }
    }

    private func field(_ label: String, text: Binding<String>, secure: Bool) -> some View {
        VStack(alignment: .leading, spacing: 6) {
            Text(label).font(.system(size: 12)).foregroundStyle(Palette.muted)
            Group {
                if secure { SecureField("", text: text).textContentType(.password) }
                else { TextField("", text: text).textContentType(.username).keyboardType(.emailAddress) }
            }
            .textInputAutocapitalization(.never).autocorrectionDisabled()
            .padding(11)
            .background(Palette.field, in: RoundedRectangle(cornerRadius: 10, style: .continuous))
            .overlay(RoundedRectangle(cornerRadius: 10, style: .continuous).stroke(Palette.cardStroke))
        }
    }
}
