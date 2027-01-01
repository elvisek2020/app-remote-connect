import Foundation
import RdpBackend
import RemoteDesktopCore
import Synchronization

/// Jak Windows posílají obraz. Volba platí pro celé zařízení, hodnota se ukládá.
public enum WindowsPicture: String, Sendable, CaseIterable {
    case classic, pipeline, h264

    var graphics: RdpGraphics {
        switch self {
        case .classic: .classic
        case .pipeline: .pipeline
        case .h264: .h264
        }
    }
}

/// Co relace přenesla, tak jak to jde zrovna přečíst.
public struct PictureCounters: Sendable {
    /// Spojení a displej, pro které se počítají snímky. Po změně začínají jinde.
    struct Source: Hashable, Sendable {
        let connection: Int, display: DisplayID
    }

    let source: Source
    let frames: UInt64
    /// Od připojení uživatelem, tedy i před výpadky, po kterých se spojení obnovilo samo.
    let receivedBytes: UInt64
    let encoding: String?
    let size: PixelSize
}

/// Měření obrazu jako jeden řádek textu.
public struct PictureMeter {
    private var last: (counters: PictureCounters, time: ContinuousClock.Instant)?

    public init() {}

    /// Údaje za sekundu jsou průměr od předchozího čtení, proto číst zhruba každou sekundu. Napoprvé ještě není s čím srovnat.
    public mutating func read(_ now: PictureCounters, at time: ContinuousClock.Instant = .now) -> String? {
        defer { last = (now, time) }
        guard let last else { return nil }
        let seconds = max(0.001, (time - last.time) / .seconds(1))
        let frames = now.source == last.counters.source && now.frames >= last.counters.frames ? "\(Int((Double(now.frames - last.counters.frames) / seconds).rounded())) sn./s" : nil
        let received = now.receivedBytes - min(now.receivedBytes, last.counters.receivedBytes)
        return [
            frames, "\(Self.size(UInt64(Double(received) / seconds)))/s", "celkem \(Self.size(now.receivedBytes))", now.encoding, "\(now.size.width) × \(now.size.height)",
        ].compactMap(\.self).joined(separator: " · ")
    }

    private static func size(_ bytes: UInt64) -> String {
        // Nulu by systém vypsal v bajtech, i když mezi jednotkami nejsou.
        bytes == 0 ? "0 kB" : Int64(clamping: bytes).formatted(.byteCount(style: .decimal, allowedUnits: [.kb, .mb, .gb], spellsOutZero: false).locale(Locale(identifier: "cs_CZ")))
    }
}

extension RdpMeasurement.Encoding {
    var text: String {
        switch self {
        case .classic: "běžný obraz"
        case .pipeline: "grafický kanál"
        case .h264: "H.264"
        }
    }
}

/// Přijaté bajty. Přičítají je vlákna spojení.
final class ByteCounter: Sendable {
    private let count = Atomic<UInt64>(0)
    var value: UInt64 { count.load(ordering: .relaxed) }
    func add(_ bytes: UInt64) { count.add(bytes, ordering: .relaxed) }
}

/// Spojení k počítači, které navíc počítá přijatá data. Jinak nic nemění.
struct MeteredTransport: TransportProvider {
    let base: any TransportProvider
    let received: ByteCounter

    var peer: Endpoint { base.peer }
    var isTunnelled: Bool { base.isTunnelled }
    var supportsDatagrams: Bool { base.supportsDatagrams }

    func openStream(port: UInt16) async throws -> any ByteStream { Stream(base: try await base.openStream(port: port), received: received) }
    func openDatagramChannel(_ options: DatagramOptions) async throws -> any DatagramChannel {
        Channel(base: try await base.openDatagramChannel(options), received: received)
    }

    private struct Stream: ByteStream {
        let base: any ByteStream
        let received: ByteCounter

        func read(upTo maxLength: Int) async throws -> Data? {
            let data = try await base.read(upTo: maxLength)
            if let data { received.add(UInt64(data.count)) }
            return data
        }

        func write(_ data: Data) async throws { try await base.write(data) }
        func close() async { await base.close() }
        var isMetered: Bool? { base.isMetered }
    }

    private struct Channel: DatagramChannel {
        let base: any DatagramChannel
        let received: ByteCounter

        var localPort: UInt16 { base.localPort }
        func start(onReceive: @escaping @Sendable (Datagram) -> Void, onClose: @escaping @Sendable (TransportError?) -> Void) {
            base.start(onReceive: { [received] datagram in
                received.add(UInt64(datagram.payload.count))
                onReceive(datagram)
            }, onClose: onClose)
        }
        func send(_ payload: Data) { base.send(payload) }
        func close() { base.close() }
    }
}
