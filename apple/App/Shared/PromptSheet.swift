import RemoteDesktopCore
import RemoteKit
import SwiftUI

/// Otázky, které padnou při připojování: heslo, klíč SSH serveru, volba relace.
struct PromptSheet: View {
    let session: SessionModel
    let prompt: SessionPrompt

    var body: some View {
        NavigationStack {
            Group {
                switch prompt {
                case .credentials(let request): CredentialsForm(session: session, request: request)
                case .hostKey(let challenge): HostKeyForm(session: session, challenge: challenge)
                case .keyboardInteractive(let request): QuestionsForm(session: session, request: request)
                case .sessionSelect(let request): SessionChoiceForm(session: session, request: request)
                case .keyPassphrase: Text("Klíče s heslem aplikace zatím neumí.").padding()
                }
            }
            .formStyle(.grouped)
            .toolbar {
                ToolbarItem(placement: .cancellationAction) { Button("Zrušit") { session.answerPrompt(.cancel) } }
            }
        }
        .interactiveDismissDisabled()
        #if os(macOS)
        .frame(width: 420).frame(minHeight: 260)
        #else
        .presentationDetents([.medium, .large])
        // Průhledná výchozí varianta je nad obrazem plochy nečitelná.
        .presentationBackground(Color(uiColor: .systemGroupedBackground))
        #endif
    }
}

private struct CredentialsForm: View {
    let session: SessionModel
    let request: CredentialRequest
    @State private var username = ""
    @State private var password = ""
    @State private var remember = true
    @FocusState private var isPasswordFocused: Bool

    private var asksForName: Bool { request.kind == .usernameAndPassword && !request.context.isSSH }

    var body: some View {
        Form {
            Section {
                if asksForName {
                    TextField("Uživatel", text: $username).plainInput().textContentType(.username)
                }
                SecureField("Heslo", text: $password).focused($isPasswordFocused).textContentType(.password).onSubmit(submit)
                Toggle("Uložit do Klíčenky", isOn: $remember)
            } header: {
                Text(request.context.isSSH ? "Účet na SSH serveru" : session.profile.kind == .windows ? "Účet ve Windows" : "Účet na vzdáleném Macu")
            } footer: {
                if request.attempt > 1 {
                    Text(session.profile.kind == .windows ? "Jméno nebo heslo nesouhlasí. PIN místo hesla nejde použít." : "Jméno nebo heslo nesouhlasí, nebo účet nesmí sdílet obrazovku.").foregroundStyle(.red)
                }
            }
        }
        .navigationTitle(session.profile.displayName)
        .toolbar {
            ToolbarItem(placement: .confirmationAction) { Button("Připojit", action: submit).disabled(!canSubmit) }
        }
        .onAppear {
            username = request.context.isSSH ? session.profile.tunnel?.username ?? "" : session.profile.username
            isPasswordFocused = !username.isEmpty
        }
        .onChange(of: request.attempt) { password = "" }
    }

    private var canSubmit: Bool { !password.isEmpty && (!asksForName || !username.isEmpty) }

    private func submit() {
        guard canSubmit else { return }
        session.answerPrompt(.credentials(username: username, password: password), remember: remember)
        password = ""
    }
}

private struct HostKeyForm: View {
    let session: SessionModel
    let challenge: HostKeyChallenge

    var body: some View {
        Form {
            switch challenge.status {
            case .unknown:
                Section {
                    LabeledContent(isCertificate ? "Počítač" : "Server", value: "\(challenge.host):\(challenge.port)")
                    fingerprint(isCertificate ? "Otisk certifikátu" : "Otisk klíče", challenge.fingerprint)
                } footer: {
                    Text(isCertificate ? "K tomuto počítači se připojuješ poprvé a jeho certifikát si vystavil sám, což je u Windows běžné. Heslo se odešle, až ho schválíš. Pokud si nejsi jistý sítí, porovnej otisk s tím ve Windows." : "K tomuto serveru se připojuješ poprvé. Porovnej otisk s tím, co na něm vypíše ssh-keygen -lf /etc/ssh/ssh_host_ed25519_key.pub.")
                }
                Button("Otisk souhlasí, pokračovat") { session.answerPrompt(.trustHostKey(remember: true)) }
            case .changed(let previous):
                Section {
                    fingerprint("Uložený otisk", previous)
                    fingerprint("Nový otisk", challenge.fingerprint)
                } footer: {
                    Text(isCertificate ? "Počítač se prokázal jiným certifikátem než dřív. Windows si ho občas obnoví samy, může to ale být i cizí počítač. Spojení je zablokované a heslo se neodeslalo. Pokud je změna v pořádku, zapomeň starý certifikát v úpravě připojení." : "Server se prokázal jiným klíčem než dřív. Může jít o přeinstalovaný počítač, ale i o útok. Spojení je zablokované. Pokud víš, proč se klíč změnil, zapomeň ten starý v úpravě připojení.")
                        .foregroundStyle(.red)
                }
            }
        }
        .navigationTitle(isCertificate ? "Ověření počítače" : "Ověření serveru")
    }

    private var isCertificate: Bool { session.profile.kind == .windows }

    private func fingerprint(_ title: String, _ value: String) -> some View {
        VStack(alignment: .leading, spacing: 4) {
            Text(title)
            Text(value).font(.callout.monospaced()).textSelection(.enabled).foregroundStyle(.secondary)
        }
    }
}

private struct QuestionsForm: View {
    let session: SessionModel
    let request: KeyboardInteractiveRequest
    @State private var answers: [Int: String] = [:]

    var body: some View {
        Form {
            Section {
                ForEach(Array(request.questions.enumerated()), id: \.offset) { index, question in
                    let text = Binding { answers[index] ?? "" } set: { answers[index] = $0 }
                    if question.echoesInput { TextField(question.text, text: text) } else { SecureField(question.text, text: text) }
                }
            } footer: {
                Text(request.instruction)
            }
        }
        .navigationTitle(request.title.isEmpty ? "Ověření na SSH serveru" : request.title)
        .toolbar {
            ToolbarItem(placement: .confirmationAction) {
                Button("Pokračovat") { session.answerPrompt(.answers(request.questions.indices.map { answers[$0] ?? "" })) }
            }
        }
    }
}

private struct SessionChoiceForm: View {
    let session: SessionModel
    let request: SessionSelectRequest

    var body: some View {
        Form {
            Section {
                if request.choices.contains(.askToShareConsole) {
                    Button("Požádat o sdílení obrazovky") { session.answerPrompt(.sessionChoice(.askToShareConsole)) }
                }
                if request.choices.contains(.logInAsSelf) {
                    Button("Přihlásit se do vlastní relace") { session.answerPrompt(.sessionChoice(.logInAsSelf)) }
                }
            } footer: {
                Text(request.previousRequestDeclined ? "\(request.consoleUser) sdílení odmítl(a)." : "Na Macu právě pracuje \(request.consoleUser).")
            }
        }
        .navigationTitle("Mac se používá")
    }
}
