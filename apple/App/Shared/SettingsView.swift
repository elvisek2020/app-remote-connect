import RemoteKit
import SwiftUI

/// Nastavení: na Macu okno (⌘,), na iPhonu a iPadu z nabídky seznamu. Všechno platí hned a jen v tomto zařízení.
struct SettingsView: View {
    @Environment(AppModel.self) private var app
    #if os(macOS)
    let updates: UpdateController
    /// Kolik místa na výšku okno smí zabrat. Nil je celá obrazovka, na které se otevře.
    var available: CGFloat?
    @AppStorage(UpdateController.Key.isAutomatic, store: UpdateController.defaults) private var isAutomatic = true
    @AppStorage(MenuBarIcon.key) private var showsMenuBarIcon = true
    @AppStorage(OpeningPlace.key) private var openingPlace = OpeningPlace.tab
    #else
    @Environment(\.dismiss) private var dismiss
    @Environment(\.supportsMultipleWindows) private var supportsMultipleWindows
    @AppStorage(AppWindows.allowsMoreKey) private var allowsMoreWindows = false
    #endif

    var body: some View {
        #if os(macOS)
        LimitedHeight(width: 440, limit: available ?? Self.screenSpace) { form }
        #else
        FormSheet(title: "Nastavení", confirm: .init(title: "Hotovo") { dismiss() }) {
            LockSettings()
            PictureSettings()
            if supportsMultipleWindows {
                Section {
                    Toggle("Víc oken", isOn: $allowsMoreWindows)
                } footer: {
                    Text("Připojení pak otevřeš i ve vlastním okně: podrž ho v seznamu a zvol Otevřít v novém okně. Zavřením okna jeho připojení skončí, ostatní běží dál.")
                }
            }
        }
        #endif
    }

    #if os(macOS)
    private var form: some View {
        Form {
            LockSettings()
            PictureSettings()
            Section("Okna") {
                Picker("Otevírat připojení", selection: $openingPlace) { ForEach(OpeningPlace.allCases, id: \.self) { Text($0.title) } }
                Toggle(isOn: $showsMenuBarIcon) {
                    Text("Ukazovat ikonu v liště nabídek")
                    Text("Připojíš se z ní k oblíbeným. Aplikace pak běží dál, i když zavřeš všechna okna.")
                }
            }
            Section("Aktualizace") {
                LabeledContent("Verze", value: AppInfo.version)
                Toggle(isOn: $isAutomatic) {
                    Text("Automaticky hledat novou verzi")
                    Text("Nejvýš jednou denně, na stránce projektu na GitHubu.")
                }
                HStack {
                    Spacer()
                    Button("Zkontrolovat aktualizace…") { updates.check() }.disabled(updates.isBusy)
                }
            }
        }
        .formStyle(.grouped)
    }

    /// Obrazovka bez lišty nabídek a Docku, po odečtení záhlaví okna.
    private static var screenSpace: CGFloat {
        (NSScreen.main?.visibleFrame.height ?? 800) - NSWindow.frameRect(forContentRect: .zero, styleMask: .titled).height
    }
    #endif
}

#if os(macOS)
/// Pevně široký a vysoký jako obsah, nejvýš ale `limit`. Co se nevejde, se ve formuláři posouvá.
private nonisolated struct LimitedHeight: Layout {
    let width: CGFloat
    let limit: CGFloat

    func sizeThatFits(proposal: ProposedViewSize, subviews: Subviews, cache: inout ()) -> CGSize {
        let ideal = subviews.first?.sizeThatFits(ProposedViewSize(width: width, height: nil)).height ?? 0
        return CGSize(width: width, height: min(ideal, limit))
    }

    func placeSubviews(in bounds: CGRect, proposal: ProposedViewSize, subviews: Subviews, cache: inout ()) {
        subviews.first?.place(at: bounds.origin, proposal: ProposedViewSize(bounds.size))
    }
}
#endif

/// Obraz vzdálené plochy a jeho měření.
struct PictureSettings: View {
    static let windowsKey = "windowsPicture", measuringKey = "showsPictureMeter"
    @AppStorage(windowsKey) private var picture = WindowsPicture.classic
    @AppStorage(measuringKey) private var isMeasured = false

    var body: some View {
        Section {
            Picker("Obraz vzdálené plochy", selection: $picture) { ForEach(WindowsPicture.allCases, id: \.self) { Text(Self.title($0)) } }
            Toggle("Ukazovat měření obrazu", isOn: $isMeasured)
        } header: {
            Text("Obraz")
        } footer: {
            Text("Platí od příštího připojení k Windows. H.264 se hodí hlavně na video. Kdyby se obraz kazil, vrať se k běžnému. Měření ukáže snímky a přijatá data v rohu relace, i u Macu.")
                .frame(maxWidth: .infinity, alignment: .leading).multilineTextAlignment(.leading)
        }
    }

    private static func title(_ picture: WindowsPicture) -> String {
        switch picture {
        case .classic: "Běžný"
        case .pipeline: "Plynulejší"
        case .h264: "Plynulejší s H.264"
        }
    }
}

/// Zámek aplikace. Dokud uživatel změnu nepotvrdí, platí dál stará volba.
private struct LockSettings: View {
    @Environment(AppModel.self) private var app
    @State private var problem: String?
    @State private var isChanging = false

    private var options: LockOptions { app.lock.options }

    var body: some View {
        Section {
            Toggle("Zamykat aplikaci", isOn: binding({ $0.isOn }) { LockOptions(isOn: $1, afterLeaving: $0.afterLeaving, whenIdle: $0.whenIdle) })
            if options.isOn {
                Picker("Po odchodu z aplikace", selection: binding({ $0.afterLeaving }) { LockOptions(isOn: $0.isOn, afterLeaving: $1, whenIdle: $0.whenIdle) }) {
                    ForEach(LockOptions.leavingChoices, id: \.self) { Text($0 == 0 ? "Hned" : minutes($0)) }
                }
                Picker("Při nečinnosti", selection: binding({ $0.whenIdle }) { LockOptions(isOn: $0.isOn, afterLeaving: $0.afterLeaving, whenIdle: $1) }) {
                    Text("Nikdy").tag(Int?.none)
                    ForEach(LockOptions.idleChoices, id: \.self) { Text(minutes($0)).tag(Int?.some($0)) }
                }
            }
            if let problem { Text(problem).font(.callout).foregroundStyle(.red) }
        } header: {
            Text("Zámek")
        } footer: {
            Text("Zamčená aplikace schová všechna okna a odemkneš ji \(Self.key). Připojení běží dál. Zamčená je vždy po spuštění. Je to zámek obrazovky, ne šifrování dat.")
                .frame(maxWidth: .infinity, alignment: .leading).multilineTextAlignment(.leading)
        }
        .disabled(isChanging)
    }

    private static var key: String {
        #if os(macOS)
        "Touch ID nebo heslem k účtu, hned ji zamkneš ⌃⌘L"
        #else
        "přes Face ID, Touch ID nebo kódem"
        #endif
    }

    private func minutes(_ count: Int) -> String { counted(count, "minuta", "minuty", "minut") }

    private func binding<Value>(_ value: @escaping (LockOptions) -> Value, _ changed: @escaping (LockOptions, Value) -> LockOptions) -> Binding<Value> {
        .init(get: { value(options) }, set: { change(to: changed(options, $0)) })
    }

    private func change(to next: LockOptions) {
        guard next != options, !isChanging else { return }
        (isChanging, problem) = (true, nil)
        Task {
            problem = await app.changeLock(next).advice
            isChanging = false
        }
    }
}
