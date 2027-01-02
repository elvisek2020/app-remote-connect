import Foundation
import Observation
import RemoteDesktopCore
import RemoteDesktopTransport
import SwiftSSH2

/// Jedno připojení SSH s terminálem.
@MainActor
@Observable
public final class TerminalModel: RemoteConnection, Identifiable {
    public nonisolated let id: UUID
    public let profile: ConnectionProfile
    public let login: LoginBroker
    public private(set) var access: ConnectionAccess
    public private(set) var phase: SessionModel.Phase = .idle
    public var notice: String?
    /// Název okna, který nastavil program na serveru.
    public var title: String?
    public private(set) var keyFailure: String?
    /// Klávesy bere terminálu obrazovka. Odsud se nedá poznat, co napsal uživatel a co je odpověď programu na serveru.
    public private(set) var isInputBlocked = false

    private enum Outgoing: Sendable {
        case data(Data)
        case resize(columns: Int, rows: Int)
    }

    @ObservationIgnored private let services: SessionServices
    @ObservationIgnored private var connection: SSHConnection?
    @ObservationIgnored private var shell: SSHShell?
    @ObservationIgnored private var outgoing: AsyncStream<Outgoing>.Continuation?
    @ObservationIgnored private var tasks: [Task<Void, Never>] = []
    @ObservationIgnored private var attempt: Task<Void, Never>?
    /// Každé připojení i zavření ho zvýší; výsledky starších pokusů se zahodí.
    @ObservationIgnored private var generation = 0
    @ObservationIgnored private var size = (columns: 80, rows: 24)
    @ObservationIgnored private var hasBeenConnected = false
    @ObservationIgnored private let key = SessionKey()
    /// Kolik pokusů o obnovení už padlo a kdy naposledy spojení vzniklo.
    @ObservationIgnored private var usedDelays = 0
    @ObservationIgnored private var connectedAt = ContinuousClock.now
    /// Server přijal příkaz pro `tmux`, takže programy v něm výpadek přežijí.
    @ObservationIgnored private(set) var isInTmux = false

    /// Zobrazení na Macu i s obsahem. Patří relaci, takže přežije přesun mezi záložkou a oknem; samo relaci drží jen slabě.
    @ObservationIgnored public var surface: AnyObject?
    /// Kam se posílá výstup. Než se obrazovka připojí, čeká tady.
    @ObservationIgnored private var display: ((Data) -> Void)?
    @ObservationIgnored private var undisplayed: [Data] = []

    public init(profile: ConnectionProfile, services: SessionServices) {
        id = profile.id
        self.profile = profile
        self.services = services
        let access = services.access(profile)
        self.access = access
        login = LoginBroker(profile: profile, secrets: services.secrets, access: access)
    }

    public var isTemporary: Bool { services.isTemporary }

    // MARK: - Obrazovka

    /// Připojí zobrazení terminálu a předá mu, co mezitím přišlo.
    public func attach(_ display: @escaping (Data) -> Void) {
        self.display = display
        for data in undisplayed { display(data) }
        undisplayed = []
    }

    public func detach() { display = nil }

    public func setInputBlocked(_ isBlocked: Bool) { isInputBlocked = isBlocked }

    private func show(_ data: Data) {
        if let display { display(data) } else { undisplayed.append(data) }
    }

    /// Co uživatel napsal nebo co terminál odpověděl na dotaz programu.
    public func send(_ data: Data) {
        guard phase == .connected, !data.isEmpty else { return }
        outgoing?.yield(.data(data))
    }

    public func resize(columns: Int, rows: Int) {
        guard columns > 0, rows > 0, size != (columns, rows) else { return }
        size = (columns, rows)
        outgoing?.yield(.resize(columns: columns, rows: rows))
    }

    // MARK: - Připojení

    public func connect() {
        guard !isBusy else { return }
        generation += 1
        let generation = generation
        usedDelays = 0
        notice = nil
        phase = .connecting(.reachingHost)
        attempt = Task { [weak self] in
            guard let self else { return }
            do throws(ConnectionFailure) {
                self.adopt(try await self.open(automatic: false, generation: generation))
            } catch {
                guard self.generation == generation else { return }
                self.phase = error == .cancelled ? .idle : .failed(error)
                self.forgetIfTemporary()
            }
        }
    }

    public func close() async {
        generation += 1
        attempt?.cancel()
        attempt = nil
        login.reset()
        key.reset()
        let (connection, shell) = detachShell()
        phase = .idle
        await shell?.close()
        await connection?.close()
    }

