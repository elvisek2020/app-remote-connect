import CoreVideo
import Foundation
import RemoteDesktopCore

/// Celá plocha poskládaná z výřezů a snímky z ní. Používá ji jen vlákno relace.
final class Canvas {
    private(set) var size = PixelSize.zero
    private var pixels: UnsafeMutablePointer<UInt32>?
    private var snapshots = SnapshotBuffers()
    private var damage = DamageRegion()

    deinit { pixels?.deallocate() }

    func update(_ source: UnsafePointer<UInt32>, size: PixelSize, region: PixelRect) {
        if size != self.size || pixels == nil {
            pixels?.deallocate()
            pixels = .allocate(capacity: size.width * size.height)
            pixels?.initialize(repeating: 0xFF00_0000, count: size.width * size.height)
            self.size = size
            snapshots.removeAll()
            snapshots.noteChange(in: PixelRect(size: size))
            damage = .full(size)
        }
        guard let pixels, region.x >= 0, region.y >= 0, region.maxX <= size.width, region.maxY <= size.height else { return }
        for row in 0..<region.height {
            let from = source + row * region.width
            let to = pixels + (region.y + row) * size.width + region.x
            // Nejvyšší bajt je u RDP nula, pro obrazovku znamená neprůhlednost.
            for column in 0..<region.width { to[column] = from[column] | 0xFF00_0000 }
        }
        snapshots.noteChange(in: region)
        damage.add(region)
    }

    /// Neměnný snímek a co se v něm od minulého změnilo; `nil`, dokud jsou všechny buffery na obrazovce.
    func snapshot() -> (surface: CVReadOnlyPixelBuffer, damage: DamageRegion)? {
        guard let pixels, let snapshot = snapshots.buffer(for: PixelRect(size: size)),
              CVPixelBufferLockBaseAddress(snapshot.buffer, []) == kCVReturnSuccess
        else { return nil }
        let stride = CVPixelBufferGetBytesPerRow(snapshot.buffer)
        guard let base = CVPixelBufferGetBaseAddress(snapshot.buffer) else {
            CVPixelBufferUnlockBaseAddress(snapshot.buffer, [])
            return nil
        }
        for rectangle in snapshot.stale.rectangles {
            for row in rectangle.y..<rectangle.maxY {
                memcpy(base + row * stride + rectangle.x * 4, pixels + row * size.width + rectangle.x, rectangle.width * 4)
            }
        }
        CVPixelBufferUnlockBaseAddress(snapshot.buffer, [])
        defer { damage = DamageRegion() }
        return (snapshot.finish(), damage)
    }
}
