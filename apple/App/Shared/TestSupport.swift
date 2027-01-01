#if DEBUG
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

    /// `REMOTEAPPS_REMOTE_HOST`: adresa, na kterou „jiné zařízení“ změní připojení, jakmile jeho relace skončí chybou nebo se připojí.
    static let remoteHost = ProcessInfo.processInfo.environment["REMOTEAPPS_REMOTE_HOST"]

    /// Kde v okně je řádek seznamu, pro zkoušku tažení na Macu.
    static var rowFrame: (ListRow) -> CGRect? = { _ in nil }
    /// Co se v seznamu začalo táhnout.
    static var draggedRow: () -> UUID? = { nil }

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
