import SwiftUI

/// Potvrzovací tlačítko okna.
struct FormAction {
    var title: String
    var isEnabled = true
    var isWorking = false
    var perform: () -> Void
}

/// Okno s formulářem. Na iPhonu a iPadu s lištou nahoře, na Macu podle obsahu a s tlačítky dole.
struct FormSheet<Content: View, Extra: View>: View {
    let title: String
    var subtitle: (text: String, symbol: String)?
    /// Na Macu pevná výška pro seznamy, které můžou být dlouhé. Bez ní se okno řídí obsahem.
    var height: CGFloat?
    /// Rozepsané údaje nesmí zmizet stažením okna dolů.
    var isChanged = false
    var cancel: (() -> Void)?
    let confirm: FormAction
    @ViewBuilder let content: Content
    /// Vzácné akce: na Macu vlevo dole, na iPhonu a iPadu v posledním řádku.
    @ViewBuilder let extra: Extra

    var body: some View {
        #if os(macOS)
        VStack(spacing: 0) {
            HStack(alignment: .firstTextBaseline) {
                Text(title).font(.headline).accessibilityAddTraits(.isHeader)
                Spacer()
                if let subtitle { Label(subtitle.text, systemImage: subtitle.symbol).foregroundStyle(.secondary) }
            }
            .padding(.horizontal, 20).padding(.top, 18)
            if let height { form.frame(height: height) } else { form.fixedSize(horizontal: false, vertical: true) }
            HStack {
                extra
                Spacer()
                if let cancel { Button("Zrušit", role: .cancel, action: cancel).keyboardShortcut(.cancelAction) }
                if confirm.isWorking {
                    ProgressView().controlSize(.small).frame(minWidth: 60)
                } else {
                    Button(confirm.title, action: confirm.perform).keyboardShortcut(.defaultAction).disabled(!confirm.isEnabled)
                }
            }
            .padding(.horizontal, 20).padding(.bottom, 18).padding(.top, 2)
        }
        .frame(width: 480)
        .interactiveDismissDisabled(isChanged || confirm.isWorking)
        #else
        NavigationStack {
            form
                .navigationTitle(title)
                .navigationSubtitle(subtitle?.text ?? "")
                .navigationBarTitleDisplayMode(.inline)
                .toolbar {
                    if let cancel { ToolbarItem(placement: .cancellationAction) { Button("Zrušit", action: cancel) } }
                    ToolbarItem(placement: .confirmationAction) {
                        if confirm.isWorking { ProgressView() } else { Button(confirm.title, action: confirm.perform).disabled(!confirm.isEnabled) }
                    }
                }
        }
        .interactiveDismissDisabled(isChanged || confirm.isWorking)
        #endif
    }

    private var form: some View {
        Form {
            #if os(macOS)
            content
            #else
            Group {
                content
                if Extra.self != EmptyView.self { Section { extra } }
            }
            // Okno na iPadu je nízké a obvyklé řádky by se do něj nevešly bez posouvání.
            .listRowInsets(.vertical, UIDevice.current.userInterfaceIdiom == .pad ? 4 : nil)
            #endif
        }
        .formStyle(.grouped)
        #if os(iOS)
        .environment(\.defaultMinListRowHeight, 44)
        .listSectionSpacing(.compact)
        .contentMargins(.top, 8, for: .scrollContent)
        #else
        .scrollBounceBehavior(.basedOnSize)
        #endif
    }
}

extension FormSheet where Extra == EmptyView {
    init(
        title: String, subtitle: (text: String, symbol: String)? = nil, height: CGFloat? = nil, isChanged: Bool = false, cancel: (() -> Void)? = nil,
        confirm: FormAction, @ViewBuilder content: () -> Content
    ) {
        self.init(title: title, subtitle: subtitle, height: height, isChanged: isChanged, cancel: cancel, confirm: confirm, content: content, extra: { EmptyView() })
    }
}

/// Nabídka vzácných akcí do `extra`.
struct ExtraMenu<Content: View>: View {
    let title: String
    @ViewBuilder let content: Content

    var body: some View {
        #if os(macOS)
        Menu(title) { content }.fixedSize()
        #else
        // Klepnout jde na celý řádek, ne jen na text.
        Menu { content } label: { Text(title).frame(maxWidth: .infinity, alignment: .leading).contentShape(.rect) }
        #endif
    }
}

extension View {
    /// Chyba z okna se ukáže v něm; hláška ze seznamu by ho zavřela i s tím, co uživatel napsal.
    func problemAlert(_ problem: Binding<String?>) -> some View {
        alert("Něco se nepovedlo", isPresented: .init(get: { problem.wrappedValue != nil }, set: { if !$0 { problem.wrappedValue = nil } })) {
            Button("OK") {}
        } message: {
            Text(problem.wrappedValue ?? "")
        }
    }

    /// Řádek se dvěma texty pod sebou; na iPadu, kde jsou okraje řádků malé, by se text skoro dotýkal čáry.
    func twoLineRow() -> some View {
        #if os(iOS)
        padding(.vertical, UIDevice.current.userInterfaceIdiom == .pad ? 4 : 0)
        #else
        self
        #endif
    }

