// Vytvoří ikonu pro Windows z vektorů v této složce: swift assets/logo/build.swift
import AppKit

let folder = URL(fileURLWithPath: #filePath).deletingLastPathComponent()
let output = folder.appending(path: "../../windows/src/RemoteApps.Win/app.ico").standardized

func render(_ name: String, _ size: Int) -> NSBitmapImageRep {
    let image = NSImage(contentsOf: folder.appending(path: name))!
    let bitmap = NSBitmapImageRep(
        bitmapDataPlanes: nil, pixelsWide: size, pixelsHigh: size, bitsPerSample: 8, samplesPerPixel: 4, hasAlpha: true,
        isPlanar: false, colorSpaceName: .deviceRGB, bytesPerRow: 0, bitsPerPixel: 0)!
    NSGraphicsContext.current = NSGraphicsContext(bitmapImageRep: bitmap)
    NSGraphicsContext.current!.imageInterpolation = .high
    image.draw(in: NSRect(x: 0, y: 0, width: size, height: size))
    NSGraphicsContext.current!.flushGraphics()
    return bitmap
}

func little<T: FixedWidthInteger>(_ value: T) -> Data { withUnsafeBytes(of: value.littleEndian) { Data($0) } }

/// Menší velikosti jako nekomprimovaná bitmapa: PNG v nich některé části Windows neumějí.
func bitmap(_ source: NSBitmapImageRep, _ size: Int) -> Data {
    var data = little(UInt32(40)) + little(Int32(size)) + little(Int32(size * 2)) + little(UInt16(1)) + little(UInt16(32)) + Data(count: 24)
    for y in (0..<size).reversed() {
        for x in 0..<size {
            let color = source.colorAt(x: x, y: y)!
            data += Data([color.blueComponent, color.greenComponent, color.redComponent, color.alphaComponent].map { UInt8(($0 * 255).rounded()) })
        }
    }
    return data + Data(count: (size + 31) / 32 * 4 * size)
}

let sizes = [16, 20, 24, 32, 40, 48, 64, 128, 256]
let images = sizes.map { size in
    let source = render(size <= 32 ? "windows-small.svg" : "windows.svg", size)
    return size == 256 ? source.representation(using: .png, properties: [:])! : bitmap(source, size)
}
var icon = little(UInt16(0)) + little(UInt16(1)) + little(UInt16(sizes.count))
var offset = 6 + 16 * sizes.count
for (size, image) in zip(sizes, images) {
    icon += Data([UInt8(size % 256), UInt8(size % 256), 0, 0]) + little(UInt16(1)) + little(UInt16(32)) + little(UInt32(image.count)) + little(UInt32(offset))
    offset += image.count
}
for image in images { icon += image }
try! icon.write(to: output)
print("\(output.path): \(icon.count) B")
