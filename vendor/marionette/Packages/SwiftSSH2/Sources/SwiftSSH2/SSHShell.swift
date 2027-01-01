// RemoteApps: this file is not part of Marionette. Licensed like the rest of the package.
// SPDX-License-Identifier: Apache-2.0

import CLibSSH2
public import Foundation

/// An interactive login shell on a pseudo-terminal of the server.
public final class SSHShell: Sendable {
    private let channel: SSHChannel

    init(channel: SSHChannel) { self.channel = channel }

    /// What the shell prints. `nil` once it has ended; throws when the connection was lost instead.
    public func read(upTo maxLength: Int = 1 << 15) async throws -> Data? {
        try await channel.read(upTo: maxLength)
    }

    /// Sends what the user types. Call from one task at a time to keep the order.
    public func write(_ data: Data) async throws { try await channel.write(data) }

    /// Tells the server the terminal has another size.
    public func resize(columns: Int, rows: Int) async throws {
        let channel = channel
        let (columns, rows) = (Int32(clamping: columns), Int32(clamping: rows))
        try await channel.session.perform(abandonable: false) { session -> Step<Void> in
            guard session.pointer != nil, !channel.isFreed else { return .failed(.disconnected) }
            switch libssh2_channel_request_pty_size_ex(channel.channel.raw, columns, rows, 0, 0) {
            case 0: return .done(())
            case LIBSSH2_ERROR_EAGAIN: return .again
            case let code: return .failed(.library(code: code, message: session.lastErrorMessage()))
            }
        }
    }

    public func close() async { await channel.close() }
}

extension SSHSession {
    /// Terminal modes sent with the request for a pseudo-terminal: the input is UTF-8 (IUTF8), so
    /// that the server's line editing deletes a whole character; then the end of the list.
    private static let terminalModes: [CChar] = [42, 0, 0, 0, 1, 0]

    /// Starts the account's login shell, or a command on the same kind of terminal.
    ///
    /// - Parameters:
    ///   - term: The kind of terminal, as in the TERM variable.
    ///   - command: What the server runs instead of the shell. A server that refuses commands makes this throw
    ///     ``SSHError/channelRefused(_:)``; the connection stays usable.
    public func openShell(term: String, command: String? = nil, columns: Int, rows: Int, timeout: Duration? = .seconds(15)) async throws -> SSHShell {
        let (columns, rows) = (Int32(clamping: columns), Int32(clamping: rows))
        let pointer = try await cancelling(after: timeout) {
            try await self.perform(.finishInBackground({ late in
                let orphan = SSHChannel(session: self, channel: late)
                Task { await orphan.close() }
            })) { session -> Step<LibraryPointer> in
                guard let pointer = session.pointer else { return .failed(.disconnected) }
                if let channel = marionette_ssh2_channel_open_session(pointer) { return .done(LibraryPointer(raw: channel)) }
                let code = session.lastError()
                return code == LIBSSH2_ERROR_EAGAIN ? .again : .failed(session.failure(code, refusedBy: LIBSSH2_ERROR_CHANNEL_FAILURE))
            }
        }
        let channel = SSHChannel(session: self, channel: pointer)
        do {
            // A request the server never answers holds up the whole session, so the caller leaves
            // after the timeout and closes the connection.
            try await cancelling(after: timeout) {
                // Some servers write an error to the error stream even with a terminal. Unread, it
                // would also hide the end of the channel.
                try await self.request(channel) { libssh2_channel_handle_extended_data2(pointer.raw, LIBSSH2_CHANNEL_EXTENDED_DATA_MERGE) }
                try await self.request(channel) {
                    libssh2_channel_request_pty_ex(
                        pointer.raw, term, UInt32(term.utf8.count), Self.terminalModes, UInt32(Self.terminalModes.count), columns, rows, 0, 0
                    )
                }
                try await self.request(channel) {
                    if let command { marionette_ssh2_channel_exec(pointer.raw, command) } else { libssh2_channel_process_startup(pointer.raw, "shell", 5, nil, 0) }
                }
            }
        } catch {
            await channel.close()
            throw error
        }
        return SSHShell(channel: channel)
    }

    private func request(_ channel: SSHChannel, _ call: @escaping @Sendable () -> Int32) async throws {
        try await perform(.finishInBackground({ _ in })) { session -> Step<Void> in
            // Closing can free the channel while a request the server never answered is still parked.
            guard session.pointer != nil, !channel.isFreed else { return .failed(.disconnected) }
            switch call() {
            case 0: return .done(())
            case LIBSSH2_ERROR_EAGAIN: return .again
            case let code: return .failed(session.failure(code, refusedBy: LIBSSH2_ERROR_CHANNEL_REQUEST_DENIED))
            }
        }
    }

    /// Tells a refusal from a connection that ended in the middle of the request.
    private func failure(_ code: Int32, refusedBy refusal: Int32) -> SSHError {
        if code == refusal { return .channelRefused(lastErrorMessage()) }
        return transportEnded ?? .library(code: code, message: lastErrorMessage())
    }
}