    /// Pole pro adresy a jména účtů: bez oprav a velkých písmen.
    func plainInput() -> some View {
        #if os(iOS)
        autocorrectionDisabled().textInputAutocapitalization(.never).keyboardType(.URL)
        #else
        autocorrectionDisabled()
        #endif
    }

    /// Pole s heslem. Mac by k němu jinak sám otevřel bublinu „Hesla…“, i bez určení obsahu; u nového hesla ji nenabízí.
    func passwordInput() -> some View {
        #if os(macOS)
        textContentType(.newPassword)
        #else
        self
        #endif
    }

    /// Jméno nebo heslo k serveru, které může na iPhonu a iPadu vyplnit správce hesel. Na Macu se nic nenabízí.
    func filledLogin(isPassword: Bool) -> some View {
        #if os(macOS)
        textContentType(isPassword ? .newPassword : nil)
        #else
        textContentType(isPassword ? .password : .username)
        #endif
    }
}

/// Pole s popiskem vlevo na všech platformách; samotné `TextField` ho na iOS nezobrazí.
struct LabeledField: View {
    let title: String
    @Binding var text: String
    let prompt: String

    init(_ title: String, text: Binding<String>, prompt: String) {
        self.title = title
        _text = text
        self.prompt = prompt
    }

    var body: some View {
        LabeledContent(title) { TextField(title, text: $text, prompt: Text(prompt)).labelsHidden().multilineTextAlignment(.trailing) }
    }
}

/// Adresa a port na jednom řádku. Na iPhonu, v úzkém okně iPadu a s největším písmem by se nevešly, jsou tedy pod sebou.
struct ServerFields: View {
    @Environment(\.dynamicTypeSize) private var dynamicTypeSize
    /// Okno s formulářem se na iPadu hlásí jako úzké vždycky, takže rozhoduje skutečná šířka řádku.
    @State private var isNarrow = false
    @Binding var host: String
    @Binding var port: UInt16
    let prompt: String

    private var isStacked: Bool {
        #if os(iOS)
        UIDevice.current.userInterfaceIdiom == .phone || dynamicTypeSize.isAccessibilitySize || isNarrow
        #else
        false
        #endif
    }

    var body: some View {
        if isStacked {
            LabeledField("Adresa", text: $host, prompt: prompt).plainInput().onGeometryChange(for: Bool.self, of: Self.isNarrow) { isNarrow = $0 }
            LabeledContent("Port") { PortField(port: $port) }
        } else {
            // LabeledContent by popisek Adresa dal i poli s portem.
            HStack(spacing: 10) {
                Text("Adresa").accessibilityHidden(true)
                TextField("Adresa", text: $host, prompt: Text(prompt)).labelsHidden().multilineTextAlignment(.trailing).plainInput().accessibilityLabel("Adresa")
                Text("Port").accessibilityHidden(true)
                PortField(port: $port).frame(width: 58).accessibilityLabel("Port")
            }
            .onGeometryChange(for: Bool.self, of: Self.isNarrow) { isNarrow = $0 }
        }
    }

    private nonisolated static func isNarrow(_ row: GeometryProxy) -> Bool { row.size.width < 380 }
}

/// Neplatný text zůstane v poli vidět a port je zatím 0, takže připojení nejde uložit.
struct PortField: View {
    @Binding var port: UInt16
    @State private var text: String

    init(port: Binding<UInt16>) {
        _port = port
        _text = State(initialValue: String(port.wrappedValue))
    }

    private static func port(in text: String) -> UInt16 { UInt16(text.trimmingCharacters(in: .whitespaces)) ?? 0 }

    var body: some View {
        TextField("Port", text: $text).labelsHidden().multilineTextAlignment(.trailing)
            .foregroundStyle(port == 0 ? .red : .primary)
            .onChange(of: text) { port = Self.port(in: text) }
            #if os(iOS)
            // Číselník iPadu po psaní v jiném poli spolkne první ťuknutí na tlačítko pod ním.
            .keyboardType(UIDevice.current.userInterfaceIdiom == .pad ? .numbersAndPunctuation : .numberPad)
            #endif
    }
}

/// Otazník s vysvětlením, které nemusí být pořád vidět.
struct HelpButton: View {
    let text: String
    @State private var isShown = false

    init(_ text: String) { self.text = text }

    var body: some View {
        Button("Nápověda", systemImage: "questionmark.circle") { isShown = true }
            .labelStyle(.iconOnly).buttonStyle(.borderless).foregroundStyle(.secondary)
            .help(text)
            .popover(isPresented: $isShown) {
                Text(text).font(.callout).fixedSize(horizontal: false, vertical: true).frame(width: 260, alignment: .leading).padding(16)
                    .presentationCompactAdaptation(.popover)
            }
    }
}

/// Popisek řádku s otazníkem.
struct HelpLabel: View {
    let title: String, help: String

    init(_ title: String, _ help: String) { (self.title, self.help) = (title, help) }

    var body: some View {
        HStack(spacing: 6) {
            Text(title)
            HelpButton(help)
        }
    }
}

/// „1 připojení“, „5 připojení“: tvar podle počtu.
func counted(_ count: Int, _ one: String, _ few: String, _ many: String) -> String { "\(count) \(count == 1 ? one : (2...4).contains(count) ? few : many)" }
