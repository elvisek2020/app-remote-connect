import RemoteKit
import SwiftUI

struct SyncView: View {
    @Environment(AppModel.self) private var app
    @Environment(\.dismiss) private var dismiss

    var body: some View {
        FormSheet(title: "Synchronizace", confirm: .init(title: "Hotovo") { dismiss() }) {
            Section {
                Toggle("Synchronizovat přes iCloud", isOn: .init(get: { app.sync.isEnabled }, set: { app.sync.setEnabled($0) }))
                if let status = SyncStatus(app.sync) { SyncStatusLabel(status: status) }
                if let newer = app.sync.newerItemsText { NewerItemsLabel(text: newer) }
                if app.sync.state == .accountChanged {
                    Button("Spojit s tímto účtem") { app.sync.confirmAccount() }
                }
            } footer: {
                Text("Připojení, složky, přístupové údaje, SSH tunely, hesla i importované SSH klíče jdou přes Klíčenku na iCloudu. Ta je šifruje tak, že je přečtou jen tvoje zařízení. Na každém z nich musí být zapnutá v nastavení iCloudu; jestli je, to aplikace nepozná.")
            }
            Section {
            } footer: {
                VStack(alignment: .leading, spacing: 8) {
                    Text("Změny z jiných zařízení dorazí za chvíli, ne hned. První přenos může trvat pár minut.")
                    Text("Klíč zařízení a schválené servery zůstanou tady. Na novém zařízení je ověříš znovu.")
                    Text("Synchronizace se zapíná na každém zařízení zvlášť. Vypnutím o nic nepřijdeš: všechno zůstane v tomhle zařízení i na ostatních. Do Windows připojení přeneseš exportem.")
                }
            }
        }
    }
}

struct SyncStatusLabel: View {
    let status: SyncStatus

    var body: some View {
        Label { Text(status.text).font(.callout) } icon: { Image(systemName: status.symbol).foregroundStyle(status.isProblem ? .orange : .green) }
    }
}

/// Položky, které uložila novější verze aplikace. Tahle je neukáže ani nepřepíše.
struct NewerItemsLabel: View {
    let text: String

    var body: some View { Label { Text(text).font(.callout) } icon: { Image(systemName: "arrow.up.circle").foregroundStyle(.orange) } }
}

/// Stav synchronizace slovy.
struct SyncStatus {
    var text: String
    var symbol: String
    var isProblem = true

    /// Nil, když je vypnutá a nic se neděje.
    init?(_ sync: SyncModel) {
        switch sync.state {
        case .unavailable:
            self.init(text: "iCloud není dostupný. Tahle aplikace nemá ke Klíčence na iCloudu oprávnění, všechno zůstává jen v tomto zařízení.", symbol: "exclamationmark.icloud")
        case .accountChanged:
            self.init(text: "Z Klíčenky na iCloudu zmizelo všechno, co v ní aplikace měla. Nejspíš se změnil účet, nebo je Klíčenka vypnutá. Synchronizace čeká, až se to vrátí; jinak spoj připojení s tímto účtem, nebo ji vypni.", symbol: "person.crop.circle.badge.exclamationmark")
        case .failed(let reason):
            self.init(text: "Synchronizace se zadrhla a zkusí to znovu. \(reason)", symbol: "exclamationmark.icloud")
        case .on:
            self.init(text: "Zapnuto", symbol: "checkmark.icloud", isProblem: false)
        case .off:
            return nil
        }
    }

    private init(text: String, symbol: String, isProblem: Bool = true) {
        self.text = text
        self.symbol = symbol
        self.isProblem = isProblem
    }
}

extension SyncModel.DeletionReach {
    /// Dovětek do otázky před smazáním. Začíná mezerou, prázdný je, když není co dodat.
    var note: String {
        switch self {
        case .thisDevice: ""
        case .untilTurnedOn: " Platí to jen tady: na iCloudu zůstane kopie, která se po zapnutí synchronizace vrátí."
        case .everywhere: " Platí to pro všechna zařízení se zapnutou synchronizací."
        case .afterConfirmation: " Na ostatních zařízeních se to stane, až se synchronizace obnoví."
        }
    }
}
