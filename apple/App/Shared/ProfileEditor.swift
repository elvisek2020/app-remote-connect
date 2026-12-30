import RemoteKit
import SwiftUI

struct ProfileEditor: View {
    @Environment(AppModel.self) private var app
    @Environment(\.dismiss) private var dismiss
    @State var profile: ConnectionProfile
    let isNew: Bool
    @State private var asksToForgetKey = false

    var body: some View {
        NavigationStack {
            Form {
                Section {
                    LabeledField("Adresa", text: $profile.host, prompt: "mac.local nebo 192.168.1.10").plainInput()
                    LabeledField("Název", text: $profile.name, prompt: "Volitelný")
                    LabeledField("Uživatel na Macu", text: $profile.username, prompt: "Jméno účtu").plainInput()
                } footer: {
                    Text("Na Macu zapni Nastavení › Obecné › Sdílení › Sdílení obrazovky. Kvůli kritické chybě CVE-2026-65400 potřebuje aspoň macOS 26.6.1, 15.7.9 nebo 14.8.9.")
                }
                Section {
                    Picker("Obraz", selection: $profile.pictureMode) {
                        Text("Standardní").tag(ConnectionProfile.PictureMode.standard)
                        Text("Vysoký výkon").tag(ConnectionProfile.PictureMode.highPerformance)
                    }
                    .disabled(profile.tunnel != nil)
                    Toggle("Společná textová schránka", isOn: $profile.sharesClipboard)
                } footer: {
                    Text("Vysoký výkon posílá obraz jako video. Displeje vzdáleného Macu jsou po dobu relace zhasnuté a nejde přes SSH tunel.")
                }
                Section {
                    Toggle("Připojit přes SSH tunel", isOn: usesTunnel)
                    if profile.tunnel != nil {
                        LabeledField("SSH server", text: tunnel.host, prompt: "Stejný jako adresa").plainInput()
                        LabeledField("Uživatel SSH", text: tunnel.username, prompt: "Jméno účtu").plainInput()
                        LabeledContent("Port SSH") { TextField("22", value: tunnel.port, format: .number.grouping(.never)).labelsHidden().multilineTextAlignment(.trailing) }
                        if !isNew {
                            Button("Zapomenout klíč SSH serveru") { asksToForgetKey = true }
                                .confirmationDialog("Zapomenout klíč SSH serveru?", isPresented: $asksToForgetKey) {
                                    Button("Zapomenout", role: .destructive) { app.forgetHostKey(profile) }
                                } message: {
                                    Text("Při dalším připojení ověříš otisk znovu. Pokud je soubor s klíči poškozený, zapomenou se klíče všech serverů.")
                                }
                        }
                    }
                }
                if !isNew {
                    Section { Button("Zapomenout uložená hesla") { app.forgetPasswords(profile) } }
                }
            }
            .formStyle(.grouped)
            .navigationTitle(isNew ? "Nový Mac" : "Upravit připojení")
            .toolbar {
                ToolbarItem(placement: .cancellationAction) { Button("Zrušit") { dismiss() } }
                ToolbarItem(placement: .confirmationAction) {
                    Button("Uložit") {
                        app.save(profile.trimmed())
                        dismiss()
                    }
                    .disabled(!profile.trimmed().isComplete)
                }
            }
        }
        #if os(macOS)
        .frame(width: 480, height: 520)
        #endif
    }

    private var usesTunnel: Binding<Bool> {
        Binding {
            profile.tunnel != nil
        } set: { isOn in
            profile.tunnel = isOn ? .init(username: profile.username) : nil
            if isOn { profile.pictureMode = .standard }
        }
    }

    private var tunnel: Binding<ConnectionProfile.Tunnel> {
        Binding { profile.tunnel ?? .init() } set: { profile.tunnel = $0 }
    }
}

/// Pole s popiskem vlevo na všech platformách; samotné `TextField` ho na iOS nezobrazí.
private struct LabeledField: View {
    let title: String
    @Binding var text: String
    let prompt: String

    init(_ title: String, text: Binding<String>, prompt: String) {
        self.title = title
        _text = text
        self.prompt = prompt
    }

    var body: some View {
        LabeledContent(title) {
            TextField(title, text: $text, prompt: Text(prompt)).labelsHidden().multilineTextAlignment(.trailing)
        }
    }
}

extension View {
    /// Pole pro adresy a jména účtů: bez oprav a velkých písmen.
    func plainInput() -> some View {
        #if os(iOS)
        autocorrectionDisabled().textInputAutocapitalization(.never).keyboardType(.URL)
        #else
        autocorrectionDisabled()
        #endif
    }
}
