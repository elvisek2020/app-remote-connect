// RemoteApps: náhradní Mac na 127.0.0.1. Skript `ScriptedMac` tu mluví přes skutečné TCP, aby šlo
// vyzkoušet klienta pro Windows. Spouští ho testing/mac/serve.sh; v běžných testech se přeskočí.

@testable import ARDProtocol
@testable import AppleScreenSharing
import CoreVideo
import CryptoKit
import Darwin
import Foundation
import RemoteDesktopCore
import RemoteDesktopTransport
import Synchronization
import Testing

// MARK: - Nastavení

private enum StandIn {
    static let environment = ProcessInfo.processInfo.environment

    static func text(_ name: String) -> String? {
        environment["REMOTEAPPS_STANDIN_\(name)"].flatMap { $0.isEmpty ? nil : $0 }
    }

    static func number(_ name: String, _ fallback: Int, in range: ClosedRange<Int>) throws -> Int {
        guard let text = text(name) else { return fallback }
        guard let value = Int(text), range.contains(value) else { throw Problem("REMOTEAPPS_STANDIN_\(name) musí být číslo \(range)") }
        return value
    }

    static func scenario(_ name: String) throws -> Scenario {
        guard let scenario = Scenario(rawValue: name) else {
            throw Problem("neznámý scénář \(name); jsou: \(Scenario.allCases.map(\.rawValue).joined(separator: ", "))")
        }
        return scenario
    }

    struct Problem: Error, CustomStringConvertible {
        var description: String
        init(_ description: String) { self.description = description }
    }

    enum Scenario: String, CaseIterable {
        case normal
        case wrongProof = "wrong-proof"
        case noSRP = "no-srp"
        case stripped
        case close, reset, silent
        case wrongVersion = "wrong-version"
        case refused
    }
}

/// Zápis toho, co klient udělal: jeden objekt JSON na řádek.
private final class Journal: Sendable {
    private let file: Mutex<FileHandle?>
    private let started = ContinuousClock.now

    init(path: String?) throws {
        guard let path else {
            file = Mutex(nil)
            return
        }
        guard FileManager.default.createFile(atPath: path, contents: nil, attributes: [.posixPermissions: 0o600]) else {
            throw StandIn.Problem("záznam \(path) nejde vytvořit")
        }
        file = Mutex(try FileHandle(forWritingTo: URL(fileURLWithPath: path)))
    }

    func write(_ event: String, connection: Int? = nil, _ fields: [String: Any] = [:]) {
        var line = fields
        line["event"] = event
        line["connection"] = connection
        line["ms"] = Int((ContinuousClock.now - started) / .milliseconds(1))
        guard let data = try? JSONSerialization.data(withJSONObject: line, options: [.sortedKeys, .withoutEscapingSlashes]) else { return }
        file.withLock { try? $0?.write(contentsOf: data + Data("\n".utf8)) }
    }
}

// MARK: - Plocha

/// Co je na obrazovkách Macu. Společné pro všechna spojení; mění se příkazy.
private struct Desktop {
    var width: Int
    var height: Int
    var screens: Int
    var scale: Int
    var keyboard: String
    var isSecure = false
    var isLocked = false
    /// Kreslí se místo vzorku čtyři obdélníky zachycené na skutečném Macu (jen Adaptive).
    var wantsCapture: Bool
    var showsCapture: Bool { wantsCapture && width * screens >= 2048 }
    /// Schránka Macu: typ a obsah. Prázdný obsah je značka, třeba org.nspasteboard.ConcealedType.
    var pasteboard: [(name: String, data: Data)] = []

    static let firstScreen: UInt32 = 77

    func framebuffer(selecting screen: UInt32?) -> (left: Int, width: Int) {
        guard let screen else { return (0, width * screens) }
        return (Int(screen - Self.firstScreen) * width, width)
    }

    func hasScreen(_ id: UInt32) -> Bool { (Self.firstScreen..<(Self.firstScreen + UInt32(screens))).contains(id) }

    func layout(selecting screen: UInt32?) -> Data {
        var payload = WireWriter()
        payload.u16(5)
        for value in [width * screens / scale, height / scale, framebuffer(selecting: screen).width, height] { payload.u16(UInt16(value)) }
        payload.u32(screen ?? .max)
        payload.u32((isLocked ? [.onConsole, .lockScreen] : DisplayLayout.Flags.onConsole).rawValue)
        payload.u16(UInt16(screens))
        for index in 0..<screens {
            payload.f64(Double(scale))
            payload.f64(1)
            payload.u32(Self.firstScreen + UInt32(index))
            for divisor in [scale, 1] {
                for edge in [0, index * width, height, (index + 1) * width] { payload.i16(Int16(edge / divisor)) }
            }
            payload.u32(index == 0 ? DisplayLayout.Screen.Flags.main.rawValue : 0)
            payload.zeros(16)
        }
        return payload.data
    }

    var pasteboardArchive: Data {
        var writer = WireWriter()
        writer.u32(UInt32(pasteboard.count))
        for (name, data) in pasteboard {
            writer.u32(UInt32(name.utf8.count))
            writer.bytes(name.utf8)
            writer.zeros(8)
            writer.u32(UInt32(data.count))
            writer.bytes(data)
        }
        return writer.data
    }
}

// MARK: - Jedno spojení

/// Mac za jedním spojením: co odpovídá na zprávy a co z nich zapisuje. Zprávy přicházejí z úlohy
/// skriptu, příkazy a překreslování z jiných, proto zámek; drží i pořadí společného proudu deflate.
private final class Viewer: @unchecked Sendable {
    let number: Int
    private let journal: Journal
    private let desktop: @Sendable () -> Desktop
    private let lock = NSLock()

    private weak var mac: ScriptedMac?
    private var shown: Desktop
    private var hasLayout = false
    private var listed: Set<Int32> = []
    private var isAdaptive = false
    private var needsTables = true
    private var isArmed = false
    private var hasPicture = false
    private var selection: UInt32?
    private let deflater = DeflateStream(level: 1)
    private var sentCursors: Set<UInt32> = []
    private var loginsWritten = 0
    private var weakLoginWritten = false
    private var preludeWritten = false
    private var sealedSeen = 0
    private var step = 0
    private var marker: PixelRect?
    /// Překreslení z doby, kdy si klient o změny neříkal; Mac by mu je poslal, jakmile si řekne.
    private var waiting: [(rect: PixelRect, generation: Int)] = []

    /// Kdy viewer poprvé promluvil v šifrované relaci.
    private(set) var sessionBegan: ContinuousClock.Instant? {
        get { began.withLock { $0 } }
        set { began.withLock { $0 = newValue } }
    }
    private let began = Mutex<ContinuousClock.Instant?>(nil)

    init(number: Int, journal: Journal, desktop: @escaping @Sendable () -> Desktop) {
        self.number = number
        self.journal = journal
        self.desktop = desktop
        shown = desktop()
    }

