import Foundation

/// Co se dá otevřít v záložce nebo ve vlastním okně. Označuje ho připojení, ne relace: po obnovení i po úpravě připojení zůstává
/// na svém místě.
public enum SessionTab: Hashable, Codable, Sendable, Identifiable {
    /// Plocha nebo terminál, i rychlé připojení, které nikde uložené není.
    case session(UUID)
    /// Soubory na serveru SSH. Mají vlastní spojení, takže zavřený terminál přežijí.
    case files(UUID)
    /// Soubory Macu. Jdou přes jeho relaci, takže končí s ní.
    case macFiles(UUID)

    public var id: Self { self }

    public var connection: UUID {
        switch self {
        case .session(let id), .files(let id), .macFiles(let id): id
        }
    }
}

/// Otevřené relace a soubory: v jakém pořadí jsou v řadě záložek, která je vidět a co má vlastní okno. Spojení ani obrazovky nezná.
/// Stejná pravidla má aplikace pro Windows.
public struct SessionTabs: Equatable, Sendable {
    public enum Place: Equatable, Sendable { case tab, window }

    /// Záložky hlavního okna, zleva. Přehled mezi nimi není, je vždycky první a zavřít nejde.
    public private(set) var docked: [SessionTab] = []
    /// Co má vlastní okno, v pořadí otevření.
    public private(set) var detached: [SessionTab] = []
    /// Záložka, která je vidět. Nil je Přehled.
    public private(set) var active: SessionTab?

    public init() {}

    public var all: [SessionTab] { docked + detached }

    /// Kde je vidět. Nil, když otevřené není.
    public func place(of tab: SessionTab) -> Place? { docked.contains(tab) ? .tab : detached.contains(tab) ? .window : nil }

    /// Co ukázat po klepnutí na běžící připojení: jeho relaci, a když žádnou nemá, tak soubory.
    public func tab(of connection: UUID) -> SessionTab? {
        [.session(connection), .files(connection), .macFiles(connection)].first { place(of: $0) != nil }
    }

    /// Ukáže obsah. Už otevřený zůstane tam, kde je, i když by se nový otevíral jinam.
    /// - Returns: Kde opravdu je. Okno dopředu si musí dát volající.
    @discardableResult
    public mutating func open(_ tab: SessionTab, in place: Place = .tab) -> Place {
        let place = self.place(of: tab) ?? place
        switch place {
        case .tab:
            if !docked.contains(tab) { insert(tab) }
            active = tab
        case .window: if !detached.contains(tab) { detached.append(tab) }
        }
        return place
    }

    /// Zavře i to, co bez toho být nemůže. Místo aktivní záložky se ukáže její soused vpravo, jinak vlevo, jinak Přehled.
    /// - Returns: Všechno, co se zavřelo.
    @discardableResult
    public mutating func close(_ tab: SessionTab) -> [SessionTab] {
        var closing: Set<SessionTab> = [tab]
        if case .session(let id) = tab { closing.insert(.macFiles(id)) }
        let closed = all.filter(closing.contains)
        remove(closing)
        detached.removeAll(where: closing.contains)
        return closed
    }

    /// Přesune záložku do vlastního okna. Místo ní se ukáže soused, stejně jako po zavření.
    public mutating func detach(_ tab: SessionTab) {
        guard docked.contains(tab) else { return }
        remove([tab])
        detached.append(tab)
    }

    /// Vrátí obsah okna mezi záložky a ukáže ho.
    public mutating func attach(_ tab: SessionTab) {
        guard let index = detached.firstIndex(of: tab) else { return }
        detached.remove(at: index)
        insert(tab)
        active = tab
    }

    /// Přepne na záložku, nil je Přehled. Co v řadě není, se nevybere.
    public mutating func select(_ tab: SessionTab?) { if tab.map(docked.contains) ?? true { active = tab } }

    /// Další záložka vpravo, nebo předchozí vlevo. Chodí dokola a Přehled počítá.
    public mutating func selectNext(forward: Bool = true) {
        let row = [nil] + docked.map(Optional.some)
        guard let index = row.firstIndex(of: active) else { return }
        active = row[(index + (forward ? 1 : row.count - 1)) % row.count]
    }

    /// Přesune záložku před jinou, nil je na konec. Aktivní zůstává stejná.
    public mutating func move(_ tab: SessionTab, before next: SessionTab?) {
        guard tab != next, docked.contains(tab), next.map(docked.contains) ?? true else { return }
        docked.removeAll { $0 == tab }
        docked.insert(tab, at: next.flatMap(docked.firstIndex) ?? docked.endIndex)
    }

    /// Přesune taženou záložku tam, kde je myš.
    /// - Parameters:
    ///   - x: Kde v řadě myš je.
    ///   - centers: Středy záložek. Kdo ho nemá, není vidět a je až za ostatními.
    public mutating func drag(_ tab: SessionTab, to x: Double, centers: [SessionTab: Double]) {
        move(tab, before: docked.first { $0 != tab && centers[$0] ?? .infinity > x })
    }

    /// Relace a soubory téhož připojení jsou vedle sebe, ostatní přibývá na konec.
    private mutating func insert(_ tab: SessionTab) {
        let sibling = docked.firstIndex { $0.connection == tab.connection }
        docked.insert(tab, at: sibling.map { $0 + 1 } ?? docked.endIndex)
    }

    private mutating func remove(_ leaving: Set<SessionTab>) {
        if let active, leaving.contains(active), let index = docked.firstIndex(of: active) {
            self.active = docked[index...].first { !leaving.contains($0) } ?? docked[..<index].last { !leaving.contains($0) }
        }
        docked.removeAll(where: leaving.contains)
    }
}

/// Stav připojení, jak ho ukáže záložka, strom a přehled.
public enum TabStatus: Hashable, Sendable {
    case idle, connecting, connected
    /// Spojení spadlo a obnovuje se.
    case reconnecting
    case failed, ended
    /// Čeká na uživatele: heslo, klíč serveru, upozornění, nebo co s existujícím souborem. Skrytá záložka na to musí upozornit.
    case asking
}

extension RemoteConnection {
    public var status: TabStatus {
        if pendingPrompt != nil || notice != nil || (self as? FilesModel)?.transfers.conflict != nil { return .asking }
        return switch phase {
        case .idle: .idle
        case .connecting: .connecting
        case .connected: .connected
        case .reconnecting: .reconnecting
        case .failed: .failed
        case .ended: .ended
        }
    }
}
