import Foundation
import Observation

/// Jak ověření majitele dopadlo. Odemkne jen `verified`.
public enum OwnerCheck: Hashable, Sendable {
    case verified, canceled
    /// Zařízení nemá kód ani heslo, takže není čím ověřovat.
    case notSetUp
    /// Zrovna běží jiné ověření.
    case busy
    case failed(String)
}

/// Proč se aplikace na majitele ptá.
public enum OwnerReason: Sendable { case unlock, turnOn, turnOff, change, export }

/// Volby zámku. Platí jen v tomto zařízení, nepřenáší se to. Časy jsou v minutách.
public struct LockOptions: Hashable, Sendable {
    public static let leavingChoices = [0, 1, 5, 15], idleChoices = [5, 15, 30]
    public static let standardLeaving = 1

    public let isOn: Bool
    /// Jak dlouho smí být aplikace na pozadí; nula zamkne hned.
    public let afterLeaving: Int
    /// Jak dlouho se smí nic nedít, nil nehlídá.
    public let whenIdle: Int?

    /// Čas, který aplikace nenabízí, nahradí výchozí, aby se zámek nedal nastavit na nikdy.
    public init(isOn: Bool = false, afterLeaving: Int = standardLeaving, whenIdle: Int? = nil) {
        self.isOn = isOn
        self.afterLeaving = Self.leavingChoices.contains(afterLeaving) ? afterLeaving : Self.standardLeaving
        self.whenIdle = whenIdle.flatMap { Self.idleChoices.contains($0) ? $0 : nil }
    }

    private enum Key { static let isOn = "locksApp", afterLeaving = "lockAfterLeaving", whenIdle = "lockWhenIdle" }

    public init(_ defaults: UserDefaults) {
        self.init(
            isOn: defaults.bool(forKey: Key.isOn), afterLeaving: defaults.object(forKey: Key.afterLeaving) as? Int ?? Self.standardLeaving,
            whenIdle: defaults.object(forKey: Key.whenIdle) as? Int
        )
    }

    public func save(to defaults: UserDefaults) {
        defaults.set(isOn, forKey: Key.isOn)
        defaults.set(afterLeaving, forKey: Key.afterLeaving)
        defaults.set(whenIdle, forKey: Key.whenIdle)
    }

    /// Změna, kterou by cizí člověk u odemčené aplikace mohl zámek oslabit. Zapnutí ji chce taky: kdo se neumí ověřit, by se už
    /// nedostal dovnitř.
    func needsOwner(toBecome next: LockOptions) -> Bool {
        if isOn != next.isOn { return true }
        return isOn && (next.afterLeaving > afterLeaving || whenIdle.map { (next.whenIdle ?? .max) > $0 } == true)
    }
}

/// Zámek aplikace: kdy se zamkne a co ji odemkne. Skrývá jen obrazovku, data nešifruje.
@MainActor
@Observable
public final class AppLock {
    /// Po ověření se dialog systému zavírá o chvíli později, než přijde výsledek; do té doby je aplikace ještě na pozadí.
    static let grace = Duration.seconds(3)

    public private(set) var options: LockOptions
    /// Po spuštění je zamčeno vždy.
    public private(set) var isLocked: Bool
    /// Běží ověření, které vyvolala aplikace. Jeho dialog ji sám odsune z popředí a to odchod není.
    public private(set) var isVerifying = false
    /// Uživatel se do zamčené aplikace vrátil, takže se má ověření nabídnout samo. Kdo ji zamkl sám, zrovna odchází.
    public private(set) var asksToUnlock: Bool
    /// Jak dopadl poslední pokus o odemčení.
    public private(set) var lastUnlock: OwnerCheck?

    /// Zamklo se, nebo odemklo.
    @ObservationIgnored public var onChange: ((_ isLocked: Bool) -> Void)?

    @ObservationIgnored private let verify: @MainActor (OwnerReason) async -> OwnerCheck
    /// Hodiny, které jdou jen dopředu a běží i ve spánku.
    @ObservationIgnored private let now: () -> ContinuousClock.Instant
    @ObservationIgnored private var isPresent = true
    /// Od kdy je aplikace na pozadí a jak dlouho to ještě nemusí být odchod.
    @ObservationIgnored private var absence: (since: ContinuousClock.Instant, shortest: Duration)?
    /// Ověření obličejem systém jako vstup nepočítá, takže nečinnost začíná nejdřív tady.
    @ObservationIgnored private var usedAt: ContinuousClock.Instant
    @ObservationIgnored private var unlocking: Task<OwnerCheck, Never>?
    @ObservationIgnored private var waiting: [CheckedContinuation<Void, Never>] = []

