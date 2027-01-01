// Copyright © 2026 Turing Software, LLC
// SPDX-License-Identifier: Apache-2.0

public import Foundation
public import RemoteDesktopCore
public import SwiftSSH2
import Synchronization

/// File transfer with a remote machine over SFTP, for any session whose machine has SSH on.
public final class SFTPFileTransfer: FileTransfer {
    private let connection: SSHConnection
    /// RemoteApps: looking around and moving files each have an SFTP subsystem, so a folder opens while a large file is on its way.
    private let browsing = Lane(), moving = Lane()
    /// RemoteApps: the connection that carries the files, chosen on first use. Both lanes open one at a time.
    private let opening = Turns()
    private let carrier = Mutex<SSHConnection?>(nil)

    public init(connection: SSHConnection) {
        self.connection = connection
    }

    public var canBrowse: Bool { true }

    /// RemoteApps: one SFTP subsystem, and one call on it at a time: libssh2 keeps the state of an unfinished request in it.
    private final class Lane: Sendable {
        let turns = Turns()
        let client = Mutex<SFTPClient?>(nil)
    }

    /// RemoteApps: lets callers in one after another, in the order they came.
    private final class Turns: Sendable {
        private struct State {
            var isBusy = false
            var waiting: [CheckedContinuation<Void, Never>] = []
        }

        private let state = Mutex(State())

        func run<Value: Sendable>(_ body: @Sendable () async throws -> Value) async throws -> Value {
            await withCheckedContinuation { (continuation: CheckedContinuation<Void, Never>) in
                let isFree = state.withLock { state in
                    if state.isBusy { state.waiting.append(continuation) }
                    defer { state.isBusy = true }
                    return !state.isBusy
                }
                if isFree { continuation.resume() }
            }
            defer {
                let next = state.withLock { state -> CheckedContinuation<Void, Never>? in
                    if state.waiting.isEmpty {
                        state.isBusy = false
                        return nil
                    }
                    return state.waiting.removeFirst()
                }
                next?.resume()
            }
            try Task.checkCancellation()
            return try await body()
        }
    }

    private func with<Value: Sendable>(_ lane: Lane, _ body: @Sendable (SFTPClient) async throws -> Value) async throws -> Value {
        try await lane.turns.run {
            if let client = lane.client.withLock({ $0 }) { return try await body(client) }
            let client = try await self.opening.run { try await self.chooseCarrier().openSFTP() }
            lane.client.withLock { $0 = client }
            return try await body(client)
        }
    }

    /// When a remote-desktop session rides on the same SSH connection, SFTP gets a connection of its
    /// own if the login can be repeated without the user: over a shared one, an upload queues in
    /// front of the session's input (at 2 Mbit/s, a megabyte is four seconds). Falls back to the
    /// shared connection.
    private func chooseCarrier() async throws -> SSHConnection {
        if let chosen = carrier.withLock({ $0 }) { return chosen }
        var chosen = connection
        if connection.carriesStreams {
            do {
                if let dedicated = try await connection.openDedicated() { chosen = dedicated }
            } catch {
                transportLog.notice("SFTP shares the session's SSH connection: a second one failed (\(String(describing: error), privacy: .public))")
            }
        }
        let carrier = chosen
        self.carrier.withLock { $0 = carrier }
        return carrier
    }

    // MARK: RemoteApps: the whole of SFTP, with the server's own errors

    /// Opens the SFTP subsystem, which otherwise waits for its first use.
    public func open() async throws { try await with(browsing) { _ in } }

    public func entries(of directory: String, limit: Int = .max) async throws -> [SFTPEntry] { try await with(browsing) { try await $0.list(directory, limit: limit) } }

    /// - Parameter followsLink: False describes a symbolic link itself.
    public func attributes(of path: String, followsLink: Bool = true) async throws -> SFTPAttributes {
        try await with(browsing) { try await $0.attributes(of: path, followsLink: followsLink) }
    }

