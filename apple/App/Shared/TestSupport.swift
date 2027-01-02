#if DEBUG
#if os(macOS)
import AppKit
#endif
import Foundation
import RemoteKit

/// Pro zkoušení a testy ovládání, ve vydané aplikaci není.
enum TestSupport {
    /// `REMOTEAPPS_DATA`: složka s oddělenými daty. Klíčenka je pak jen v paměti, i ta na iCloudu.
    static let dataDirectory = url("REMOTEAPPS_DATA")
    /// Volby k odděleným datům. Každá složka má na iOS svoje, aby se testy neovlivňovaly.
    static let defaults: UserDefaults? = dataDirectory.map {
        #if os(iOS)
        UserDefaults(suiteName: "cz.elvisek.remoteapps.test.\($0.lastPathComponent)")!
        #else
        _ = $0
        return UserDefaults(suiteName: "cz.elvisek.remoteapps.test")!
        #endif
    }
    /// `REMOTEAPPS_EXCHANGE`: název souboru, který v aplikaci zastoupí systémová okna pro uložení a výběr souboru.
    static let exchangeFile = ProcessInfo.processInfo.environment["REMOTEAPPS_EXCHANGE"].map { URL.temporaryDirectory.appending(path: $0) }

    /// `REMOTEAPPS_FILES`: okno Soubory místo serveru ukáže smyšlené soubory v paměti.
    static var usesExampleFiles = ProcessInfo.processInfo.environment["REMOTEAPPS_FILES"] != nil

    /// `REMOTEAPPS_REMOTE_HOST`: adresa, na kterou „jiné zařízení“ změní připojení, jakmile jeho relace skončí chybou nebo se připojí.
    static let remoteHost = ProcessInfo.processInfo.environment["REMOTEAPPS_REMOTE_HOST"]

    /// `REMOTEAPPS_SIGNATURE_DAYS`: za kolik dní má skončit podpis, který sestavení pro zkoušení nemá.
    static let signature = ProcessInfo.processInfo.environment["REMOTEAPPS_SIGNATURE_DAYS"].flatMap(Double.init).map { AppSignature(expires: .now + $0 * 24 * 3600) }

    /// Odpovídá místo dialogu, který ověřuje majitele. `REMOTEAPPS_OWNER`: odpovědi za sebou oddělené čárkou, poslední platí dál.
    /// `ano`, `ne` (zrušil to), nebo `nic` (zařízení nemá kód).
    static var owner: (() async -> OwnerCheck)? = ProcessInfo.processInfo.environment["REMOTEAPPS_OWNER"].map { text in
        var answers = text.split(separator: ",")
        return {
            let answer = answers.count > 1 ? answers.removeFirst() : answers.first
            return answer == "ano" ? .verified : answer == "nic" ? .notSetUp : .canceled
        }
    }

    #if os(macOS)
    /// Kde v okně je řádek seznamu, pro zkoušku tažení a klepání. Seznamů může být otevřených víc.
    static func rowFrame(_ row: ListRow, in window: NSWindow) -> CGRect? { rowFrames.values.lazy.compactMap { $0(row, window) }.first }
    static var rowFrames: [ObjectIdentifier: (ListRow, NSWindow) -> CGRect?] = [:]
    /// Co se v seznamu v tomhle okně začalo táhnout.
    static func draggedRow(in window: NSWindow) -> UUID? { draggedRows.values.lazy.compactMap { $0(window) }.first }
    static var draggedRows: [ObjectIdentifier: (NSWindow) -> UUID?] = [:]
    /// Zastoupí celou obrazovku, objekt je Bool. Opravdová by zakryla displej a podvržené oznámení systému rozhodí okno.
    static let fullScreen = Notification.Name("cz.elvisek.remoteapps.test.fullScreen")
    /// Kde v hlavním okně jsou záložky.
    static var tabFrames: [SessionTab: CGRect] = [:]
    #endif
    /// Kolikrát se sestavil strom. S velkým seznamem trvá dlouho, řádky si ho samy brát nesmí.
    static var treeBuilds = 0
    /// Na kolika místech je vidět upozornění na poškozené soubory.
    static var shownWarnings = 0
    /// Vybraný řádek na Macu.
    static var selectedRow: ListRow?
    /// Zastoupí otevření připojení, aby zkouška klepání nikam nevolala.
    static var open: ((ConnectionProfile) -> Void)?

    static func changeRemotely(_ app: AppModel, _ cloud: CloudStore, host: String) {
        app.sync.setEnabled(true)
        Task {
            @MainActor func ready() -> UUID? {
                app.sessions.first {
                    switch $0.value.phase {
                    case .failed, .connected: true
                    default: false
                    }
                }?.key
            }
            while ready() == nil { try? await Task.sleep(for: .milliseconds(200)) }
            try? await Task.sleep(for: .seconds(2))
            guard let id = ready(), let data = try? cloud.entries()["profile.\(id.uuidString)"],
                  var record = try? JSONSerialization.jsonObject(with: data) as? [String: Any], var item = record["item"] as? [String: Any] else { return }
            item["host"] = host
            record.merge(["item": item, "device": "jiné", "modified": Int64(Date.now.timeIntervalSince1970 * 1000)]) { $1 }
            try? cloud.set(JSONSerialization.data(withJSONObject: record), for: "profile.\(id.uuidString)")
        }
    }

    private static func url(_ name: String) -> URL? {
        ProcessInfo.processInfo.environment[name].map { URL(filePath: $0, directoryHint: .isDirectory) }
    }
}
#endif