    /// - Parameter verify: Zeptá se uživatele, že je to on.
    public init(
        options: LockOptions, now: @escaping () -> ContinuousClock.Instant = { .now }, verify: @escaping @MainActor (OwnerReason) async -> OwnerCheck
    ) {
        self.options = options
        self.now = now
        self.verify = verify
        (isLocked, asksToUnlock) = (options.isOn, options.isOn)
        usedAt = now()
    }

    // MARK: - Zamknutí

    /// Zamkne hned. Bez zapnutého zámku nedělá nic, nebylo by jak odemknout.
    public func lock() {
        guard options.isOn, !isLocked else { return }
        (isLocked, asksToUnlock, lastUnlock) = (true, false, nil)
        onChange?(true)
    }

    /// Uživatel do aplikace přišel, nebo z ní odešel.
    public func setPresent(_ isPresent: Bool) {
        guard self.isPresent != isPresent else { return }
        self.isPresent = isPresent
        guard isPresent else {
            absence = (now(), .zero)
            return lockAfterLeaving()
        }
        // Po probuzení může návrat předběhnout pravidelnou kontrolu.
        check()
        // Zavřený dialog ověření vrátí aplikaci do popředí a znovu se ptát nesmí.
        if isLocked, !isVerifying, let absence, now() - absence.since >= absence.shortest { asksToUnlock = true }
        absence = nil
    }

    /// Uživatel na aplikaci sáhl.
    public func noteUse() { usedAt = now() }

    /// Pravidelná kontrola.
    /// - Parameter idle: Jak dlouho uživatel podle systému nesáhl na klávesnici ani myš. Nil, když to systém neříká.
    public func check(idle: Duration? = nil) {
        lockAfterLeaving()
        let unused = now() - usedAt
        if let limit = options.whenIdle, min(idle ?? unused, unused) >= .seconds(limit * 60) { lock() }
    }

    private func lockAfterLeaving() {
        guard !isVerifying, let absence else { return }
        if now() - absence.since >= max(.seconds(options.afterLeaving * 60), absence.shortest) { lock() }
    }

    // MARK: - Ověření

    /// Odemkne, když se majitel ověří. Kdo přijde během ověřování, počká na stejný výsledek.
    @discardableResult
    public func unlock() async -> OwnerCheck {
        guard isLocked else { return .verified }
        if let unlocking { return await unlocking.value }
        asksToUnlock = false
        let attempt = Task {
            lastUnlock = nil
            let result = await ask(.unlock)
            unlocking = nil
            lastUnlock = result
            if result == .verified, isLocked {
                isLocked = false
                onChange?(false)
                for continuation in waiting { continuation.resume() }
                waiting = []
            }
            return result
        }
        unlocking = attempt
        return await attempt.value
    }

    /// Změní volby. Zapnutí, vypnutí a delší časy chtějí ověření majitele; bez něj platí dál ty staré.
    public func change(to next: LockOptions) async -> OwnerCheck {
        if isLocked { return .canceled }
        if options.needsOwner(toBecome: next) {
            let result = await confirm(!options.isOn ? .turnOn : next.isOn ? .change : .turnOff)
            guard result == .verified else { return result }
        }
        options = next
        noteUse()
        return .verified
    }

    /// Ověří majitele kvůli něčemu jinému než odemčení. Když se mezitím zamklo, nepovolí to.
    public func confirm(_ reason: OwnerReason) async -> OwnerCheck {
        if isLocked { return .canceled }
        let result = await ask(reason)
        return isLocked ? .canceled : result
    }

    /// Počká, až bude odemčeno.
    public func untilUnlocked() async {
        while isLocked { await withCheckedContinuation { waiting.append($0) } }
    }

    private func ask(_ reason: OwnerReason) async -> OwnerCheck {
        if isVerifying { return .busy }
        isVerifying = true
        defer {
            isVerifying = false
            if !isPresent { absence = (now(), Self.grace) }
        }
        let result = await verify(reason)
        if result == .verified { noteUse() }
        return result
    }
}
