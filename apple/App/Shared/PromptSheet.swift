import RemoteDesktopCore
import RemoteKit
import SwiftUI

/// Otázky, které padnou při připojování: heslo, klíč SSH serveru, volba relace.
struct PromptSheet: View {
    let session: any RemoteConnection
    let prompt: SessionPrompt

    var body: some View {
        NavigationStack {
            Group {
                switch prompt {
                case .credentials(let request): CredentialsForm(session: session, request: request)
                case .hostKey(let challenge): HostKeyForm(session: session, challenge: challenge)
                case .keyboardInteractive(let request): QuestionsForm(session: session, request: request)
                case .sessionSelect(let request): SessionChoiceForm(session: session, request: request)
                case .keyPassphrase(let request): PassphraseForm(session: session, request: request)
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
        // Na iPadu se list s polovičními výškami v relaci přes celou obrazovku donekonečna přepočítává
        // a aplikace zamrzne; tam stačí běžné okno uprostřed.
        .modifier(PhoneDetents())
        // Průhledná výchozí varianta je nad obrazem plochy nečitelná.
        .presentationBackground(Color(uiColor: .systemGroupedBackground))
        #endif
    }
}

#if os(iOS)
private struct PhoneDetents: ViewModifier {
    func body(content: Content) -> some View {
        if UIDevice.current.userInterfaceIdiom == .phone {
            content.presentationDetents([.medium, .large])
        } else {
            content
        }
    }
}
#endif

private struct CredentialsForm: View {
    let session: any RemoteConnection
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
                    Text(rejection).foregroundStyle(.red)
                } else if session.profile.kind == .ssh, session.profile.sshLoginMethod != .password {
                    Text((session as? TerminalModel)?.keyFailure ?? "Samotný klíč k přihlášení nestačil. Server ho nejspíš nezná (patří do souboru ~/.ssh/authorized_keys), nebo chce i heslo.")
                }
            }
        }
        .navigationTitle(session.profile.displayName)
        .toolbar {
            ToolbarItem(placement: .confirmationAction) { Button("Připojit", action: submit).disabled(!canSubmit) }
        }
        .onAppear {
            username = request.context.isSSH ? request.suggestedUsername ?? "" : session.profile.username
            isPasswordFocused = !username.isEmpty
        }
        .onChange(of: request.attempt) { password = "" }
    }

    private var rejection: String {
        if request.context.isSSH { return "Jméno nebo heslo nesouhlasí." }
        return session.profile.kind == .windows
            ? "Jméno nebo heslo nesouhlasí. PIN místo hesla nejde použít."
            : "Jméno nebo heslo nesouhlasí, nebo účet nesmí sdílet obrazovku."
    }

    private var canSubmit: Bool { !password.isEmpty && (!asksForName || !username.isEmpty) }

    private func submit() {
        guard canSubmit else { return }
        session.answerPrompt(.credentials(username: username, password: password), remember: remember)
        password = ""
    }
}

private struct PassphraseForm: View {
    let session: any RemoteConnection
    let request: KeyPassphraseRequest
    @State private var passphrase = ""
    @FocusState private var isFocused: Bool

    var body: some View {
        Form {
            Section {
                SecureField("Heslo ke klíči", text: $passphrase).focused($isFocused).onSubmit(submit)
            } header: {
                Text("Klíč \(request.keyName)")
            } footer: {
                if request.attempt > 1 { Text("Heslo ke klíči nesouhlasí.").foregroundStyle(.red) }
            }
        }
        .navigationTitle(session.profile.displayName)
        .toolbar {
            ToolbarItem(placement: .confirmationAction) { Button("Připojit", action: submit).disabled(passphrase.isEmpty) }
        }
        .onAppear { isFocused = true }
        .onChange(of: request.attempt) { passphrase = "" }
    }

    private func submit() {
        guard !passphrase.isEmpty else { return }
        session.answerPrompt(.passphrase(passphrase))
        passphrase = ""
    }
}

private struct HostKeyForm: View {
    let session: any RemoteConnection
    let challenge: HostKeyChallenge

    var body: some View {
        Form {
            switch challenge.status {
            case .unknown:
                Section {
                    LabeledContent(isCertificate ? "Počítač" : "Server", value: "\(challenge.host):\(challenge.port)")
                    fingerprint(isCertificate ? "Otisk certifikátu" : "Otisk klíče", challenge.fingerprint)
                } footer: {
                    Text(isCertificate ? "Systém certifikát tohoto počítače neověřil a ty jsi ho zatím neschválil. Windows si ho většinou vystavují samy, může to ale být i cizí počítač. Heslo se odešle až po schválení." : "K tomuto serveru se připojuješ poprvé. Porovnej otisk s tím, co na něm vypíše ssh-keygen -lf /etc/ssh/ssh_host_ed25519_key.pub.")
                }
                Button("Otisk souhlasí, pokračovat") { session.answerPrompt(.trustHostKey(remember: true)) }
                if isCertificate {
                    Section {
                        DisclosureGroup("Jak otisk zjistit ve Windows") {
                            Text(Self.fingerprintCommand).font(.footnote.monospaced()).textSelection(.enabled)
                        }
                    } footer: {
                        Text("Příkaz spusť v PowerShellu jako správce. Okno certifikátu ve Windows ukazuje jiný, kratší otisk.")
                    }
                }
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

    private static let fingerprintCommand = #"gci 'Cert:\LocalMachine\Remote Desktop' | % { [BitConverter]::ToString([Security.Cryptography.SHA256]::Create().ComputeHash($_.RawData)).Replace('-',':') }"#

    private func fingerprint(_ title: String, _ value: String) -> some View {
        VStack(alignment: .leading, spacing: 4) {
            Text(title)
            Text(value).font(.callout.monospaced()).textSelection(.enabled).foregroundStyle(.secondary)
        }
    }
}

private struct QuestionsForm: View {
    let session: any RemoteConnection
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
    let session: any RemoteConnection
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
