#if os(macOS)
import AppKit
import RemoteDesktopTransport
import RemoteKit
import SwiftTerm
import SwiftUI
import Testing
@testable import RemoteSurface

@MainActor
struct TerminalLinkTests {
    @Test func onlyTheWebOpens() {
        #expect(TerminalCoordinator.webLink("https://example.com/a?b=c") != nil)
        #expect(TerminalCoordinator.webLink("HTTP://example.com") != nil)
        for link in ["file:///etc/hosts", "/etc/hosts", "mailto:a@example.com", "x-apple.systempreferences:", "ssh://pi", "javascript:1", ""] {
            #expect(TerminalCoordinator.webLink(link) == nil, "\(link)")
        }
    }
}

@MainActor
struct TerminalKeyTests {
    @Test func onlyArrowsTakeControlAsASequence() {
        let expected: [(TerminalKey, String)] = [(.up, "A"), (.down, "B"), (.right, "C"), (.left, "D")]
        for (key, letter) in expected { #expect(key.controlSequence == Array("\u{1B}[1;5\(letter)".utf8)) }
        for key in [TerminalKey.escape, .tab, .function(1), .text("/")] { #expect(key.controlSequence == nil) }
    }
}

@MainActor
struct TerminalMoveTests {
    private func session() -> TerminalModel {
        TerminalModel(
            profile: ConnectionProfile(kind: .ssh, host: "server.example", username: "tester"),
            services: SessionServices(secrets: InMemorySecretStore(), hostKeys: InMemoryHostKeyStore())
        )
    }

    private func terminal(in view: NSView?) -> TerminalView? {
        guard let view else { return nil }
        return (view as? TerminalView) ?? view.subviews.lazy.compactMap { terminal(in: $0) }.first
    }

    @Test func movingKeepsTheContent() async throws {
        let session = session(), surface = TerminalSurface(session: session, fontSize: 13) { _ in }
        let first = hostWindow(surface.padding(6)), view = try #require(terminal(in: first.contentView))
        let columns = view.terminalStateSnapshot().dimensions.cols
        // Řádek přes skoro celou šířku by užší mezistav zalomil.
        let line = String(repeating: "x", count: columns - 2)
        view.feed(text: "první \(line.count)\r\n\(line)\r\n")
        func text() -> String { String(decoding: view.getBufferAsData(), as: UTF8.self) }
        try await Task.sleep(for: .milliseconds(50))
        #expect(first.firstResponder === view)

        // Schovaný za jinou záložkou: výstup přijímá dál a rozměr si drží.
        first.contentView = NSHostingView(rootView: Text("jiná záložka"))
        first.contentView?.layoutSubtreeIfNeeded()
        #expect(view.window == nil && view.terminalStateSnapshot().dimensions.cols == columns)
        view.feed(text: "ve skrytu\r\n")

        let second = hostWindow(surface.padding(6))
        #expect(terminal(in: second.contentView) === view && view.terminalStateSnapshot().dimensions.cols == columns)
        #expect(text().contains("první") && text().contains(line) && text().contains("ve skrytu"))
        try await Task.sleep(for: .milliseconds(50))
        #expect(second.firstResponder === view)
    }

    @Test func aHiddenTerminalLeavesTheClipboardAlone() async throws {
        var copied: [String] = []
        let session = session(), surface = TerminalSurface(session: session, fontSize: 13) { copied.append($0) }
        let window = hostWindow(surface), view = try #require(terminal(in: window.contentView))
        func copy(_ text: String) async throws {
            view.feed(text: "\u{1B}]52;c;\(Data(text.utf8).base64EncodedString())\u{7}")
            try await Task.sleep(for: .milliseconds(100))
        }
        try await copy("vidět")
        // Uživatel pracuje v jiném okně nebo v jiné aplikaci.
        window.isInFront = false
        try await copy("vzadu")
        window.isInFront = true
        window.contentView = NSView()
        try await copy("skryté")
        #expect(copied == ["vidět"])
    }

    @Test func theTerminalEndsWithItsSession() async throws {
        weak var model: TerminalModel?
        weak var view: TerminalView?
        do {
            let session = session(), window = hostWindow(TerminalSurface(session: session, fontSize: 13) { _ in })
            (model, view) = (session, terminal(in: window.contentView))
            #expect(view != nil)
            window.contentView = nil
        }
        for _ in 0..<200 where model != nil || view != nil { try await Task.sleep(for: .milliseconds(10)) }
        #expect(model == nil && view == nil)
    }
}

/// Terminál ve skutečném okně proti serveru z testing/ssh/test.sh. Bez něj se přeskočí.
@MainActor
@Suite(.enabled(if: ProcessInfo.processInfo.environment["SSH_TEST_PORT"] != nil))
struct TerminalSurfaceTests {
    private func terminal(in view: NSView) -> TerminalView? {
        (view as? TerminalView) ?? view.subviews.lazy.compactMap { terminal(in: $0) }.first
    }

    @Test func typesIntoTheServerAndShowsTheAnswer() async throws {
        let environment = ProcessInfo.processInfo.environment
        let session = TerminalModel(
            profile: ConnectionProfile(kind: .ssh, host: "127.0.0.1", port: UInt16(environment["SSH_TEST_PORT"]!), username: "tester"),
            services: SessionServices(secrets: InMemorySecretStore(), hostKeys: InMemoryHostKeyStore())
        )
        var copied: String?
        let window = hostWindow(TerminalSurface(session: session, fontSize: 13) { copied = $0 })
        session.connect()

        func wait(_ what: String, until condition: () -> Bool) async {
            for _ in 0..<1000 {
                if condition() { return }
                try? await Task.sleep(for: .milliseconds(10))
            }
            Issue.record("nedočkal jsem se: \(what)")
        }
        await wait("připojení") {
            switch session.pendingPrompt?.prompt {
            case .hostKey: session.answerPrompt(.trustHostKey(remember: false))
            case .credentials: session.answerPrompt(.credentials(username: "tester", password: environment["SSH_TEST_PASSWORD"] ?? ""))
            default: break
            }
            return session.phase == .connected
        }
        let view = try #require(window.contentView.flatMap(terminal(in:)))
        func text() -> String { String(decoding: view.getBufferAsData(), as: UTF8.self) }
        await wait("fokus") { window.firstResponder === view }

        view.insertText("PS1='> '; echo \"$((6*7)) žluť\"; stty size\r", replacementRange: NSRange(location: NSNotFound, length: 0))
        await wait("odpověď") { text().contains("42 žluť") }
        // Okno 800 bodů široké má při tomhle písmu přes 90 sloupců; server o tom musí vědět.
        let size = try #require(text().firstMatch(of: /\n(\d+) (\d+)\s/))
        #expect(Int(size.1)! > 24 && (95...110).contains(Int(size.2)!), "\(size.0)")

        // Program smí do schránky zapsat, ale ne z ní číst.
        view.insertText("printf '\\e]52;c;%s\\a' $(printf ahoj | base64); printf '\\e]52;c;?\\a'; echo hotovo\r", replacementRange: NSRange(location: NSNotFound, length: 0))
        await wait("schránka") { copied == "ahoj" && text().contains("\nhotovo") }

        // Přesun do jiného okna: totéž spojení i obsah, server se dozví jen o nové velikosti a výstup ze skryté doby nechybí.
        view.insertText("sleep 1; echo po_presunu$((1+1))\r", replacementRange: NSRange(location: NSNotFound, length: 0))
        window.contentView = NSView()
        #expect(view.window == nil && session.phase == .connected)
        await wait("výstup ve skrytu") { text().contains("po_presunu2") }
        let other = hostWindow(TerminalSurface(session: session, fontSize: 13) { _ in }, width: 500, height: 480)
        #expect(other.contentView.flatMap(terminal(in:)) === view && session.phase == .connected)
        await wait("fokus v novém okně") { other.firstResponder === view }
        view.insertText("clear; stty size\r", replacementRange: NSRange(location: NSNotFound, length: 0))
        await wait("nová velikost") { text().firstMatch(of: /(\d+) (\d+)\s/).flatMap { Int($0.2) }.map { (55...70).contains($0) } == true }
        await session.close()
    }
}
#endif
