import Foundation
import Observation
import Synchronization

/// Fronta přenosů. Přenáší se po jednom souboru, aby pomalá linka nedělila místo mezi půlky.
@MainActor
@Observable
public final class Transfers {
    public enum Direction: Hashable, Sendable { case upload, download }

    public struct Item: Identifiable, Sendable {
        public enum State: Hashable, Sendable {
            case waiting, running, finished, canceled
            case failed(String)
        }

        public let id: Int
        public let direction: Direction
        /// Jméno k zobrazení.
        public let name: String
        public fileprivate(set) var state = State.waiting
        /// Uživatel ho zrušil, ale ještě se uklízí.
        public fileprivate(set) var isCanceling = false
        public fileprivate(set) var done: UInt64 = 0
        public fileprivate(set) var total: UInt64?
        /// Co po nedokončeném přenosu zůstalo na druhé straně.
        public fileprivate(set) var warning: String?
        /// Jméno, pod kterým druhá strana soubor uložila, když je jiné.
        public fileprivate(set) var savedName: String?
        /// Nepovedený přenos jde zkusit znovu.
        public let canRetry: Bool
        /// Kam vede, aby do stejného místa nešly dva najednou.
        let target: String
        fileprivate let work: Work
        /// Kolikrát se při něm přerušilo spojení.
        fileprivate var losses = 0

        public var isActive: Bool { state == .waiting || state == .running }
        public var fraction: Double? { total.flatMap { $0 > 0 ? min(1, Double(done) / Double($0)) : nil } }
    }

    /// Otázka, co se souborem, který už v cíli je.
    public struct Conflict: Identifiable, Sendable {
        public let id: Int
        public let name: String
        /// Složku ani soubor, který se tam zrovna přenáší, přepsat nejde.
        public let canReplace: Bool
        /// Za ním čekají další vybrané soubory.
        public let hasMore: Bool
    }

    public enum ConflictAnswer: Hashable, Sendable { case replace, keepBoth, skip }

    /// Přenos skončil, ale na druhé straně po něm něco zůstalo a uživatel o tom má vědět.
    struct Remnant: Error {
        var reason: any Error
        var warning: String
        /// Po výpadku spojení se smí sám zopakovat.
        var canRepeat = true
    }

    typealias Work = @Sendable (@escaping FileCopy.Progress) async throws -> Void

    /// Po kolikátém přerušení spojení se přenos vzdá. Mohl by ho sám způsobovat.
    static let mostLosses = 3
    static let questionGap = Duration.milliseconds(700)

    public private(set) var items: [Item] = []
    public private(set) var conflict: Conflict?
    public var isActive: Bool { items.contains(where: \.isActive) }

    /// Přenos skončil, ať jakkoli.
    @ObservationIgnored var onFinish: ((Item) -> Void)?
    /// Při přenosu se přerušilo spojení. Fronta počká na `resume()`.
    @ObservationIgnored var onConnectionLoss: (() -> Void)?

    @ObservationIgnored private var counter = 0
    @ObservationIgnored private var running: (id: Int, work: Task<Void, any Error>)?
    @ObservationIgnored private var isPaused = false
    @ObservationIgnored private var isClosed = false
    @ObservationIgnored private var batches: Task<Void, Never>?
    /// Kdy uživatel odpověděl na předchozí otázku.
    @ObservationIgnored private var answeredAt: ContinuousClock.Instant?
    @ObservationIgnored private var question: CheckedContinuation<(ConflictAnswer, forAll: Bool), Never>?
    @ObservationIgnored private var waiting: [Int: [CheckedContinuation<Item.State, Never>]] = [:]

    public init() {}

    // MARK: - Fronta

    @discardableResult
    func add(_ direction: Direction, name: String, target: String, total: UInt64?, canRetry: Bool = true, work: @escaping Work) -> Int {
        counter += 1
        var item = Item(id: counter, direction: direction, name: FileNames.shown(name), canRetry: canRetry, target: target, work: work)
        item.total = total
        if isClosed { item.state = .canceled }
        items.append(item)
        startNext()
        return item.id
    }

