import Foundation
import Synchronization
import Testing
@testable import RemoteKit

@MainActor
struct TransfersTests {
    private let transfers = Transfers()

    private func wait(_ what: String, until condition: () -> Bool) async {
        for _ in 0..<1000 {
            if condition() { return }
            try? await Task.sleep(for: .milliseconds(5))
        }
        Issue.record("nedočkal jsem se: \(what)")
    }

    private func state(_ id: Int) -> Transfers.Item.State? { transfers.items.first { $0.id == id }?.state }

    @discardableResult
    private func add(_ name: String, _ work: @escaping Transfers.Work = { _ in }) -> Int {
        transfers.add(.upload, name: name, target: "/" + name, total: nil, work: work)
    }

    /// Čeká, dokud ho někdo nezruší.
    private static let endless: Transfers.Work = { _ in try await Task.sleep(for: .seconds(60)) }

    @Test func filesGoOneAfterAnother() async {
        let log = Mutex<[String]>([])
        func logged(_ name: String) -> Transfers.Work {
            { progress in
                log.withLock { $0.append("začátek \(name)") }
                progress(5, 10)
                try await Task.sleep(for: .milliseconds(20))
                progress(10, 10)
                log.withLock { $0.append("konec \(name)") }
            }
        }
        let last = [add("a", logged("a")), add("b", logged("b"))][1]
        #expect(await transfers.outcome(of: last) == .finished)
        #expect(log.withLock { $0 } == ["začátek a", "konec a", "začátek b", "konec b"])
        #expect(transfers.items.allSatisfy { $0.state == .finished && $0.done == 10 && $0.fraction == 1 } && !transfers.isActive)
        transfers.clear()
        #expect(transfers.items.isEmpty)
    }

    @Test func cancelingStopsTheRunningAndTheWaiting() async {
        let first = add("a", Self.endless), second = add("b"), third = add("c")
        await wait("začátek") { state(first) == .running }
        transfers.cancel(second)
        #expect(state(second) == .canceled)
        transfers.cancel(first)
        #expect(await transfers.outcome(of: third) == .finished)
        #expect(state(first) == .canceled)
        transfers.retry(second)
        #expect(await transfers.outcome(of: second) == .finished)
    }

    @Test func aFailureDoesNotStopTheRest() async {
        let attempts = Mutex(0)
        let broken = add("a") { _ in if attempts.withLock({ $0 += 1; return $0 }) == 1 { throw FileError.notAllowed } }
        let next = add("b")
        #expect(await transfers.outcome(of: next) == .finished)
        #expect(state(broken) == .failed(FileError.notAllowed.errorDescription!))
        transfers.retry(broken)
        #expect(await transfers.outcome(of: broken) == .finished)
    }

    /// Po přerušení čeká celá fronta, aby zbytek neselhal taky. Přenos, který spojení shodí pokaždé, se vzdá.
    @Test func aLostConnectionPausesTheQueue() async {
        var losses = 0
        transfers.onConnectionLoss = { losses += 1 }
        let attempts = Mutex(0)
        let bad = add("a") { _ in
            attempts.withLock { $0 += 1 }
            throw FileError.connectionLost
        }
        let good = add("b")
        await wait("první přerušení") { losses == 1 }
        #expect(state(bad) == .waiting && state(good) == .waiting)
        try? await Task.sleep(for: .milliseconds(50))
        #expect(attempts.withLock { $0 } == 1)
        for count in 2...Transfers.mostLosses {
            transfers.resume()
            await wait("další přerušení") { losses == count }
        }
        #expect(state(bad) == .failed(FileError.connectionLost.errorDescription!))
        transfers.resume()
        #expect(await transfers.outcome(of: good) == .finished)
    }

    /// Co po přerušeném pokusu zůstalo na serveru, uživatel vidí, dokud se přenos nepovede.
    @Test func aRemnantIsShownUntilTheTransferSucceeds() async {
        let attempts = Mutex(0)
        let id = add("a") { _ in
            switch attempts.withLock({ $0 += 1; return $0 }) {
            case 1: throw Transfers.Remnant(reason: FileError.connectionLost, warning: "zbytek")
            case 2: throw FileError.connectionLost
            default: break
            }
        }
        for count in 1...2 {
            await wait("přerušení") { attempts.withLock { $0 } == count && state(id) == .waiting }
            #expect(transfers.items[0].warning == "zbytek")
            transfers.resume()
        }
        #expect(await transfers.outcome(of: id) == .finished)
        #expect(transfers.items[0].warning == nil)
    }