    func attach(_ mac: ScriptedMac) { lock.withLock { self.mac = mac } }

    private func note(_ event: String, _ fields: [String: Any] = [:]) { journal.write(event, connection: number, fields) }

    // MARK: Záznam

    /// Přihlášení a zprávy před šifrováním skript jen ukládá; tady se jednou přepíšou do záznamu.
    func noteLogin() { lock.withLock { noteLoginLocked() } }

    private func noteLoginLocked() {
        guard let record = mac?.record.withLock({ $0 }) else { return }
        for login in record.srpLogins.dropFirst(loginsWritten) {
            note("login", ["type": 36, "user": login.username, "accepted": login.proofAccepted])
        }
        loginsWritten = record.srpLogins.count
        // Slabší přihlášení klient nesmí použít nikdy; heslo z něj se nezapisuje.
        if !weakLoginWritten, !record.logins.isEmpty {
            weakLoginWritten = true
            note("login", ["type": 30, "user": record.logins[0].username])
        }
        if record.isEncrypted, !preludeWritten {
            preludeWritten = true
            note("prelude", ["messages": record.prelude.map { message -> String in
                switch message {
                case .framed(let type, let length): type == ClientMessageType.viewerInfo ? "viewerInfo" : "0x\(String(type, radix: 16)):\(length)"
                case .mode(let mode): "mode:\(mode)"
                case .autoPasteboard: "autoPasteboard"
                case .encryption(let command): "encryption:\(command)"
                default: "other"
                }
            }])
        }
    }

    private func write(_ message: ScriptedMac.Received) {
        let sealed: ScriptedMac.SealedInput? = mac?.record.withLock { record in
            defer { sealedSeen = record.sealedInput.count }
            return record.sealedInput.count > sealedSeen ? record.sealedInput.last : nil
        }
        func input(_ fields: [String: Any]) -> [String: Any] {
            var fields = fields
            fields["sealed"] = sealed != nil
            if let sealed {
                fields["flags"] = Int(sealed.flags)
                fields["elapsedUs"] = Int(sealed.elapsedMicroseconds)
                fields["block"] = hex(sealed.block)
            }
            return fields
        }
        switch message {
        case .setPixelFormat: note("pixelFormat")
        case .encodings(let list): note("encodings", ["list": list.map { Int($0) }, "picture": isAdaptive ? "adaptive" : "zlib"])
        case .updateRequest(let incremental, let x, let y, let width, let height):
            note("updateRequest", ["incremental": incremental, "x": x, "y": y, "width": width, "height": height])
        case .autoUpdate(let interval, let width, let height):
            note("autoUpdate", ["on": interval != .max, "intervalUs": Int(interval), "width": width, "height": height])
        case .setDisplay(let id): note("setDisplay", ["display": id.map { Int($0) as Any } ?? NSNull()])
        case .key(let keysym, let isDown): note("key", input(["keysym": Int(keysym), "down": isDown]))
        case .pointer(let mask, let x, let y): note("pointer", input(["mask": Int(mask), "x": x, "y": y]))
        case .event(let kind, let message): note("gesture", ["kind": Int(kind), "message": hex(message)])
        case .pasteboardFetch(let token): note("pasteboardFetch", ["token": Int(token)])
        case .pasteboard(let data): notePasteboard(data)
        case .mode(let mode): note("mode", ["mode": Int(mode)])
        case .autoPasteboard: note("autoPasteboard")
        case .framed(let type, let length): note("message", ["type": Int(type), "length": length])
        default: note("unexpected", ["message": String(String(describing: message).prefix { $0 != "(" })])
        }
    }

    /// Ze schránky se zapisují jen typy, délky a otisky, nikdy obsah.
    private func notePasteboard(_ data: PasteboardData) {
        do {
            let items = try PasteboardArchive.items(from: data)
            note("pasteboard", ["token": Int(data.token), "items": items.map { item in
                item.representations.sorted { $0.key < $1.key }.map { name, data in
                    ["type": name, "length": data.count, "sha256": hex(Data(SHA256.hash(data: data)))] as [String: Any]
                }
            }])
        } catch {
            note("pasteboard", ["token": Int(data.token), "unreadable": true])
        }
    }

    private func hex(_ data: Data) -> String { data.map { String(format: "%02x", $0) }.joined() }

    // MARK: Odpovědi

    /// Zpráva relace dřív, než ji uvidí skript. True: je vyřízená tady.
    func handle(_ mac: ScriptedMac, _ message: ScriptedMac.Received) -> Bool {
        lock.withLock {
            noteLoginLocked()
            if sessionBegan == nil { sessionBegan = .now }
            if case .encodings(let list) = message {
                let first = list.first { $0 == Encoding.zlib.rawValue || $0 == Encoding.appleAdaptive.rawValue }
                let wasAdaptive = isAdaptive
                isAdaptive = first == Encoding.appleAdaptive.rawValue
                if isAdaptive, !wasAdaptive { needsTables = true }
                listed = Set(list)
            }
            write(message)
            switch message {
            case .encodings:
                if !hasLayout { sendLayout() }
            case .updateRequest(incremental: false, _, _, _, _):
                sendWholePicture()
            case .autoUpdate(let interval, _, _):
                isArmed = interval != .max
                guard isArmed, hasPicture else { break }
                for change in waiting { paint(change.rect, generation: change.generation) }
                waiting = []
            case .setDisplay(let id):
                guard id != selection, id.map(shown.hasScreen) ?? true else { break }
                selection = id
                sendLayout()
            case .pasteboardFetch(let token):
                sendPasteboard(token: token)
            case .updateRequest:
                break
            default:
                return false
            }
            return true
        }
    }

    private func rectangle(x: Int = 0, y: Int = 0, width: Int = 0, height: Int = 0, _ encoding: Encoding, _ body: Data) -> Data {
        var writer = WireWriter(capacity: 12 + body.count)
        for value in [x, y, width, height] { writer.u16(UInt16(value)) }
        writer.i32(encoding.rawValue)
        writer.bytes(body)
        return writer.data
    }

    private func counted32(_ body: Data) -> Data {
        var writer = WireWriter(capacity: 4 + body.count)
        writer.u32(UInt32(body.count))
        writer.bytes(body)
        return writer.data
    }

    private func counted16(_ body: Data) -> Data {
        var writer = WireWriter(capacity: 2 + body.count)
        writer.u16(UInt16(body.count))
        writer.bytes(body)
        return writer.data
    }

    private func update(_ rectangles: [Data]) {
        guard !rectangles.isEmpty else { return }
        var writer = WireWriter()
        writer.u16(0)
        writer.u16(UInt16(rectangles.count))
        for rectangle in rectangles { writer.bytes(rectangle) }
        mac?.send(writer.data)
    }

