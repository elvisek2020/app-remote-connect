// RemoteApps: this file is not part of Marionette. Licensed like the rest of the package.
// SPDX-License-Identifier: Apache-2.0

import CryptoKit
import Foundation
@testable import SwiftSSH2
import SwiftSSH2TestSupport
import Testing

@Suite(.serialized) struct ShellTests {

    /// Logs in with an Ed25519 key that signs here and that starts a plain shell, so that the
    /// developer's own profile does not get in the way.
    private func shell(columns: Int, rows: Int) async throws -> (SSHSession, SSHShell) {
        let server = try SSHSessionTests.server.get()
        let key = Curve25519.Signing.PrivateKey()
        var publicKey = Data()
        for field in [Data("ssh-ed25519".utf8), key.publicKey.rawRepresentation] {
            withUnsafeBytes(of: UInt32(field.count).bigEndian) { publicKey.append(contentsOf: $0) }
            publicKey.append(field)
        }
        try server.authorize("command=\"exec /bin/sh\" ssh-ed25519 \(publicKey.base64EncodedString()) shell")
        let session = try await server.connect()
        try await session.authenticate(username: server.username, with: .signer(publicKey: publicKey) { try? key.signature(for: $0) })
        let shell = try await session.openShell(term: "xterm-256color", columns: columns, rows: rows)
        try await shell.write(Data("PS1=; stty -echo; echo re''ady\n".utf8))
        _ = try await output(of: shell, until: "ready\r\n")
        return (session, shell)
    }

    private func output(of shell: SSHShell, until end: String) async throws -> String {
        var collected = Data()
        while !String(decoding: collected, as: UTF8.self).contains(end) {
            guard let chunk = try await shell.read() else { break }
            collected.append(chunk)
        }
        return String(decoding: collected, as: UTF8.self)
    }

    @Test(.timeLimit(.minutes(1))) func reportsItsSizeAndFollowsResizes() async throws {
        let (session, shell) = try await shell(columns: 91, rows: 27)
        try await shell.write(Data("stty size; echo $TERM\n".utf8))
        #expect(try await output(of: shell, until: "color\r\n") == "27 91\r\nxterm-256color\r\n")
        try await shell.resize(columns: 133, rows: 41)
        try await shell.write(Data("stty size\n".utf8))
        #expect(try await output(of: shell, until: "\r\n") == "41 133\r\n")
        await session.disconnect()
    }

    @Test(.timeLimit(.minutes(1))) func lineEditingDeletesAWholeCharacter() async throws {
        let (session, shell) = try await shell(columns: 80, rows: 24)
        // ř has two bytes; without IUTF8 one of them would stay behind.
        try await shell.write(Data("cat | od -An -tx1\n".utf8))
        try await shell.write(Data("ař\u{7F}b\n\u{4}".utf8))
        #expect(try await output(of: shell, until: "0a").split(separator: " ").joined(separator: " ").contains("61 62 0a"))
        await session.disconnect()
    }

    @Test(.timeLimit(.minutes(1))) func longOutputArrivesWhole() async throws {
        let (session, shell) = try await shell(columns: 80, rows: 24)
        try await shell.write(Data("stty -opost; seq 1 60000; echo done\n".utf8))
        let lines = try await output(of: shell, until: "\ndone\n").split(separator: "\n")
        #expect(lines.count == 60001)
        #expect(lines.dropLast().enumerated().allSatisfy { $0.element == "\($0.offset + 1)" })
        await session.disconnect()
    }

    @Test(.timeLimit(.minutes(1))) func outputBeforeAClosedConnectionIsNotLost() async throws {
        let (session, shell) = try await shell(columns: 80, rows: 24)
        try await shell.write(Data("echo last; exit\n".utf8))
        // Everything has arrived, then the connection ends before anyone reads.
        try await Task.sleep(for: .milliseconds(500))
        session.abort()
        #expect(try await output(of: shell, until: "never").contains("last\r\n"))
        #expect(try await shell.read() == nil)
        await session.disconnect()
    }

    @Test(.timeLimit(.minutes(1))) func aClosedShellRefusesFurtherCalls() async throws {
        let (session, shell) = try await shell(columns: 80, rows: 24)
        await shell.close()
        await #expect(throws: SSHError.disconnected) { try await shell.resize(columns: 90, rows: 30) }
        await #expect(throws: SSHError.disconnected) { try await shell.write(Data("x".utf8)) }
        await #expect(throws: SSHError.disconnected) { _ = try await shell.read() }
        await session.disconnect()
    }

    @Test(.timeLimit(.minutes(1))) func anEndedShellIsNotALostConnection() async throws {
        let (session, shell) = try await shell(columns: 80, rows: 24)
        try await shell.write(Data("exit\n".utf8))
        while let _ = try await shell.read() {}
        await session.disconnect()

        let (lost, orphan) = try await self.shell(columns: 80, rows: 24)
        lost.abort()
        await #expect(throws: SSHError.self) { while let _ = try await orphan.read() {} }
        await lost.disconnect()
    }
}