    /// Heslo rychlého připojení nepřežije relaci, ani když její okno zůstane otevřené.
    private func forgetIfTemporary() {
        guard isTemporary else { return }
        login.reset()
        key.reset()
    }

    /// Spojení pro soubory, když by druhé potřebovalo znovu uživatele, třeba kvůli kódu z telefonu. Velký přenos v něm sice
    /// psaní zdrží, ale jinak to nejde. Nil i tehdy, když by soubory podle svého připojení měly jít jinam.
    func connectionToShare(_ profile: ConnectionProfile, _ access: ConnectionAccess) -> SSHConnection? {
        leads(to: profile, access) ? connection.flatMap { $0.canRepeatLogin ? nil : $0 } : nil
    }

    /// Terminál je na stejném serveru, pod stejným účtem a server ověřil stejně. Připojení mohl uživatel mezitím upravit, běžící
    /// terminál zůstává tam, kde byl.
    func leads(to profile: ConnectionProfile, _ access: ConnectionAccess) -> Bool {
        profile.kind == .ssh && profile.endpoint == self.profile.endpoint && access.account == self.access.account && profile.skipsServerCheck == skipsServerCheck
    }

    public func forgetImportedKey() {
        key.forgetImported()
        login.forgetPassphrase()
    }

    private struct Opened {
        var connection: SSHConnection
        var shell: SSHShell
        var isInTmux: Bool
        var size: (columns: Int, rows: Int)
        var notice: String?
    }

    private func open(automatic: Bool, generation: Int) async throws(ConnectionFailure) -> Opened {
        access = services.access(profile)
        keyFailure = nil
        let connection = try await services.openSSH(
            profile, access: access, key: key, login: login, automatic: automatic, noteKeyFailure: { keyFailure = $0 }
        ) { [weak self] in self?.generation == generation }
        let size = size
        do {
            let (shell, isInTmux, refusal) = try await openShell(on: connection, size)
            guard self.generation == generation, !Task.isCancelled else { throw CancellationError() }
            let notices = [keyFailure.map { "\($0) Použilo se heslo." }, refusal].compactMap(\.self)
            return Opened(connection: connection, shell: shell, isInTmux: isInTmux, size: size, notice: notices.isEmpty ? nil : notices.joined(separator: " "))
        } catch {
            await connection.close()
            if error is CancellationError || Task.isCancelled { throw .cancelled }
            let detail = (error as? TransportError)?.explanation ?? error.localizedDescription
            switch error as? TransportError {
            case .timedOut: throw .timedOut(phase: .negotiating)
            case .closed: throw .unreachable(host: profile.host, detail: detail)
            default: throw .permissionDenied(detail: detail)
            }
        }
    }

    /// Terminál, podle volby v připojení rovnou v `tmux`. Příkaz se skládá z pevného textu a názvu ověřeného až tady. Server,
    /// který příkazy odmítá, dá obyčejný shell a uživatel se to dozví.
    private func openShell(on connection: SSHConnection, _ size: (columns: Int, rows: Int)) async throws -> (shell: SSHShell, isInTmux: Bool, refusal: String?) {
        var refusal: String?
        if let command = profile.tmux.flatMap(TmuxSession.command) {
            do {
                return (try await connection.openShell(command: command, columns: size.columns, rows: size.rows), true, nil)
            } catch TransportError.tunnel {
                refusal = "Server nedovolil spustit tmux, otevřel se běžný terminál."
            }
        }
        return (try await connection.openShell(columns: size.columns, rows: size.rows), false, refusal)
    }

    private func adopt(_ opened: Opened) {
        attempt = nil
        hasBeenConnected = true
        connectedAt = .now
        connection = opened.connection
        shell = opened.shell
        isInTmux = opened.isInTmux
        if let failure = login.commit(passphrase: opened.connection.unlockedPassphrase, current: services.access(profile)) ?? opened.notice { notice = failure }
        let shell = opened.shell
        let (stream, continuation) = AsyncStream.makeStream(of: Outgoing.self)
        outgoing = continuation
        phase = .connected
        // Okno se mohlo změnit, zatímco se připojovalo.
        if size != opened.size { continuation.yield(.resize(columns: size.columns, rows: size.rows)) }
        tasks = [
            Task { [weak self] in
                var reason = DisconnectReason.remoteClosed(detail: nil)
                do {
                    while let data = try await shell.read() {
                        guard let self, self.shell === shell else { return }
                        self.show(data)
                    }
                } catch is CancellationError {
                    return
                } catch {
                    reason = .connectionLost(detail: String(describing: error))
                }
                await self?.shellEnded(shell, reason)
            },
            // Jediný odesílatel drží pořadí kláves i změn velikosti.
            Task {
                for await item in stream {
                    switch item {
                    case .data(let data): try? await shell.write(data)
                    case .resize(let columns, let rows): try? await shell.resize(columns: columns, rows: rows)
                    }
                }
            },
        ]
    }

