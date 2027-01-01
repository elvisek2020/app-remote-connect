import Foundation
import Testing
@testable import RemoteKit

@MainActor
struct AppLockTests {
    /// Hodiny a uživatel, které řídí test.
    @MainActor
    final class World {
        var now = ContinuousClock.now
        var reasons: [OwnerReason] = []
        var answer: () async -> OwnerCheck = { .verified }

        func lock(_ options: LockOptions) -> AppLock {
            AppLock(options: options, now: { self.now }) { reason in
                self.reasons.append(reason)
                return await self.answer()
            }
        }

        func unlocked(leaving: Int = 1, idle: Int? = nil) async -> AppLock {
            let lock = lock(LockOptions(isOn: true, afterLeaving: leaving, whenIdle: idle))
            #expect(await lock.unlock() == .verified)
            reasons = []
            return lock
        }
    }

    /// Odpověď, na kterou ověření čeká.
    @MainActor
    final class Dialog {
        private var continuation: CheckedContinuation<OwnerCheck, Never>?
        var isShown: Bool { continuation != nil }

        func show() async -> OwnerCheck { await withCheckedContinuation { continuation = $0 } }
        func answer(_ result: OwnerCheck) {
            continuation?.resume(returning: result)
            continuation = nil
        }
        func waitUntilShown() async { while !isShown { await Task.yield() } }
    }

    let world = World()

    @Test func startsLockedOnlyWhenTurnedOn() {
        let on = world.lock(LockOptions(isOn: true))
        #expect(on.isLocked && on.asksToUnlock)
        let off = world.lock(LockOptions())
        #expect(!off.isLocked && !off.asksToUnlock)
        // Bez zapnutého zámku by nebylo jak odemknout.
        off.lock()
        off.setPresent(false)
        world.now += .seconds(100_000)
        off.check(idle: .seconds(100_000))
        off.setPresent(true)
        #expect(!off.isLocked && !off.asksToUnlock)
    }

    @Test(arguments: [OwnerCheck.canceled, .notSetUp, .busy, .failed("porucha")])
    func onlyAVerifiedOwnerUnlocks(_ result: OwnerCheck) async {
        let lock = world.lock(LockOptions(isOn: true))
        var changes: [Bool] = []
        lock.onChange = { changes.append($0) }
        world.answer = { result }
        #expect(await lock.unlock() == result)
        #expect(lock.isLocked && lock.lastUnlock == result && changes.isEmpty)
        world.answer = { .verified }
        #expect(await lock.unlock() == .verified)
        #expect(!lock.isLocked && changes == [false])
        lock.lock()
        #expect(lock.isLocked && lock.lastUnlock == nil && changes == [false, true])
    }

    @Test func locksSomeTimeAfterLeaving() async {
        let lock = await world.unlocked()
        lock.setPresent(false)
        world.now += .seconds(59)
        lock.check()
        #expect(!lock.isLocked)
        lock.setPresent(true)
        world.now += .seconds(600)
        lock.check()
        #expect(!lock.isLocked)
        lock.setPresent(false)
        world.now += .seconds(60)
        lock.check()
        #expect(lock.isLocked)
    }

    @Test func locksAtOnceWhenAskedTo() async {
        let lock = await world.unlocked(leaving: 0)
        lock.setPresent(false)
        #expect(lock.isLocked && !lock.asksToUnlock)
    }

    /// iPhone aplikaci na pozadí zastaví, takže kontrola neběžela a rozhoduje až návrat.
    @Test func returningTooLateLocksAndAsks() async {
        let lock = await world.unlocked()
        lock.setPresent(false)
        world.now += .seconds(3600)
        lock.setPresent(true)
        #expect(lock.isLocked && lock.asksToUnlock)
    }