    /// Mac posílá jen to, co klient vyjmenoval, a s novým rozložením přestane sám překreslovat.
    private func sendLayout() {
        guard listed.contains(Encoding.appleDisplayLayout.rawValue) else { return }
        hasLayout = true
        isArmed = false
        marker = nil
        update([rectangle(.appleDisplayLayout, counted16(shown.layout(selecting: selection)))])
    }

    private func sendWholePicture() {
        guard hasLayout else { return }
        let size = shown.framebuffer(selecting: selection)
        marker = nil
        if shown.showsCapture, isAdaptive {
            update(Self.capture.map { rectangle(x: $0.rect.x, y: $0.rect.y, width: $0.rect.width, height: $0.rect.height, .appleAdaptive, counted32($0.body)) })
        } else {
            update([picture(PixelRect(x: 0, y: 0, width: size.width, height: shown.height), generation: 0)])
        }
        if !hasPicture {
            hasPicture = true
            sendCursor(1)
            sendKeyboard()
            announcePasteboard()
        }
    }

    /// Barva vzorku je na `ScriptedMac.pixel`, x se počítá přes celou plochu (i při jednom vybraném displeji).
    private func picture(_ rect: PixelRect, generation: Int) -> Data {
        if isAdaptive {
            if needsTables {
                needsTables = false
                update([rectangle(.appleAdaptive, counted32(Data([2] + [UInt8](repeating: 16, count: 128))))])
            }
            let body = Self.flatTiles(count: ((rect.width + 7) / 8) * ((rect.height + 7) / 8), grey: UInt8(truncatingIfNeeded: 255 &- generation &* 40))
            return rectangle(x: rect.x, y: rect.y, width: rect.width, height: rect.height, .appleAdaptive, counted32(body))
        }
        let left = shown.framebuffer(selecting: selection).left
        var raw = Data(count: rect.width * rect.height * 4)
        raw.withUnsafeMutableBytes { buffer in
            var output = buffer.baseAddress!.assumingMemoryBound(to: UInt32.self)
            var y = rect.y
            while y < rect.y + rect.height {
                let green = UInt32(truncatingIfNeeded: y &* 5 &+ 1) & 0xff
                var x = left + rect.x
                let end = x + rect.width
                while x < end {
                    let blue = UInt32(truncatingIfNeeded: x &* 3 &+ generation &* 40) & 0xff
                    output.pointee = 0xff00_0000 | (UInt32(truncatingIfNeeded: x ^ y) & 0xff) << 16 | green << 8 | blue
                    output += 1
                    x += 1
                }
                y += 1
            }
        }
        return rectangle(x: rect.x, y: rect.y, width: rect.width, height: rect.height, .zlib, counted32(deflater.chunk(raw)))
    }

    /// Úplný obraz Adaptive z dlaždic jedné šedi: příkaz 4 (jednobarevná dlaždice) pro všechny,
    /// první barvu čte, ostatní ji opakují.
    private static func flatTiles(count: Int, grey: UInt8) -> Data {
        var bytes = Data()
        var held = 0
        var window: UInt32 = 0
        func put(_ value: Int, _ width: Int) {
            for bit in (0..<width).reversed() {
                window = window << 1 | UInt32(value >> bit & 1)
                held += 1
                if held == 8 {
                    bytes.append(UInt8(window & 0xff))
                    held = 0
                }
            }
        }
        func finish() {
            put(0x6d, 8)
            if held > 0 { put(0, 8 - held) }
        }
        put(0, 1)
        put(4, 3)
        switch count {
        case 1: put(0, 1)
        case ..<17:
            put(1, 1)
            put(count - 2, 4)
        default:
            put(0b11111, 5)
            var rest = count - 17
            repeat {
                put(rest & 0x7f | (rest > 0x7f ? 0x80 : 0), 8)
                rest >>= 7
            } while rest > 0
        }
        finish()
        let offset = 6 + bytes.count
        put(0, 2)
        put(Int(grey), 8)
        put(0b100000_100000, 12)
        for _ in 1..<max(1, count) { put(0b01, 2) }
        finish()
        return Data([0, 3, 5, UInt8(offset >> 16), UInt8(offset >> 8 & 0xff), UInt8(offset & 0xff)]) + bytes
    }