    private func shellEnded(_ ended: SSHShell, _ reason: DisconnectReason) async {
        guard shell === ended else { return }
        let (connection, _) = detachShell()
        show(Data(Self.resetSequence.utf8))
        // Server, který spojení vždycky hned zavře, se nesmí zkoušet donekonečna.
        if ContinuousClock.now - connectedAt > Self.stableAfter { usedDelays = 0 }
        if reason.isRecoverable, usedDelays < services.reconnectDelays.count {
            show(Data("\r\n\u{1B}[2m\(Self.reconnectText(isInTmux: isInTmux))\u{1B}[0m\r\n".utf8))
            reconnect()
        } else {
            phase = .ended(reason)
            forgetIfTemporary()
        }
        await connection?.close()
    }

    static func reconnectText(isInTmux: Bool) -> String {
        "Spojení se přerušilo, obnovuji ho." + (isInTmux ? "" : " Programy běžící mimo tmux nebo screen skončily.")
    }

    /// Vrátí terminál do běžného stavu po programu, který se nestihl uklidit: vypne druhou obrazovku,
    /// hlášení myši a vkládání v závorkách a ukáže kurzor.
    static let resetSequence = "\u{1B}[?1049l\u{1B}[!p\u{1B}[?1000l\u{1B}[?1002l\u{1B}[?1003l\u{1B}[?1006l\u{1B}[?1004l\u{1B}[?2004l\u{1B}[?1l\u{1B}>\u{1B}[=0u\u{1B}[r\u{1B}[0m\u{1B}[?25h\u{1B}[9999;1H"

    /// Po téhle době se spojení bere jako obnovené a pokusy se počítají od začátku.
    static let stableAfter = Duration.seconds(30)

    private func reconnect() {
        generation += 1
        let generation = generation
        phase = .reconnecting(attempt: usedDelays + 1)
        attempt = Task { [weak self, delays = services.reconnectDelays, first = usedDelays] in
            var last = ConnectionFailure.unreachable(host: "", detail: "")
            for (index, delay) in delays.enumerated().dropFirst(first) {
                guard let self, self.generation == generation else { return }
                self.usedDelays = index + 1
                self.phase = .reconnecting(attempt: index + 1)
                do { try await Task.sleep(for: delay) } catch { return }
                guard self.generation == generation else { return }
                do throws(ConnectionFailure) {
                    self.adopt(try await self.open(automatic: true, generation: generation))
                    return
                } catch {
                    guard self.generation == generation else { return }
                    last = self.login.automaticFailure ?? error
                    if !SessionModel.isWorthRetrying(last) { break }
                }
            }
            guard let self, self.generation == generation else { return }
            self.attempt = nil
            self.phase = .failed(last)
            // Když jde jen o síť, zkusí se to znovu po návratu do aplikace.
            if !SessionModel.isWorthRetrying(last) { self.forgetIfTemporary() }
        }
    }

    private func detachShell() -> (SSHConnection?, SSHShell?) {
        outgoing?.finish()
        outgoing = nil
        for task in tasks { task.cancel() }
        tasks = []
        defer {
            connection = nil
            shell = nil
            title = nil
        }
        return (connection, shell)
    }

    static func failure(_ error: SSHConnectionError, host: String) -> ConnectionFailure {
        switch error {
        case .unreachable(.localNetworkDenied): .localNetworkDenied
        case .unreachable(.timedOut): .timedOut(phase: .reachingHost)
        case .unreachable(let error): .unreachable(host: host, detail: error.explanation)
        case .hostKeyRejected: .hostKeyRejected(host: host)
        case .authenticationFailed: .authenticationFailed(detail: nil)
        case .cancelled: .cancelled
        // Sem patří i server, který spojení přijme a hned zavře, třeba když se zrovna spouští.
        case .failed(let detail): .unreachable(host: host, detail: detail)
        }
    }

    /// Návrat z pozadí. Pokusy o obnovení mohly vypršet, zatímco aplikace neměla síť.
    public func enterForeground() {
        if case .failed(let failure) = phase, hasBeenConnected, SessionModel.isWorthRetrying(failure) {
            usedDelays = 0
            reconnect()
        }
    }
}