    public func resolve(_ path: String) async throws -> String { try await with(browsing) { try await $0.resolve(path) } }
    public func makeDirectory(_ path: String) async throws { try await with(browsing) { try await $0.makeDirectory(path) } }
    public func removeDirectory(_ path: String) async throws { try await with(browsing) { try await $0.removeDirectory(path) } }
    public func removeFile(_ path: String) async throws { try await with(browsing) { try await $0.removeFile(path) } }
    /// Fails when something with the new name exists, as OpenSSH does; other servers may replace it.
    public func rename(_ source: String, to destination: String) async throws { try await with(browsing) { try await $0.rename(source, to: destination) } }
    /// See ``SFTPClient/replace(_:with:)``.
    public func replace(_ destination: String, with source: String) async throws { try await with(browsing) { try await $0.replace(destination, with: source) } }

    /// Copies a local file to exactly this path. Returns only once nothing more will be written, also when cancelled.
    public func send(_ localFile: URL, to remotePath: String, permissions: UInt16 = 0o644, progress: @escaping @Sendable (UInt64) -> Void) async throws {
        try await with(moving) { try await $0.upload(localFile, to: remotePath, permissions: permissions, progress: progress) }
    }

    /// Copies a remote file to exactly this local one. A failed or cancelled copy leaves nothing behind.
    public func fetch(_ remotePath: String, to localFile: URL, progress: @escaping @Sendable (UInt64) -> Void) async throws {
        try await with(moving) { try await $0.download(remotePath, to: localFile, progress: progress) }
    }

    // MARK: FileTransfer

    public func defaultUploadDirectory() async throws -> String {
        let home = try await resolve(".")
        let downloads = home + "/Downloads"
        if (try? await attributes(of: downloads))?.isDirectory == true { return downloads }
        return home
    }

    public func list(directory: String) async throws -> [RemoteFileEntry] {
        let base = directory.hasSuffix("/") ? String(directory.dropLast()) : directory
        return try await entries(of: directory.isEmpty ? "." : directory)
            // Hidden files are kept: the browser decides whether to show them.
            .filter { $0.name != "." && $0.name != ".." }
            .map { entry in
                RemoteFileEntry(
                    path: base + "/" + entry.name, name: entry.name,
                    isDirectory: entry.attributes.isDirectory, size: entry.attributes.isDirectory ? nil : entry.attributes.size,
                    modified: entry.attributes.modified
                )
            }
            .sorted { $0.name.localizedStandardCompare($1.name) == .orderedAscending }
    }

    public func upload(from localFile: URL, toDirectory remoteDirectory: String) -> AsyncThrowingStream<TransferProgress, any Error> {
        transfer { report in
            let size = (try? FileManager.default.attributesOfItem(atPath: localFile.path)[.size] as? NSNumber)?.uint64Value
            let directory = remoteDirectory.hasSuffix("/") ? String(remoteDirectory.dropLast()) : remoteDirectory
            try await self.send(localFile, to: directory + "/" + localFile.lastPathComponent) { bytes in
                report(TransferProgress(bytesTransferred: bytes, totalBytes: size))
            }
        }
    }

    public func download(_ remotePath: String, to localFile: URL) -> AsyncThrowingStream<TransferProgress, any Error> {
        transfer { report in
            let size = try await self.attributes(of: remotePath).size
            try await self.fetch(remotePath, to: localFile) { bytes in
                report(TransferProgress(bytesTransferred: bytes, totalBytes: size))
            }
        }
    }

    /// Runs a transfer as a stream of progress. Dropping the stream cancels the transfer.
    private func transfer(
        _ body: @escaping @Sendable (@escaping @Sendable (TransferProgress) -> Void) async throws -> Void
    ) -> AsyncThrowingStream<TransferProgress, any Error> {
        AsyncThrowingStream(bufferingPolicy: .bufferingNewest(1)) { continuation in
            let task = Task {
                do {
                    try await body { continuation.yield($0) }
                    continuation.finish()
                } catch {
                    continuation.finish(throwing: error)
                }
            }
            continuation.onTermination = { _ in task.cancel() }
        }
    }
}
