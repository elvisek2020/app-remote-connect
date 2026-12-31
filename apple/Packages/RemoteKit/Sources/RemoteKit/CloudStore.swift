import Foundation
import Security

/// Záznamy sdílené mezi zařízeními v Klíčence na iCloudu, která je šifruje tak, že je přečtou jen zařízení uživatele.
///
/// Zápis je hned vidět v `entries` a do ostatních zařízení se dostane později, bez jakéhokoli oznámení. Jestli má uživatel
/// Klíčenku na iCloudu zapnutou, se poznat nedá: bez ní se všechno chová stejně, jen se nic nepřenese.
public struct CloudStore: Sendable {
    let items: KeychainItems

    public init(service: String = "cz.elvisek.remoteapps.sync", keychain: any KeychainBackend = SystemKeychain()) {
        items = KeychainItems(service: service, backend: keychain, isShared: true)
    }

    /// Vyhodí `KeychainError`, když Klíčenku nejde přečíst. Prázdný výsledek znamená, že v ní opravdu nic není.
    public func entries() throws -> [String: Data] {
        Dictionary(try items.list(withData: true).map { ($0.account, $0.data) }) { $1 }
    }

    public func set(_ data: Data, for key: String) throws { try items.write(.init(account: key, data: data)) }
}