    @Test func locksWhenIdle() async {
        let lock = await world.unlocked(idle: 5)
        world.now += .seconds(299)
        lock.check(idle: .seconds(299))
        lock.check()
        #expect(!lock.isLocked)
        world.now += .seconds(1)
        lock.check(idle: .seconds(10))
        #expect(!lock.isLocked)
        lock.noteUse()
        world.now += .seconds(299)
        lock.check()
        #expect(!lock.isLocked)
        world.now += .seconds(1)
        lock.check()
        #expect(lock.isLocked)
    }

    @Test func idlenessIsNotWatchedByDefault() async {
        let lock = await world.unlocked()
        world.now += .seconds(100_000)
        lock.check(idle: .seconds(100_000))
        #expect(!lock.isLocked)
    }

    /// Ověření obličejem není vstup z klávesnice, takže systém dál hlásí dlouhou nečinnost.
    @Test func unlockingCountsAsUse() async {
        let lock = world.lock(LockOptions(isOn: true, whenIdle: 5))
        world.now += .seconds(3600)
        await lock.unlock()
        lock.check(idle: .seconds(3600))
        #expect(!lock.isLocked)
    }

    /// Kdo aplikaci zamkl sám, zrovna odchází. Ptát se má až po návratu, a po zrušení dialogu už ne.
    @Test func asksByItselfOnlyAfterComingBack() async {
        let lock = await world.unlocked()
        lock.lock()
        #expect(!lock.asksToUnlock)
        lock.setPresent(false)
        world.now += .seconds(1)
        lock.setPresent(true)
        #expect(lock.asksToUnlock)

        let dialog = Dialog()
        world.answer = { await dialog.show() }
        async let result = lock.unlock()
        await dialog.waitUntilShown()
        #expect(!lock.asksToUnlock && lock.isVerifying)
        lock.setPresent(false)
        dialog.answer(.canceled)
        #expect(await result == .canceled)
        world.now += .seconds(1)
        lock.setPresent(true)
        #expect(lock.isLocked && !lock.asksToUnlock)
    }

    /// Dialog ověření aplikaci odsune z popředí a fokus vrátí až chvíli po výsledku.
    @Test func verifyingIsNotLeaving() async {
        let lock = world.lock(LockOptions(isOn: true, afterLeaving: 0)), dialog = Dialog()
        world.answer = { await dialog.show() }
        async let result = lock.unlock()
        await dialog.waitUntilShown()
        lock.setPresent(false)
        world.now += .seconds(30)
        lock.check()
        dialog.answer(.verified)
        #expect(await result == .verified)
        world.now += .seconds(1)
        lock.check()
        #expect(!lock.isLocked)
        lock.setPresent(true)
        world.now += .seconds(60)
        lock.check()
        #expect(!lock.isLocked)
    }

    @Test func locksWhenTheUserDoesNotReturnAfterVerifying() async {
        let lock = world.lock(LockOptions(isOn: true, afterLeaving: 0)), dialog = Dialog()
        world.answer = { await dialog.show() }
        async let result = lock.unlock()
        await dialog.waitUntilShown()
        lock.setPresent(false)
        dialog.answer(.verified)
        _ = await result
        world.now += AppLock.grace
        lock.check()
        #expect(lock.isLocked)
    }

    /// Nabídka v liště a návrat do aplikace se můžou zeptat zároveň, dialog má být jeden.
    @Test func everyoneWaitsForTheSameAnswer() async {
        let lock = world.lock(LockOptions(isOn: true)), dialog = Dialog()
        world.answer = { await dialog.show() }
        async let first = lock.unlock()
        await dialog.waitUntilShown()
        async let second = lock.unlock()
        for _ in 0..<20 { await Task.yield() }
        dialog.answer(.verified)
        let results = await [first, second]
        #expect(results == [.verified, .verified] && world.reasons == [.unlock])
    }

    @Test func otherWorkWaitsUntilUnlocked() async {
        let lock = world.lock(LockOptions(isOn: true))
        var isDone = false
        let work = Task {
            await lock.untilUnlocked()
            isDone = true
        }
        for _ in 0..<20 { await Task.yield() }
        #expect(!isDone)
        await lock.unlock()
        await work.value
        #expect(isDone)
        // Odemčené aplikace se nečeká.
        await lock.untilUnlocked()
    }