    public func cancel(_ id: Int) {
        guard let index = items.firstIndex(where: { $0.id == id }) else { return }
        switch items[index].state {
        case .waiting: finish(index, .canceled)
        case .running:
            items[index].isCanceling = true
            running?.work.cancel()
        case .finished, .canceled, .failed: break
        }
    }

    public func cancelAll() {
        for item in items where item.isActive { cancel(item.id) }
    }

    public func retry(_ id: Int) {
        guard let index = items.firstIndex(where: { $0.id == id }), items[index].canRetry, !isClosed else { return }
        switch items[index].state {
        case .canceled, .failed:
            (items[index].state, items[index].losses, items[index].done) = (.waiting, 0, 0)
            startNext()
        case .waiting, .running, .finished: break
        }
    }

    /// Druhá strana běžící přenos uložila pod jiným jménem.
    func saved(as name: String, target: String) {
        if let index = items.firstIndex(where: { $0.target == target && $0.state == .running }) { items[index].savedName = FileNames.shown(name) }
    }

    /// Odstraní z přehledu, co už skončilo.
    public func clear() { items.removeAll { !$0.isActive } }

    /// Bez spojení nemá další přenos smysl zkoušet.
    func pause() { isPaused = true }

    func resume() {
        (isPaused, isClosed) = (false, false)
        startNext()
    }

    /// Zruší všechno a dá rozdělanému přenosu chvíli na úklid. Do dalšího `resume()` už fronta nic nepřijme.
    func close(within limit: Duration = .seconds(3)) async {
        isClosed = true
        answer(.skip, forAll: true)
        cancelAll()
        let deadline = ContinuousClock.now + limit
        while running != nil, ContinuousClock.now < deadline { try? await Task.sleep(for: .milliseconds(20)) }
    }

    /// Počká, jak přenos skončí.
    func outcome(of id: Int) async -> Item.State {
        guard let item = items.first(where: { $0.id == id }) else { return .canceled }
        if !item.isActive { return item.state }
        return await withCheckedContinuation { waiting[id, default: []].append($0) }
    }

    private func startNext() {
        guard running == nil, !isPaused, !isClosed, let index = items.firstIndex(where: { $0.state == .waiting }) else { return }
        items[index].state = .running
        items[index].done = 0
        let item = items[index], latest = Latest()
        let work = Task { try await item.work { latest.set($0, $1) } }
        running = (item.id, work)
        Task {
            // Server hlásí postup častěji, než má smysl překreslovat.
            let ticker = Task {
                while !Task.isCancelled {
                    try? await Task.sleep(for: .milliseconds(150))
                    show(latest, of: item.id)
                }
            }
            let result = await work.result
            ticker.cancel()
            show(latest, of: item.id)
            ended(item.id, result)
        }
    }

    private func show(_ latest: Latest, of id: Int) {
        guard let (done, total) = latest.value, let index = items.firstIndex(where: { $0.id == id }), items[index].state == .running else { return }
        if items[index].done != done { items[index].done = done }
        if items[index].total != total { items[index].total = total }
    }

    private func ended(_ id: Int, _ result: Result<Void, any Error>) {
        running = nil
        defer { startNext() }
        guard let index = items.firstIndex(where: { $0.id == id }) else { return }
        switch result {
        case .success:
            items[index].warning = nil
            finish(index, .finished)
        case .failure(let failure):
            let remnant = failure as? Remnant, error = remnant?.reason ?? failure
            let problem = FileError(local: error)
            // Po výpadku platí i to, co zůstalo po předchozím pokusu.
            if remnant != nil || problem != .connectionLost { items[index].warning = remnant?.warning }
            if items[index].isCanceling || error is CancellationError { return finish(index, .canceled) }
            guard problem == .connectionLost else { return finish(index, .failed(problem.errorDescription ?? "")) }
            pause()
            items[index].losses += 1
            if items[index].losses < Self.mostLosses, remnant?.canRepeat != false { items[index].state = .waiting } else { finish(index, .failed(problem.errorDescription ?? "")) }
            onConnectionLoss?()
        }
    }

