import SwiftUI

struct SettingsView: View {
    @EnvironmentObject var model: AppModel

    var body: some View {
        ScrollView {
            VStack(alignment: .leading, spacing: 10) {
                SectionLabel(text: "Podepisování")
                Card(padding: 0) {
                    VStack(spacing: 0) {
                        toggle("Odebrat rozšíření aplikace", "Widgety a share extensions. U bezplatného účtu šetří App ID.", $model.settings.removeExtensions)
                        Divider().padding(.leading, 16)
                        toggle("Odebrat aplikaci pro Apple Watch", nil, $model.settings.removeWatchApp)
                    }
                }

                SectionLabel(text: "Automatická obnova")
                Card(padding: 0) {
                    VStack(spacing: 0) {
                        toggle("Připomínat obnovu", "Když aplikaci zbývá méně dní, než je nastaveno.", $model.settings.autoRefresh)
                        Divider().padding(.leading, 16)
                        Stepper(value: $model.settings.refreshDaysBefore, in: 1...6) {
                            Text("Obnovit, když zbývá méně než \(model.settings.refreshDaysBefore) d")
                                .font(.system(size: 15))
                        }
                        .padding(.horizontal, 16).padding(.vertical, 12)
                    }
                }

                SectionLabel(text: "Anisette server")
                Card {
                    VStack(alignment: .leading, spacing: 10) {
                        Text("Apple vyžaduje „identitu stroje“. Spočítá ji veřejný server, stejně jako v počítači.")
                            .font(.system(size: 13)).foregroundStyle(Palette.muted)
                        TextField("https://…", text: $model.settings.anisetteURL)
                            .textInputAutocapitalization(.never).autocorrectionDisabled()
                            .keyboardType(.URL)
                            .padding(10)
                            .background(Palette.field, in: RoundedRectangle(cornerRadius: 10, style: .continuous))
                            .overlay(RoundedRectangle(cornerRadius: 10, style: .continuous).stroke(Palette.cardStroke))
                    }
                }

                SectionLabel(text: "Spárování")
                Card(padding: 0) {
                    VStack(spacing: 0) {
                        Button {
                            RPPairingStore.reset()
                            model.alert = "Spárování smazáno. Při další instalaci iPhone znovu ukáže kód."
                        } label: {
                            NavRow(icon: "link", title: "Spárovat znovu", subtitle: "Když instalace hlásí chybu spárování")
                        }
                        Divider().padding(.leading, 52)
                        Button {
                            if PairingStore.importFromDocuments() { model.alert = "Pairing soubor načten." }
                            else { model.alert = "Ve složce SideLoadu (aplikace Soubory) není žádný pairing soubor." }
                        } label: {
                            NavRow(icon: "doc.badge.plus", title: "Načíst pairing soubor", subtitle: "Pro iOS starší než 17.4")
                        }
                    }
                }
                .buttonStyle(.plain)

                SectionLabel(text: "Diagnostika")
                Card(padding: 0) {
                    NavigationLink { LogView() } label: {
                        NavRow(icon: "doc.text.magnifyingglass", title: "Log", subtitle: "Podrobný záznam všeho, co SideLoad dělá.")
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
        .navigationTitle("Nastavení")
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
            Text(log.text.isEmpty ? "Zatím nic." : log.text)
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
                                Text(model.session != nil ? "Přihlášeno" : model.hasPassword ? "Uložený účet" : "Nepřihlášeno")
                                    .font(.system(size: 17, weight: .semibold))
                                Text(model.settings.teamName.map { "Tým \($0)" } ?? "Přihlas se Apple ID, kterým se mají aplikace podepisovat.")
                                    .font(.system(size: 13)).foregroundStyle(Palette.muted)
                            }
                        }
                    }

                    Card {
                        VStack(alignment: .leading, spacing: 12) {
                            field("Apple ID", text: $appleId, secure: false)
                            field("Heslo", text: $password, secure: true)
                            Toggle(isOn: $remember) {
                                VStack(alignment: .leading, spacing: 2) {
                                    Text("Zapamatovat heslo").font(.system(size: 15))
                                    Text("V klíčence iPhonu. Potřeba pro obnovu bez ptaní.").font(.system(size: 12)).foregroundStyle(Palette.muted)
                                }
                            }.tint(Palette.good)
                            Button("Přihlásit") {
                                model.signIn(appleId: appleId.trimmingCharacters(in: .whitespaces), password: password, remember: remember)
                                password = ""
                            }
                            .buttonStyle(PrimaryButtonStyle())
                            .disabled(appleId.isEmpty || password.isEmpty || model.isBusy)
                            if model.hasPassword || model.session != nil {
                                Button("Odhlásit", role: .destructive) { model.signOut() }
                                    .frame(maxWidth: .infinity)
                            }
                        }
                    }

                    HStack(alignment: .top, spacing: 8) {
                        Image(systemName: "lock").font(.system(size: 12)).foregroundStyle(Palette.muted)
                        Text("Heslo jde jen přímo na servery Apple. Anisette server dostává pouze identitu tohoto zařízení, ne tvé údaje.")
                            .font(.system(size: 12)).foregroundStyle(Palette.muted)
                    }
                }
                .padding(20)
            }
            .background(Palette.background.ignoresSafeArea())
            .navigationTitle("Účet")
            .navigationBarTitleDisplayMode(.inline)
            .toolbar { ToolbarItem(placement: .confirmationAction) { Button("Hotovo") { dismiss() } } }
            .onAppear { appleId = model.settings.appleId }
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