    @Test(arguments: [
        // Zapnutí a vypnutí.
        (LockOptions(), LockOptions(isOn: true), OwnerReason.turnOn),
        (LockOptions(isOn: true), LockOptions(), .turnOff),
        // Delší časy.
        (LockOptions(isOn: true, afterLeaving: 0), LockOptions(isOn: true, afterLeaving: 1), .change),
        (LockOptions(isOn: true, whenIdle: 5), LockOptions(isOn: true, whenIdle: 15), .change),
        (LockOptions(isOn: true, whenIdle: 30), LockOptions(isOn: true), .change),
        // Přísnější zámek a volby vypnutého.
        (LockOptions(isOn: true, afterLeaving: 15), LockOptions(isOn: true, afterLeaving: 0), nil),
        (LockOptions(isOn: true), LockOptions(isOn: true, whenIdle: 30), nil),
        (LockOptions(isOn: true, whenIdle: 15), LockOptions(isOn: true, whenIdle: 5), nil),
        (LockOptions(afterLeaving: 0, whenIdle: 5), LockOptions(afterLeaving: 15), nil),
    ] as [(LockOptions, LockOptions, OwnerReason?)])
    func weakeningTheLockNeedsTheOwner(_ before: LockOptions, _ next: LockOptions, _ reason: OwnerReason?) async {
        let lock = world.lock(before)
        await lock.unlock()
        world.reasons = []
        world.answer = { .notSetUp }
        #expect(await lock.change(to: next) == (reason == nil ? .verified : .notSetUp))
        #expect(world.reasons == [reason].compactMap(\.self))
        #expect(lock.options == (reason == nil ? next : before))
        world.answer = { .verified }
        _ = await lock.change(to: next)
        #expect(lock.options == next && !lock.isLocked)
    }

    @Test func aLockedApplicationAllowsNothing() async {
        let lock = world.lock(LockOptions(isOn: true))
        #expect(await lock.change(to: LockOptions()) == .canceled)
        #expect(await lock.confirm(.export) == .canceled)
        #expect(world.reasons.isEmpty && lock.options.isOn)
    }

    /// Kdo nechá dialog otevřený a odejde, toho zamkne nečinnost a rozdělaná změna i export se zahodí.
    @Test func lockingDuringVerificationDropsTheRest() async {
        let lock = await world.unlocked(idle: 5), dialog = Dialog()
        world.answer = { await dialog.show() }
        async let change = lock.change(to: LockOptions())
        await dialog.waitUntilShown()
        world.now += .seconds(300)
        lock.check()
        #expect(lock.isLocked)
        dialog.answer(.verified)
        #expect(await change == .canceled)
        #expect(lock.isLocked && lock.options.isOn)
    }

    @Test func optionsSurviveInThePreferences() throws {
        let name = "cz.elvisek.remoteapps.test.\(UUID().uuidString)"
        let defaults = try #require(UserDefaults(suiteName: name))
        defer { defaults.removePersistentDomain(forName: name) }
        #expect(LockOptions(defaults) == LockOptions(isOn: false, afterLeaving: 1, whenIdle: nil))
        for options in [LockOptions(isOn: true, afterLeaving: 0, whenIdle: 15), LockOptions(isOn: true, afterLeaving: 15)] {
            options.save(to: defaults)
            #expect(LockOptions(defaults) == options)
        }
        // Čas, který aplikace nenabízí, by zámek nechal vypnutý navždy.
        defaults.set(1_000_000, forKey: "lockAfterLeaving")
        defaults.set(-5, forKey: "lockWhenIdle")
        #expect(LockOptions(defaults) == LockOptions(isOn: true, afterLeaving: 1, whenIdle: nil))
    }
}