    /// Obdélníky ze skutečného Macu; poloha je v názvu souboru (viz AdaptiveCaptureTests).
    private static let capture: [(rect: PixelRect, body: Data)] = {
        let folder = URL(fileURLWithPath: #filePath).deletingLastPathComponent().deletingLastPathComponent()
            .appending(path: "ARDProtocolTests/Fixtures/adaptive")
        let files = (try? FileManager.default.contentsOfDirectory(at: folder, includingPropertiesForKeys: nil)) ?? []
        return files.sorted { $0.lastPathComponent < $1.lastPathComponent }.compactMap { file in
            let numbers = file.deletingPathExtension().lastPathComponent.split(separator: "-").suffix(4).compactMap { Int($0) }
            guard numbers.count == 4, let body = try? Data(contentsOf: file) else { return nil }
            return (PixelRect(x: numbers[0], y: numbers[1], width: numbers[2], height: numbers[3]), body)
        }
    }()

    private func sendCursor(_ id: UInt32) {
        guard listed.contains(Encoding.appleCursorImage.rawValue) else { return }
        // Tvar 1 je trojúhelník 12 × 18, tvar 2 svislá čárka 9 × 18. Podruhé stačí číslo z mezipaměti.
        let (width, height, hotspot) = id == 1 ? (12, 18, (1, 2)) : (9, 18, (4, 9))
        var writer = WireWriter()
        writer.u32(id)
        guard sentCursors.insert(id).inserted else {
            writer.u32(0)
            update([rectangle(.appleCursorImage, writer.data)])
            return
        }
        var pixels = Data()
        var alpha = Data()
        for y in 0..<height {
            for x in 0..<width {
                pixels.append(contentsOf: [UInt8(x * 10), UInt8(y * 10), 200, 0])
                alpha.append(id == 1 ? (x * 3 <= y * 2 ? 255 : 0) : (x == 4 ? 255 : x == 3 || x == 5 ? 128 : 0))
            }
        }
        writer.bytes(counted32(Deflate.compress(pixels + alpha)))
        update([rectangle(x: hotspot.0, y: hotspot.1, width: width, height: height, .appleCursorImage, writer.data)])
    }

    private func sendKeyboard() {
        guard listed.contains(Encoding.appleKeyboardSource.rawValue) else { return }
        let name = "com.apple.keylayout." + (shown.keyboard == "cs" ? "Czech" : "US")
        var body = WireWriter()
        body.u16(1)
        body.u32(shown.isSecure ? 1 : 0)
        body.u16(UInt16(name.utf8.count))
        body.bytes(name.utf8)
        update([rectangle(.appleKeyboardSource, counted16(body.data))])
    }

    /// O změně schránky Mac mluví jen s tím, kdo o to požádal před šifrováním.
    private func announcePasteboard() {
        guard !shown.pasteboard.isEmpty, let mac, mac.record.withLock({ $0.prelude.contains(.autoPasteboard) }) else { return }
        mac.sendStatus(MiscStatus.pasteboardChanged.rawValue)
    }

    private func sendPasteboard(token: UInt32) {
        let archive = shown.pasteboard.isEmpty ? Data() : shown.pasteboardArchive
        let compressed = Deflate.compressSyncFlushed(archive)
        var writer = WireWriter()
        writer.u8(ServerMessageType.pasteboardData)
        writer.zeros(3)
        writer.u32(token)
        writer.u32(UInt32(archive.count))
        writer.u32(UInt32(compressed.count))
        writer.bytes(compressed)
        mac?.send(writer.data)
    }

    // MARK: Příkazy a pohyb

    enum Change { case layout, keyboard, pasteboard }

    /// Plocha se změnila příkazem: pošle to, čeho se změna týká.
    func desktopChanged(_ change: Change) {
        lock.withLock {
            shown = desktop()
            guard hasLayout else { return }
            switch change {
            case .layout:
                if let current = selection, !shown.hasScreen(current) { selection = nil }
                sendLayout()
            case .keyboard: sendKeyboard()
            case .pasteboard: announcePasteboard()
            }
        }
    }

    func showCursor(_ id: UInt32) { lock.withLock { sendCursor(id) } }

    func movePointer(x: Int, y: Int) { lock.withLock { update([rectangle(x: x, y: y, .appleCursorPosition, Data())]) } }

    func sendStatus(_ status: UInt16) { lock.withLock { mac?.sendStatus(status) } }

    func bell() { lock.withLock { mac?.sendBell() } }

    func repaint(_ rect: PixelRect, generation: Int) {
        lock.withLock {
            if isArmed, hasPicture { paint(rect, generation: generation) } else { waiting.append((rect, generation)) }
        }
    }

    private func paint(_ rect: PixelRect, generation: Int) {
        if let rect = clipped(rect) { update([picture(rect, generation: generation)]) }
    }

    /// Další krok putujícího obdélníku: na starém místě vrátí vzorek, na novém nakreslí další.
    func moveMarker() {
        lock.withLock {
            guard isArmed, hasPicture, !shown.showsCapture else { return }
            let width = shown.framebuffer(selecting: selection).width
            step += 1
            let size = PixelSize(width: max(8, width / 8), height: max(8, shown.height / 8))
            let target = PixelRect(
                x: step * 16 % max(1, width - size.width), y: step * 8 % max(1, shown.height - size.height),
                width: size.width, height: size.height
            )
            guard let next = clipped(target) else { return }
            var parts: [Data] = []
            if let marker { parts.append(picture(marker, generation: 0)) }
            parts.append(picture(next, generation: step % 6 + 1))
            marker = next
            update(parts)
        }
    }

    /// Ořízne obdélník na obraz; Adaptive umí jen celé dlaždice.
    private func clipped(_ rect: PixelRect) -> PixelRect? {
        let (width, height) = (shown.framebuffer(selecting: selection).width, shown.height)
        let unit = isAdaptive ? 8 : 1
        let left = min(max(0, rect.x), width) / unit * unit
        let top = min(max(0, rect.y), height) / unit * unit
        let right = min(width, (min(width, max(0, rect.x + rect.width)) + unit - 1) / unit * unit)
        let bottom = min(height, (min(height, max(0, rect.y + rect.height)) + unit - 1) / unit * unit)
        guard right > left, bottom > top else { return nil }
        return PixelRect(x: left, y: top, width: right - left, height: bottom - top)
    }
}

// MARK: - Sokety

/// Neblokující soket. Čtení a zápis čekají na vlastních frontách a po `stop` do 50 ms skončí,
/// takže se popisovač zavírá, až když ho nikdo nepoužívá.
private final class Socket: Sendable {
    let descriptor: Int32
    private let isStopped = Mutex(false)
    private let reading = DispatchQueue(label: "remoteapps.standin.read")
    private let writing = DispatchQueue(label: "remoteapps.standin.write")

    init(descriptor: Int32) {
        self.descriptor = descriptor
        var on: Int32 = 1
        setsockopt(descriptor, SOL_SOCKET, SO_NOSIGPIPE, &on, socklen_t(MemoryLayout<Int32>.size))
        setsockopt(descriptor, IPPROTO_TCP, TCP_NODELAY, &on, socklen_t(MemoryLayout<Int32>.size))
        _ = fcntl(descriptor, F_SETFL, fcntl(descriptor, F_GETFL) | O_NONBLOCK)
    }

    func stop() { isStopped.withLock { $0 = true } }

    /// Čeká na připravenost; false po `stop`.
    private func wait(for events: Int32) -> Bool {
        while !isStopped.withLock({ $0 }) {
            var entry = pollfd(fd: descriptor, events: Int16(events), revents: 0)
            if poll(&entry, 1, 50) > 0 { return true }
        }
        return false
    }

    func read() async -> Data? {
        await withCheckedContinuation { done in
            reading.async {
                var buffer = [UInt8](repeating: 0, count: 65536)
                while self.wait(for: POLLIN) {
                    let count = recv(self.descriptor, &buffer, buffer.count, 0)
                    if count > 0 { return done.resume(returning: Data(buffer[0..<count])) }
                    if count == 0 || (errno != EAGAIN && errno != EINTR) { break }
                }
                done.resume(returning: nil)
            }
        }
    }

    func write(_ data: Data) async -> Bool {
        await withCheckedContinuation { done in
            writing.async {
                var offset = 0
                while offset < data.count, self.wait(for: POLLOUT) {
                    let count = data.withUnsafeBytes { Darwin.send(self.descriptor, $0.baseAddress! + offset, data.count - offset, 0) }
                    if count > 0 { offset += count } else if errno != EAGAIN, errno != EINTR { break }
                }
                done.resume(returning: offset == data.count)
            }
        }
    }

    func finishWriting() { shutdown(descriptor, SHUT_WR) }

    func close(resetting: Bool) {
        if resetting {
            var linger = linger(l_onoff: 1, l_linger: 0)
            setsockopt(descriptor, SOL_SOCKET, SO_LINGER, &linger, socklen_t(MemoryLayout<Darwin.linger>.size))
        }
        Darwin.close(descriptor)
    }
}

/// Naslouchá jen na 127.0.0.1.
private struct Listener {
    let descriptor: Int32
    let port: UInt16