    private func finish(_ index: Int, _ state: Item.State) {
        items[index].state = state
        items[index].isCanceling = false
        let item = items[index]
        for continuation in waiting.removeValue(forKey: item.id) ?? [] { continuation.resume(returning: state) }
        onFinish?(item)
    }

    private final class Latest: Sendable {
        private let state = Mutex<(UInt64, UInt64?)?>(nil)
        var value: (UInt64, UInt64?)? { state.withLock { $0 } }
        func set(_ done: UInt64, _ total: UInt64?) { state.withLock { $0 = (done, total) } }
    }

    // MARK: - Stejná jména

    /// Soubory vybrané najednou. Odpověď „pro všechny“ platí jen pro ně.
    final class Batch {
        fileprivate var answer: ConflictAnswer?
        var remaining: Int
        init(_ count: Int) { remaining = count }
    }

    /// Co v cíli stejného jména je.
    enum Occupant { case file, folder }

    struct Destination: Hashable {
        var name: String
        var replaces: Bool
    }

    /// Zařadí přípravu vybraných souborů. Výběry se připravují po sobě, aby se na obrazovce nepotkaly dvě otázky.
    func prepare(_ work: @escaping @MainActor () async -> Void) {
        let previous = batches
        batches = Task {
            await previous?.value
            if !isClosed { await work() }
        }
    }

    /// Počká, až budou všechny výběry ve frontě.
    func untilPrepared() async { await batches?.value }

    /// Jméno, pod kterým se má soubor uložit. Nil, když ho uživatel přeskočil.
    ///
    /// - Parameters:
    ///   - target: Úplný cíl pro dané jméno, stejný text pro stejné místo.
    ///   - occupant: Co v cíli pod daným jménem už je.
    func destination(
        for name: String, in batch: Batch, target: (String) -> String, occupant: (String) async throws -> Occupant?
    ) async throws -> Destination? {
        func find(_ name: String) async throws -> (isFile: Bool, isTaken: Bool) {
            let place = target(name)
            if items.contains(where: { $0.isActive && $0.target == place }) { return (false, true) }
            let found = try await occupant(name)
            return (found == .file, found != nil)
        }
        let found = try await find(name)
        guard found.isTaken else { return Destination(name: name, replaces: false) }
        var answer = batch.answer ?? .replace
        if batch.answer == nil || (answer == .replace && !found.isFile) { answer = await ask(name, canReplace: found.isFile, batch) }
        switch answer {
        case .skip: return nil
        case .replace: return found.isFile ? Destination(name: name, replaces: true) : nil
        case .keepBoth:
            for number in 2...9999 {
                let free = FileNames.numbered(name, number)
                if try await !find(free).isTaken { return Destination(name: free, replaces: false) }
            }
            throw FileError.exists(FileNames.shown(name))
        }
    }

    private func ask(_ name: String, canReplace: Bool, _ batch: Batch) async -> ConflictAnswer {
        // Otázka ukázaná, dokud předchozí ještě mizí, by se neobjevila a fronta by na odpověď čekala navždy.
        if let answeredAt { try? await Task.sleep(until: answeredAt + Self.questionGap) }
        guard !isClosed else { return .skip }
        counter += 1
        conflict = Conflict(id: counter, name: FileNames.shown(name), canReplace: canReplace, hasMore: batch.remaining > 0)
        let (answer, forAll) = await withCheckedContinuation { question = $0 }
        if forAll { batch.answer = answer }
        return answer
    }

    /// Odpověď uživatele na `conflict`.
    public func answer(_ answer: ConflictAnswer, forAll: Bool = false) {
        guard let question else { return }
        (self.question, conflict, answeredAt) = (nil, nil, .now)
        question.resume(returning: (answer, forAll))
    }
}
