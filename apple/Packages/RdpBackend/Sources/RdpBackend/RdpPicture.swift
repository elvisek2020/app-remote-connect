import RemoteDesktopCore
import RemoteRDP

/// Jak Windows posílají obraz.
public enum RdpGraphics: Sendable, CaseIterable {
    /// Jako dosud.
    case classic
    /// Grafický kanál bez H.264.
    case pipeline
    /// Grafický kanál s H.264. Kde ho systém neumí, je to totéž jako `pipeline`.
    case h264

    var code: UInt32 {
        switch self {
        case .classic: UInt32(RDP_GRAPHICS_CLASSIC)
        case .pipeline: UInt32(RDP_GRAPHICS_PIPELINE)
        case .h264: UInt32(RDP_GRAPHICS_H264)
        }
    }
}

/// Složka, kterou Windows uvidí jako disk RemoteApps.
public struct RdpSharedFolder: Sendable {
    public let path: String
    /// Drží k ní přístup, dokud s ní pracuje vlákno knihovny.
    let access: any Sendable

    public init(path: String, access: any Sendable) { (self.path, self.access) = (path, access) }
}

/// Měření jednoho spojení od jeho začátku. Po konci platí poslední hodnoty.
public struct RdpMeasurement: Sendable, Equatable {
    public enum Encoding: Sendable { case classic, pipeline, h264 }
    public enum Folder: Sendable {
        /// Nesdílí se, nebo o ní Windows ještě nerozhodly.
        case undecided
        case shared
        /// Nejde otevřít, nebo ji Windows odmítly. Relace běží bez ní.
        case failed
    }

    public var receivedBytes: UInt64 = 0
    /// Čím přišla poslední změna obrazu. Nil, dokud žádná nepřišla.
    public var encoding: Encoding?
    public var folder = Folder.undecided

    public init() {}

    init(_ raw: RdpStatistics) {
        receivedBytes = raw.received_bytes
        encoding = switch raw.encoding {
        case UInt32(RDP_ENCODING_CLASSIC): .classic
        case UInt32(RDP_ENCODING_PIPELINE): .pipeline
        case UInt32(RDP_ENCODING_H264): .h264
        default: nil
        }
        folder = switch raw.folder {
        case UInt32(RDP_FOLDER_SHARED): .shared
        case UInt32(RDP_FOLDER_FAILED): .failed
        default: .undecided
        }
    }
}

/// Relace, která o sobě řekne, co přenesla.
public protocol RdpMeasuring: RemoteSession {
    var measurement: RdpMeasurement { get }
}