    init(port wanted: Int) throws {
        let descriptor = socket(AF_INET, SOCK_STREAM, 0)
        var on: Int32 = 1
        setsockopt(descriptor, SOL_SOCKET, SO_REUSEADDR, &on, socklen_t(MemoryLayout<Int32>.size))
        var address = sockaddr_in()
        address.sin_family = sa_family_t(AF_INET)
        address.sin_port = in_port_t(wanted).bigEndian
        address.sin_addr.s_addr = inet_addr("127.0.0.1")
        var length = socklen_t(MemoryLayout<sockaddr_in>.size)
        let status = withUnsafeMutablePointer(to: &address) { pointer in
            pointer.withMemoryRebound(to: sockaddr.self, capacity: 1) { address in
                bind(descriptor, address, length) == 0 && listen(descriptor, 16) == 0 && getsockname(descriptor, address, &length) == 0
            }
        }
        guard status else {
            let reason = String(cString: strerror(errno))
            Darwin.close(descriptor)
            throw StandIn.Problem("port \(wanted) nejde otevřít: \(reason)")
        }
        self.descriptor = descriptor
        port = UInt16(bigEndian: address.sin_port)
    }

    /// Další spojení, nebo nil, když do 50 ms žádné nepřišlo.
    func accept() async -> Socket? {
        await withCheckedContinuation { done in
            DispatchQueue.global().async {
                var entry = pollfd(fd: descriptor, events: Int16(POLLIN), revents: 0)
                guard poll(&entry, 1, 50) > 0 else { return done.resume(returning: nil) }
                let accepted = Darwin.accept(descriptor, nil, nil)
                done.resume(returning: accepted < 0 ? nil : Socket(descriptor: accepted))
            }
        }
    }
}

// MARK: - Server

private final class Server: Sendable {
    struct Session {
        let viewer: Viewer
        let socket: Socket
        var isSilent = false
        var resets = false
    }

    private let journal: Journal
    private let password: String
    private let reason: String
    private let delay: Duration
    private let repaint: Mutex<Duration?>
    private let desktop: Mutex<Desktop>
    private let scenario: Mutex<StandIn.Scenario>
    private let sessions = Mutex<[Int: Session]>([:])
    private let isStopping = Mutex(false)

    init(journal: Journal, password: String) throws {
        self.journal = journal
        self.password = password
        reason = StandIn.text("REASON") ?? "Příliš mnoho připojení."
        delay = .milliseconds(try StandIn.number("AFTER_MS", 1500, in: 0...600_000))
        let interval = try StandIn.number("REPAINT_MS", 0, in: 0...600_000)
        repaint = Mutex(interval > 0 ? .milliseconds(interval) : nil)
        scenario = Mutex(try StandIn.scenario(StandIn.text("SCENARIO") ?? "normal"))
        let captured = StandIn.text("PICTURE") == "captured"
        guard captured || [nil, "pattern"].contains(StandIn.text("PICTURE")) else { throw StandIn.Problem("REMOTEAPPS_STANDIN_PICTURE je pattern, nebo captured") }
        var start = Desktop(
            width: try StandIn.number("WIDTH", captured ? 2048 : 1280, in: (captured ? 2048 : 64)...8192),
            height: try StandIn.number("HEIGHT", captured ? 64 : 800, in: 64...8192),
            screens: try StandIn.number("SCREENS", 1, in: 1...2), scale: try StandIn.number("SCALE", 2, in: 1...2),
            keyboard: StandIn.text("KEYBOARD") ?? "us", wantsCapture: captured
        )
        guard ["us", "cs"].contains(start.keyboard) else { throw StandIn.Problem("REMOTEAPPS_STANDIN_KEYBOARD je us, nebo cs") }
        if let text = StandIn.text("PASTEBOARD") { start.pasteboard = [("public.utf8-plain-text", Data(text.utf8))] }
        desktop = Mutex(start)
    }

    var scenarioName: String { scenario.withLock { $0.rawValue } }
    var stops: Bool { isStopping.withLock { $0 } }

    func stop() {
        isStopping.withLock { $0 = true }
        sessions.withLock { $0.values.forEach { $0.socket.stop() } }
    }

    private func end(_ number: Int, resetting: Bool) {
        journal.write("ending", connection: number, ["reset": resetting])
        sessions.withLock { sessions in
            sessions[number]?.resets = resetting
            sessions[number]?.socket.stop()
        }
    }

    private func silence(_ number: Int) {
        journal.write("silent", connection: number)
        sessions.withLock { $0[number]?.isSilent = true }
    }

    // MARK: Spojení

    func serve(_ socket: Socket, number: Int) async {
        let scenario = scenario.withLock { $0 }
        let screen = desktop.withLock { $0 }
        let viewer = Viewer(number: number, journal: journal) { [self] in desktop.withLock { $0 } }
        sessions.withLock { $0[number] = Session(viewer: viewer, socket: socket) }
        if stops { socket.stop() }
        journal.write("connected", connection: number, ["scenario": scenario.rawValue])

        var options = ScriptedMac.Options()
        options.password = password
        options.name = "Zkušební Mac"
        options.width = screen.framebuffer(selecting: nil).width
        options.height = screen.height
        options.securityTypes = scenario == .noSRP ? [30, 33, 35] : [30, 33, 35, 36]
        // Jako macOS 15.6: typ přihlášení a první zpráva SRP musí přijít jedním zápisem.
        options.loopsOnAMisreadFirstMessage = true
        options.forgesSRPProof = scenario == .wrongProof
        options.stripsSetEncryption = scenario == .stripped
        if scenario == .wrongVersion { options.version = "RFB 003.008\n" }
        if scenario == .refused { options.refusal = reason }
        options.takesOver = { [weak viewer] mac, message in viewer?.handle(mac, message) ?? false }

        let received = Mutex(0)
        let (near, far) = PipeStream.pair()
        let mac = ScriptedMac(stream: far, options: options)
        viewer.attach(mac)

        await withTaskGroup(of: Void.self) { group in
            group.addTask { [self] in
                var problem: String?
                do {
                    try await mac.run()
                } catch ScriptedMac.Failure.viewerHungUp {
                    // Klient odešel uprostřed přihlášení; u scénářů s chybou je to správně.
                } catch {
                    problem = "\(error)"
                }
                viewer.noteLogin()
                let record = mac.record.withLock { $0 }
                if record.misreadFirstMessage { journal.write("misreadFirstMessage", connection: number) }
                await far.close()
                var fields: [String: Any] = ["encrypted": record.isEncrypted]
                fields["error"] = problem
                journal.write("closed", connection: number, fields)
            }
            group.addTask {
                while let data = await socket.read() {
                    received.withLock { $0 += data.count }
                    try? await near.write(data)
                }
                await near.close()
            }
            group.addTask { [self] in
                while let chunk = try? await near.read(upTo: 65536) {
                    if sessions.withLock({ $0[number]?.isSilent }) == true { continue }
                    guard await socket.write(chunk) else { break }
                }
                // Co klient ještě pošle, se musí dočíst, jinak by zavření zahodilo i odeslané bajty.
                if sessions.withLock({ $0[number]?.resets }) != true { socket.finishWriting() }
                try? await Task.sleep(for: .milliseconds(500))
                socket.stop()
            }
            group.addTask { [self] in await pace(number, viewer: viewer, pipe: near, scenario: scenario) }
            await group.waitForAll()
        }
        let session = sessions.withLock { $0.removeValue(forKey: number) }
        socket.close(resetting: session?.resets ?? false)
        journal.write("disconnected", connection: number, ["received": received.withLock { $0 }])
    }