    @Test func closingWaitsForTheCleanUp() async {
        let isClean = Mutex(false)
        let running = add("a") { _ in
            do { try await Task.sleep(for: .seconds(60)) } catch {
                await Task { try? await Task.sleep(for: .milliseconds(50)) }.value
                isClean.withLock { $0 = true }
                throw error
            }
        }
        let waiting = add("b")
        await wait("začátek") { state(running) == .running }
        // Výchozí mez je na zahlceném počítači krátká.
        await transfers.close(within: .seconds(60))
        #expect(isClean.withLock { $0 } && state(running) == .canceled && state(waiting) == .canceled)
        #expect(state(add("c")) == .canceled)
    }

    // MARK: - Stejná jména

    private func destinations(_ names: [String], taken: [String: Transfers.Occupant], answer: @escaping (Transfers.Conflict) -> Void) async throws -> [Transfers.Destination?] {
        let task = Task {
            while !Task.isCancelled {
                if let conflict = transfers.conflict { answer(conflict) }
                try? await Task.sleep(for: .milliseconds(2))
            }
        }
        defer { task.cancel() }
        let batch = Transfers.Batch(names.count)
        var result: [Transfers.Destination?] = []
        for name in names {
            batch.remaining -= 1
            let place = try await transfers.destination(for: name, in: batch, target: { "/" + $0.lowercased() }) { taken[$0] }
            if let place { add(place.name.lowercased(), Self.endless) }
            result.append(place)
        }
        return result
    }

    @Test func aFreeNameIsNotAskedAbout() async throws {
        let result = try await destinations(["a.txt"], taken: [:]) { _ in Issue.record("zbytečná otázka") }
        #expect(result == [.init(name: "a.txt", replaces: false)])
    }

    @Test func everyAnswerDoesWhatItSays() async throws {
        for (answer, expected) in [
            (Transfers.ConflictAnswer.replace, Transfers.Destination(name: "a.txt", replaces: true)), (.keepBoth, .init(name: "a 3.txt", replaces: false)), (.skip, nil),
        ] {
            transfers.cancelAll()
            await wait("konec předchozího") { !transfers.isActive }
            let result = try await destinations(["a.txt"], taken: ["a.txt": .file, "a 2.txt": .folder]) {
                #expect($0.canReplace && !$0.hasMore && $0.name == "a.txt")
                transfers.answer(answer)
            }
            #expect(result == [expected])
        }
    }

    @Test func oneAnswerForAllIsEnough() async throws {
        var asked = 0
        let result = try await destinations(["a", "b", "c"], taken: ["a": .file, "b": .file]) {
            asked += 1
            #expect($0.hasMore)
            transfers.answer(.replace, forAll: true)
        }
        #expect(asked == 1 && result.map(\.?.replaces) == [true, true, false])
    }

    /// Složka se nepřepíše ani s odpovědí pro všechny a dva soubory nejdou naráz do stejného místa.
    @Test func whatCannotBeReplacedIsAskedAboutAgain() async throws {
        var questions: [Bool] = []
        let result = try await destinations(["a", "složka", "B", "b"], taken: ["a": .file, "složka": .folder]) {
            questions.append($0.canReplace)
            transfers.answer($0.canReplace ? .replace : .keepBoth, forAll: $0.canReplace)
        }
        #expect(questions == [true, false, false])
        #expect(result == [.init(name: "a", replaces: true), .init(name: "složka 2", replaces: false), .init(name: "B", replaces: false), .init(name: "b 2", replaces: false)])
    }

    @Test func closingAnswersTheQuestion() async throws {
        let task = Task { try await transfers.destination(for: "a", in: .init(1), target: { $0 }) { _ in .file } }
        await wait("otázka") { transfers.conflict != nil }
        await transfers.close()
        #expect(try await task.value == nil && transfers.conflict == nil)
    }
}
