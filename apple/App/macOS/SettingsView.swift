import SwiftUI

/// Nastavení (⌘,).
struct SettingsView: View {
    let updates: UpdateController
    @AppStorage(UpdateController.Key.isAutomatic, store: UpdateController.defaults) private var isAutomatic = true

    var body: some View {
        Form {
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
        .frame(width: 440)
        .fixedSize()
    }
}