    /// Co se děje samo: zápis přihlášení, putující obdélník a konec podle scénáře.
    private func pace(_ number: Int, viewer: Viewer, pipe: PipeStream, scenario: StandIn.Scenario) async {
        var nextRepaint = ContinuousClock.now
        var isPending = [.close, .reset, .silent].contains(scenario)
        while await !pipe.isIncomingClosed {
            viewer.noteLogin()
            let now = ContinuousClock.now
            if isPending, let began = viewer.sessionBegan, now - began >= delay {
                isPending = false
                if scenario == .silent { silence(number) } else { end(number, resetting: scenario == .reset) }
            }
            // Klient, který nestíhá číst, další pohyb nedostane; roura by jinak rostla bez konce.
            let repaint = repaint.withLock { $0 }
            if let repaint, now >= nextRepaint, await pipe.availableCount() < 1 << 20 {
                nextRepaint = now + repaint
                viewer.moveMarker()
            }
            try? await Task.sleep(for: min(repaint ?? .milliseconds(20), .milliseconds(20)))
        }
    }

    // MARK: Příkazy

    func perform(_ line: String) {
        let words = line.split(separator: " ", maxSplits: 1).map(String.init)
        guard let name = words.first else { return }
        let text = words.count > 1 ? words[1] : ""
        let arguments = text.split(separator: " ").map(String.init)
        let numbers = arguments.compactMap { Int($0) }.filter { abs($0) <= 1 << 20 }
        let sessions = sessions.withLock { $0 }
        func change(_ kind: Viewer.Change, _ body: (inout Desktop) -> Void) {
            desktop.withLock { body(&$0) }
            for session in sessions.values { session.viewer.desktopChanged(kind) }
        }
        func copied(_ extra: [(name: String, data: Data)] = []) {
            change(.pasteboard) { $0.pasteboard = [("public.utf8-plain-text", Data(text.utf8))] + extra }
        }
        var isKnown = true
        switch (name, numbers.count) {
        case ("repaint", 4...5):
            let rect = PixelRect(x: numbers[0], y: numbers[1], width: numbers[2], height: numbers[3])
            for session in sessions.values { session.viewer.repaint(rect, generation: numbers.count > 4 ? numbers[4] : 1) }
        case ("size", 2) where (64...8192).contains(numbers[0]) && (64...8192).contains(numbers[1]):
            change(.layout) { ($0.width, $0.height) = (numbers[0], numbers[1]) }
        case ("screens", 1) where (1...2).contains(numbers[0]): change(.layout) { $0.screens = numbers[0] }
        case ("picture", _) where ["pattern", "captured"].contains(text): change(.layout) { $0.wantsCapture = text == "captured" }
        case ("move", 1) where (0...600_000).contains(numbers[0]): repaint.withLock { $0 = numbers[0] > 0 ? .milliseconds(numbers[0]) : nil }
        case ("lock", _): change(.layout) { $0.isLocked = true }
        case ("unlock", _): change(.layout) { $0.isLocked = false }
        case ("keyboard", _) where ["us", "cs"].contains(arguments.first):
            change(.keyboard) { ($0.keyboard, $0.isSecure) = (arguments[0], arguments.last == "secure") }
        case ("pasteboard", _): copied()
        case ("secret", _): copied([("org.nspasteboard.ConcealedType", Data())])
        case ("cursor", 1) where (1...2).contains(numbers[0]): sessions.values.forEach { $0.viewer.showCursor(UInt32(numbers[0])) }
        case ("pointer", 2) where numbers.allSatisfy { (0...0xffff).contains($0) }:
            sessions.values.forEach { $0.viewer.movePointer(x: numbers[0], y: numbers[1]) }
        case ("status", 1) where (0...0xffff).contains(numbers[0]): sessions.values.forEach { $0.viewer.sendStatus(UInt16(numbers[0])) }
        case ("bell", _): sessions.values.forEach { $0.viewer.bell() }
        case ("close", _): sessions.keys.forEach { end($0, resetting: false) }
        case ("reset", _): sessions.keys.forEach { end($0, resetting: true) }
        case ("silent", _): sessions.keys.forEach { silence($0) }
        case ("scenario", _):
            if let next = try? StandIn.scenario(text) { scenario.withLock { $0 = next } } else { isKnown = false }
        case ("stop", _): stop()
        default: isKnown = false
        }
        // Text příkazu může být obsah schránky, do záznamu patří jen jméno.
        journal.write("command", ["name": name, "ok": isKnown])
    }
}

@Suite struct StandInServer {
    @Test(.enabled(if: StandIn.text("PORT") != nil)) func standInServer() async throws {
        let port = try StandIn.number("PORT", 0, in: 0...65535)
        guard let password = StandIn.text("PASSWORD") else { throw StandIn.Problem("chybí REMOTEAPPS_STANDIN_PASSWORD") }
        let journal = try Journal(path: StandIn.text("RECORD"))
        let server = try Server(journal: journal, password: password)
        let owner = try StandIn.number("OWNER", 0, in: 0...Int(Int32.max))
        let deadline = ContinuousClock.now + .seconds(try StandIn.number("SECONDS", 600, in: 1...86400))
        let listener = try Listener(port: port)
        defer { Darwin.close(listener.descriptor) }
        journal.write("listening", ["port": Int(listener.port), "user": "tester", "scenario": server.scenarioName, "pid": Int(getpid())])

        var performed = 0
        var number = 0
        await withTaskGroup(of: Void.self) { group in
            while !server.stops {
                if let socket = await listener.accept() {
                    number += 1
                    group.addTask { [number] in await server.serve(socket, number: number) }
                }
                if let path = StandIn.text("COMMANDS"), let text = try? String(contentsOfFile: path, encoding: .utf8) {
                    // Poslední řádek platí, až když je dopsaný.
                    let lines = text.split(separator: "\n", omittingEmptySubsequences: false).dropLast()
                    for line in lines.dropFirst(performed) { server.perform(String(line)) }
                    performed = max(performed, lines.count)
                }
                if ContinuousClock.now >= deadline || StandIn.text("STOP").map(FileManager.default.fileExists(atPath:)) == true
                    || (owner > 0 && kill(pid_t(owner), 0) != 0 && errno == ESRCH) {
                    server.stop()
                }
            }
        }
        journal.write("stopped")
    }
}

// MARK: - Zkouška serveru klientem ve Swiftu

/// `serve.sh check`: skutečný klient přes TCP proti běžícímu serveru, scénáře přepíná příkazy.
@Suite(.serialized, .enabled(if: StandIn.text("CHECK") != nil), .timeLimit(.minutes(1))) struct StandInCheck {
    private let port = UInt16(StandIn.text("PORT") ?? "") ?? 0
    private let password = StandIn.text("PASSWORD") ?? ""

    private func journal(_ event: String) -> [[String: Any]] {
        let text = (try? String(contentsOfFile: StandIn.text("RECORD") ?? "", encoding: .utf8)) ?? ""
        return text.split(separator: "\n").compactMap { try? JSONSerialization.jsonObject(with: Data($0.utf8)) as? [String: Any] }
            .filter { $0["event"] as? String == event }
    }

    private func command(_ line: String) async throws {
        let before = journal("command").count
        let file = try FileHandle(forWritingTo: URL(fileURLWithPath: StandIn.text("COMMANDS") ?? ""))
        try file.seekToEnd()
        try file.write(contentsOf: Data((line + "\n").utf8))
        try file.close()
        await until("příkaz \(line)") { journal("command").count > before }
        #expect(journal("command").last?["ok"] as? Bool == true, "\(line)")
    }

    private func connection() async throws -> ARDConnection {
        var configuration = ARDConnection.Configuration()
        configuration.requiresSRP = true
        configuration.requiresEncryption = true
        return ARDConnection(stream: try await TCPByteStream.connect(to: Endpoint(host: "127.0.0.1", port: port)), configuration: configuration)
    }

    /// Přihlášení a rozložení; dál si o obraz říká test sám.
    private func opened() async throws -> ARDConnection {
        let connection = try await connection()
        let established = try await connection.handshake(username: "tester", password: password)
        #expect(established.isEncrypted && established.usedSecurityType == .srp && established.inputKey != nil)
        #expect(established.offeredSecurityTypes == [.diffieHellman, .rsa, .kerberos, .srp])
        #expect(established.serverInit.name == "Zkušební Mac")
        await connection.setPixelFormat(.bgrx)
        connection.send(ClientMessage.setEncodings(Encoding.standardFull))
        return connection
    }

    @Test func aNormalSessionShowsThePattern() async throws {
        try await command("scenario normal")
        let connection = try await opened()
        var layout: DisplayLayout?
        var seen: [String] = []
        let inflater = InflateStream()
        while !seen.contains("keyboard"), let event = try await connection.nextEvent() {
            guard case .rectangle(let rectangle) = event else { continue }
            switch rectangle.body {
            case .displayLayout(let value):
                layout = value
                connection.send(ClientMessage.framebufferUpdateRequest(incremental: false, x: 0, y: 0, width: 1280, height: 800))
                connection.send(ClientMessage.autoFramebufferUpdate(interval: .zero, width: 1280, height: 800))
            case .zlib(let chunk):
                let pixels = try inflater.inflate(chunk, expecting: 1280 * 800 * 4)
                for (x, y) in [(0, 0), (1279, 0), (0, 799), (1279, 799), (641, 333)] {
                    #expect(Array(pixels[((y * 1280 + x) * 4)..<((y * 1280 + x) * 4 + 4)]) == ScriptedMac.pixel(x: x, y: y, generation: 0))
                }
                seen.append("picture")
            case .cursorImage: seen.append("cursor")
            case .keyboardSource(let source):
                #expect(source.inputSourceID == "com.apple.keylayout.US")
                seen.append("keyboard")
            default: Issue.record("nečekaný obdélník \(rectangle.header.encoding)")
            }
        }
        #expect(layout?.framebufferWidth == 1280 && layout?.screens.map(\.id) == [77])
        #expect(seen == ["picture", "cursor", "keyboard"])
        await connection.close()
    }

    @Test(arguments: ["wrong-proof", "no-srp", "stripped", "wrong-version", "refused", "wrong-password"])
    func aLoginThatMustFailFails(scenario: String) async throws {
        try await command("scenario \(scenario == "wrong-password" ? "normal" : scenario)")
        let logins = journal("login").count
        let connection = try await connection()
        var failure: ARDError?
        do {
            _ = try await connection.handshake(username: "tester", password: scenario == "wrong-password" ? "wrong" : password)
        } catch {
            failure = error
        }
        await connection.close()
        switch (scenario, failure) {
        case ("wrong-proof", .serverNotAuthenticated), ("no-srp", .unsupported), ("stripped", .notEncrypted),
             ("wrong-version", .otherProtocol), ("wrong-password", .authenticationFailed): break
        case ("refused", .refused(let reason)): #expect(reason == "Příliš mnoho připojení.")
        default: Issue.record("\(scenario) skončil jako \(String(describing: failure))")
        }
        let reachesLogin = ["wrong-proof", "stripped", "wrong-password"].contains(scenario)
        if reachesLogin { await until("záznam přihlášení") { journal("login").count > logins } }
        #expect(journal("login").count == logins + (reachesLogin ? 1 : 0))
        // Kde se klient zastaví před přihlášením, smí odejít nanejvýš verze protokolu.
        if !reachesLogin {
            let number = journal("connected").last?["connection"] as? Int
            func ended() -> [String: Any]? { journal("disconnected").last { $0["connection"] as? Int == number } }
            await until("konec spojení") { ended() != nil }
            #expect(ended()?["received"] as? Int == (scenario == "wrong-version" ? 0 : 12))
        }
        if reachesLogin { #expect(journal("login").last?["accepted"] as? Bool == (scenario != "wrong-password")) }
    }

    @Test(arguments: ["close", "reset", "silent"]) func aSessionEndsHalfway(scenario: String) async throws {
        try await command("scenario \(scenario)")
        let connection = try await opened()
        let started = ContinuousClock.now
        let reading = Task { () -> String in
            do {
                while try await connection.nextEvent() != nil {}
                return "close"
            } catch ARDError.transport {
                return "reset"
            } catch {
                return "\(error)"
            }
        }
        if scenario == "silent" {
            await until("ticho") { journal("silent").last != nil }
            // Tep srdce chodí po 2 s, tady už nesmí přijít nic.
            try await Task.sleep(for: .milliseconds(2600))
            #expect(ContinuousClock.now - connection.lastReceivedAt > .milliseconds(2500))
            await connection.close()
            _ = await reading.value
        } else {
            #expect(await reading.value == scenario)
            #expect(ContinuousClock.now - started > .milliseconds(1000))
            await connection.close()
        }
        try await command("scenario normal")
    }

    /// Celá relace přes back end: dva displeje, výběr, Adaptive, překreslení, vstup a schránka oběma směry.
    @Test func aWholeSessionWorks() async throws {
        try await command("scenario normal")
        try await command("screens 2")
        var options = SessionOptions(mode: .require(.standard))
        options.quality = .full
        options.requiresEncryption = true
        let session = try await AppleScreenSharingBackend().connect(ConnectionRequest(
            options: options, transport: DirectTransportProvider(peer: Endpoint(host: "127.0.0.1", port: port)),
            prompts: StaticPromptHandler(username: "tester", password: password)
        ))
        #expect(session.layout.displays.map(\.id) == [DisplayID(77), DisplayID(78)])

        func shows(_ display: DisplayID, _ what: String, _ pixel: @escaping (Int, Int) -> [UInt8]) async {
            let frames = session.frames(for: display)
            for _ in 0..<20 {
                guard let frame = await frames.next() else { break }
                let matches = frame.surface.withUnsafeBuffer { buffer in
                    CVPixelBufferLockBaseAddress(buffer, .readOnly)
                    defer { CVPixelBufferUnlockBaseAddress(buffer, .readOnly) }
                    let base = CVPixelBufferGetBaseAddress(buffer)!.assumingMemoryBound(to: UInt8.self)
                    return stride(from: 0, to: frame.pixelSize.width * frame.pixelSize.height, by: 997).allSatisfy { index in
                        let (x, y) = (index % frame.pixelSize.width, index / frame.pixelSize.width)
                        let bytes = base + y * CVPixelBufferGetBytesPerRow(buffer) + x * 4
                        return [bytes[0], bytes[1], bytes[2]] == Array(pixel(x, y).prefix(3))
                    }
                }
                if matches { return }
            }
            Issue.record("displej \(display) neukázal \(what)")
        }
        await shows(DisplayID(78), "vzorek") { ScriptedMac.pixel(x: $0 + 1280, y: $1, generation: 0) }
        let configuration = try #require(session.capabilities.displayConfiguration.value)
        try await configuration.selectPhysicalDisplays(.single(DisplayID(78)))
        #expect(session.layout.displays.map(\.id) == [DisplayID(78)])
        await shows(DisplayID(78), "vzorek po výběru") { ScriptedMac.pixel(x: $0 + 1280, y: $1, generation: 0) }
        try await command("repaint 100 50 400 300 3")
        await shows(DisplayID(78), "překreslení") {
            ScriptedMac.pixel(x: $0 + 1280, y: $1, generation: (100..<500).contains($0) && (50..<350).contains($1) ? 3 : 0)
        }
        try await #require(session.capabilities.quality.value).setPreset(.adaptive)
        await shows(DisplayID(78), "Adaptive") { _, _ in [255, 255, 255] }
        try await command("repaint 80 40 160 80 2")
        await shows(DisplayID(78), "Adaptive po překreslení") { x, y in
            [UInt8](repeating: (80..<240).contains(x) && (40..<120).contains(y) ? 175 : 255, count: 3)
        }

        session.input.send(.key(KeyEvent(key: .leftOption, phase: .down)))
        session.input.send(.key(KeyEvent(key: .leftOption, phase: .up)))
        await until("klávesa") { journal("key").count >= 2 }
        #expect(journal("key").allSatisfy { $0["sealed"] as? Bool == true })

        let clipboard = try #require(session.capabilities.clipboard.value)
        var offers = clipboard.remoteOffers().makeAsyncIterator()
        try await command("secret žluťoučký kůň")
        let items = try await #require(await offers.next()).load()
        #expect(items.first?.representations["public.utf8-plain-text"] == Data("žluťoučký kůň".utf8))
        #expect(items.first?.representations["org.nspasteboard.ConcealedType"] == Data())
        let sent = Data("z klienta".utf8)
        try await clipboard.sendToRemote([ClipboardItem(representations: ["public.utf8-plain-text": sent])])
        await until("schránka") { !journal("pasteboard").isEmpty }
        let flavors = (journal("pasteboard").last?["items"] as? [[[String: Any]]])?.first
        #expect(flavors?.first?["sha256"] as? String == SHA256.hash(data: sent).map { String(format: "%02x", $0) }.joined())

        #expect(journal("setDisplay").last?["display"] as? Int == 78)
        #expect(journal("unexpected").isEmpty)
        await session.disconnect()
        try await command("screens 1")
    }

    /// Obdélníky ze skutečného Macu se přes server složí do stejného obrazu jako v AdaptiveCaptureTests.
    @Test func theCapturedPictureArrivesWhole() async throws {
        try await command("scenario normal")
        try await command("size 2048 64")
        try await command("picture captured")
        let connection = try await opened()
        connection.send(ClientMessage.setEncodings(Encoding.standardAdaptive))
        connection.send(ClientMessage.framebufferUpdateRequest(incremental: false, x: 0, y: 0, width: 2048, height: 64))
        var decoder = AdaptiveTileDecoder()
        decoder.resize(width: 2048, height: 64)
        var pixels = [UInt32](repeating: 0xff00_0000, count: 2048 * 64)
        var count = 0
        while count < 4, let event = try await connection.nextEvent() {
            guard case .rectangle(let rectangle) = event, case .adaptive(let body) = rectangle.body else { continue }
            let header = rectangle.header
            try pixels.withUnsafeMutableBufferPointer { buffer in
                _ = try decoder.decode([UInt8](body), x: Int(header.x), y: Int(header.y), width: Int(header.width), height: Int(header.height), onto: buffer)
            }
            count += 1
        }
        await connection.close()
        let digest = pixels.withUnsafeBytes { SHA256.hash(data: $0) }
        #expect(digest.map { String(format: "%02x", $0) }.joined() == "f39cbc17c9377392ebc929922f5dba500187ff331320e2884f513fe704ba2680")
        try await command("picture pattern")
        try await command("size 1280 800")
    }

    @Test func theMovingRectangleKeepsMoving() async throws {
        try await command("scenario normal")
        try await command("move 30")
        let connection = try await opened()
        connection.send(ClientMessage.framebufferUpdateRequest(incremental: false, x: 0, y: 0, width: 1280, height: 800))
        connection.send(ClientMessage.autoFramebufferUpdate(interval: .zero, width: 1280, height: 800))
        let inflater = InflateStream()
        var places: Set<UInt16> = []
        while places.count < 20, let event = try await connection.nextEvent() {
            guard case .rectangle(let rectangle) = event, case .zlib(let chunk) = rectangle.body else { continue }
            let header = rectangle.header
            let pixels = try inflater.inflate(chunk, expecting: Int(header.width) * Int(header.height) * 4)
            #expect((0...6).contains { Array(pixels.prefix(4)) == ScriptedMac.pixel(x: Int(header.x), y: Int(header.y), generation: $0) })
            places.insert(header.x)
        }
        #expect(places.count == 20)
        await connection.close()
        try await command("move 0")
    }

    /// Nikde v záznamu není heslo ani obsah schránky.
    @Test func theRecordHoldsNoSecrets() throws {
        let text = try String(contentsOfFile: StandIn.text("RECORD") ?? "", encoding: .utf8)
        #expect(!text.contains(password) && !text.contains("kůň") && !text.contains("z klienta"))
    }
}
