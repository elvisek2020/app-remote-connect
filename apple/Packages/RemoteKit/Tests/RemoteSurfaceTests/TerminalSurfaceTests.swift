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
        let window = NSWindow(contentRect: NSRect(x: 0, y: 0, width: 800, height: 480), styleMask: [.titled], backing: .buffered, defer: false)
        window.isReleasedWhenClosed = false
        window.contentView = NSHostingView(rootView: TerminalSurface(session: session, fontSize: 13) { copied = $0 })
        window.contentView?.layoutSubtreeIfNeeded()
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
        await session.close()
    }
}
#endif
