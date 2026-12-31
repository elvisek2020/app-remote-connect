// Copyright © 2026 Turing Software, LLC
// SPDX-License-Identifier: Apache-2.0
//
// Vyrábí PixelVectors.txt původním dekodérem ve Swiftu; PixelVectors.cs skládá tytéž vstupy a porovnává výsledek.
// Obě strany se musí měnit spolu. Spuštění na Macu z kořene repozitáře:
//   P=vendor/marionette/Packages/AppleScreenSharing; T=windows/tests/Rfb.Core.Tests/Pixels
//   swiftc -O -swift-version 6 -parse-as-library -o /tmp/pixel-vectors $T/PixelVectors.swift \
//     $P/Sources/ARDProtocol/{AdaptiveTiles,Compression}.swift -lz
//   /tmp/pixel-vectors $P/Tests/ARDProtocolTests/Fixtures/adaptive > $T/PixelVectors.txt

import CryptoKit
import Foundation
import zlib

/// SplitMix64, stejný jako SeededGenerator v testech Marionette.
struct Generator {
    var state: UInt64
    init(_ seed: Int) { state = UInt64(seed) &+ 0x9E37_79B9_7F4A_7C15 }
    mutating func next() -> UInt64 {
        state &+= 0x9E37_79B9_7F4A_7C15
        var z = state
        z = (z ^ (z >> 30)) &* 0xBF58_476D_1CE4_E5B9
        z = (z ^ (z >> 27)) &* 0x94D0_49BB_1331_11EB
        return z ^ (z >> 31)
    }
    mutating func below(_ limit: Int) -> Int { Int(next() % UInt64(limit)) }
    mutating func bytes(_ count: Int) -> [UInt8] { (0..<count).map { _ in UInt8(below(256)) } }
}

struct Bits {
    var bytes: [UInt8] = []
    var window: UInt64 = 0
    var held = 0
    mutating func put(_ value: Int, _ count: Int) {
        window = window << UInt64(count) | UInt64(value) & ((1 << UInt64(count)) - 1)
        held += count
        while held >= 8 {
            held -= 8
            bytes.append(UInt8(truncatingIfNeeded: window >> UInt64(held)))
        }
    }
    mutating func ones(_ count: Int) { for _ in 0..<count { put(1, 1) } }
    mutating func done() -> [UInt8] {
        if held > 0 { put(0, 8 - held) }
        return bytes
    }
}

struct Rectangle { var x = 0, y = 0, width = 0, height = 0 }

func tiles(_ rect: Rectangle) -> Int { max(1, (rect.width + 7) / 8) * max(1, (rect.height + 7) / 8) }

func signed(_ g: inout Generator, _ bits: inout Bits) {
    let ones = g.below(10) < 9 ? g.below(4) : g.below(30)
    bits.ones(ones)
    bits.put(0, 1)
    if ones == 0 {
        let one = g.below(2)
        bits.put(one, 1)
        if one == 0 { return }
    } else {
        let extra = min(ones, 3)
        bits.put(g.below(1 << extra), extra)
    }
    bits.put(g.below(2), 1)
}

/// `clean`: po dlaždici vždy zůstane záznam, který jde zpřesnit.
func transformed(_ g: inout Generator, _ data: inout Bits, clean: Bool, first: Bool) {
    if !(clean && first), g.below(8) == 0 { data.put(1, 1); return }
    data.put(0, 1)
    let keeps = g.below(2)
    data.put(keeps, 1)
    data.put(g.below(2), 1)
    if keeps == 0 { signed(&g, &data); signed(&g, &data) }
    signed(&g, &data)
    var k = 1
    while k < 64 {
        switch g.below(16) {
        case 0...3: data.put(0b000, 3); k += 1
        case 4, 5: data.put(0b010 | g.below(2), 3); k += 1
        case 6...9:
            let ones = g.below(10) < 9 ? g.below(5) : g.below(k < 6 ? 33 : 19)
            data.put(1, 1)
            data.ones(ones)
            data.put(0, 1)
            let extra = k < 6 ? (ones < 4 ? 2 : 3) : min(ones + 1, 3)
            data.put(g.below(1 << extra), extra)
            data.put(g.below(2), 1)
            k += 1
        case 10, 11:
            let run = g.below(3)
            data.put(0b0011, 4)
            data.put(run, 2)
            k += run + 3
        case 12:
            let more = g.below(7)
            if k + 6 + more > 63 { continue }
            data.put(0b001111, 6)
            data.put(more, 3)
            k += 6 + more
        case 13:
            // Příliš dlouhý běh jedniček: dlaždice se nakreslí, ale záznam zůstane starý.
            if k >= 6, !clean, g.below(40) == 0 { data.ones(20); return }
        default: data.put(0b0010, 4); return
        }
    }
}

func mask(_ g: inout Generator, _ data: inout Bits) {
    let rows = g.below(256)
    data.put(rows, 8)
    for row in 0..<8 where rows & (0x80 >> row) == 0 { data.put(g.below(256), 8) }
}

func covers(_ count: Int, _ commands: inout Bits) {
    if count == 1 { commands.put(0, 1); return }
    commands.put(1, 1)
    if count <= 16 { commands.put(count - 2, 4); return }
    commands.put(15, 4)
    let rest = count - 17
    if rest < 1 << 7 { commands.put(rest, 8); return }
    commands.put(rest & 0x7f | 0x80, 8)
    if rest < 1 << 14 { commands.put(rest >> 7, 8); return }
    commands.put(rest >> 7 & 0x7f | 0x80, 8)
    commands.put(rest >> 14, 8)
}

func full(_ g: inout Generator, _ rect: Rectangle, onlyTransformed: Bool) -> [UInt8] {
    var commands = Bits(), data = Bits()
    commands.put(0, 1)
    let all = tiles(rect)
    var left = all
    while left > 0 {
        let command = onlyTransformed ? 5 : g.below(8)
        let count = g.below(3) == 0 ? 1 : 1 + g.below(left)
        commands.put(command, 3)
        covers(count, &commands)
        for tile in 0..<count {
            switch command {
            case 3: mask(&g, &data)
            case 4:
                let two = g.below(2), reuse = g.below(2)
                data.put(two, 1)
                data.put(reuse, 1)
                if reuse == 0 { for _ in 0...two { data.put(g.below(1 << 20), 20) } }
                if two == 1 { mask(&g, &data) }
            case 5: transformed(&g, &data, clean: onlyTransformed, first: left == all && tile == 0)
            case 6: data.put(g.below(g.below(4) == 0 ? 65536 : 200), 16)
            default: break
            }
        }
        left -= count
    }
    commands.put(0x6d, 8)
    data.put(0x6d, 8)
    let first = commands.done(), second = data.done()
    let offset = 6 + first.count
    let coarse = UInt8(g.below(24)), fine = UInt8(g.below(24))
    return [0, coarse, fine, UInt8(offset >> 16), UInt8(offset >> 8 & 0xff), UInt8(offset & 0xff)] + first + second
}

/// Částečná aktualizace bez zpřesnění, která končí svými značkami.
func copying(_ g: inout Generator, _ rect: Rectangle) -> [UInt8] {
    var bits = Bits()
    for _ in 0..<tiles(rect) {
        let code = [0, 2, 3][g.below(3)]
        bits.put(code, 2)
        if code < 3 { continue }
        let next = g.below(2)
        bits.put(next, 1)
        if next == 0 { bits.put(g.below(200), 16) }
    }
    for mark in [0x6d, 0x76, 0x73] { bits.put(mark, 8) }
    return [1, 14, 19] + bits.done()
}

/// Náhodné bity: každé se dají číst jako zpřesnění, jen na konci téměř jistě chybí značka.
func refining(_ g: inout Generator, _ rect: Rectangle) -> [UInt8] {
    let count = tiles(rect) * g.below(60) + 8
    return [1] + g.bytes(count + 2)
}

func mutate(_ g: inout Generator, _ body: [UInt8]) -> [UInt8] {
    var body = body
    for _ in 0...g.below(4) where !body.isEmpty {
        let at = g.below(body.count)
        switch g.below(5) {
        case 0: body[at] ^= UInt8(1 << g.below(8))
        case 1: body[at] = UInt8(g.below(256))
        case 2: body.insert(UInt8(g.below(256)), at: at)
        case 3: for index in at..<min(at + 8, body.count) { body[index] = 0xff }
        default: if g.below(3) == 0 { body.removeLast(body.count - at) }
        }
    }
    return body
}

func random(_ g: inout Generator, _ width: Int, _ height: Int) -> Rectangle {
    if g.below(3) == 0 { return Rectangle(width: width, height: height) }
    if g.below(20) == 0 { return Rectangle(x: g.below(width + 9), y: g.below(height + 9), width: g.below(width), height: g.below(height)) }
    var x = g.below(width), y = g.below(height)
    if g.below(3) > 0 { x &= ~7; y &= ~7 }
    return Rectangle(x: x, y: y, width: g.below(width - x + 1), height: g.below(height - y + 1))
}

final class Picture {
    var decoder = AdaptiveTileDecoder()
    var pixels: [UInt32] = []
    var outcomes: [String] = []
    var hash = SHA256()

    init(_ width: Int, _ height: Int) { resize(width, height) }

    func resize(_ width: Int, _ height: Int) {
        pixels = [UInt32](repeating: 0, count: width * height)
        decoder.resize(width: width, height: height)
    }

    func step(_ rect: Rectangle, _ body: [UInt8]) {
        pixels.withUnsafeMutableBufferPointer { buffer in
            do throws(AdaptiveTileDecoder.Failure) {
                let drew = try decoder.decode(body, x: rect.x, y: rect.y, width: rect.width, height: rect.height, onto: buffer)
                outcomes.append(drew ? "Drew" : "Tables")
            } catch {
                outcomes.append(name(error))
            }
            hash.update(bufferPointer: UnsafeRawBufferPointer(buffer))
        }
    }

    func name(_ failure: AdaptiveTileDecoder.Failure) -> String {
        switch failure {
        case .tooShort(_, let length): "TooShort:\(length)"
        case .unknownKind(let kind): "UnknownKind:\(kind)"
        case .wrongTableLength(let length): "WrongTableLength:\(length)"
        case .noTables: "NoTables:0"
        case .outOfBounds: "OutOfBounds:0"
        case .badDataOffset(let offset): "BadDataOffset:\(offset)"
        case .overrun: "Overrun:0"
        case .missingMark(_, let found): "MissingMark:\(found)"
        case .badCoefficients: "BadCoefficients:0"
        case .unrefinable: "Unrefinable:0"
        }
    }

    func line(_ seed: Int) -> String {
        "tiles \(seed) \(outcomes.joined(separator: ",")) \(hash.finalize().map { String(format: "%02x", $0) }.joined())"
    }
}

func tables(_ g: inout Generator, _ captured: [UInt8]) -> [UInt8] {
    switch g.below(3) {
    case 0: [2] + [UInt8](repeating: 1, count: 128)
    case 1: captured
    default: [2] + g.bytes(128)
    }
}

func adaptive(_ seed: Int, _ captures: [(Rectangle, [UInt8])]) -> String {
    var g = Generator(seed)
    if seed % 5 == 0 {
        // Obdélníky zachycené z Macu, poškozené (první běh neporušené), a po nich zpřesnění.
        let picture = Picture(2048, 64)
        for (rect, body) in captures { picture.step(rect, seed > 0 && g.below(2) == 0 ? mutate(&g, body) : body) }
        for (rect, _) in captures.dropFirst() { picture.step(rect, refining(&g, rect)) }
        return picture.line(seed)
    }
    var width = 1 + g.below(120), height = 1 + g.below(90)
    let picture = Picture(width, height)
    picture.step(Rectangle(), tables(&g, captures[0].1))
    picture.step(Rectangle(width: width, height: height), full(&g, Rectangle(width: width, height: height), onlyTransformed: true))
    for _ in 0..<8 {
        if g.below(16) == 0 {
            width = 1 + g.below(120)
            height = 1 + g.below(90)
            picture.resize(width, height)
        }
        let rect = random(&g, width, height)
        var body: [UInt8]
        if seed % 5 == 4 {
            body = g.bytes(1 + g.below(400))
            body[0] = UInt8(g.below(2))
            if body.count > 6, body[0] == 0 { body[3] = 0; body[4] = 0; body[5] = UInt8(6 + g.below(min(body.count, 255) - 5)) }
        } else {
            switch g.below(5) {
            case 0, 1: body = full(&g, rect, onlyTransformed: g.below(3) == 0)
            case 2: body = copying(&g, rect)
            default: body = refining(&g, rect)
            }
            if seed % 5 == 3 { body = mutate(&g, body) }
        }
        picture.step(rect, body)
    }
    return picture.line(seed)
}

/// Tolik zpřesněných dlaždic, že se mezipaměť přetočí, a kreslení z jejích krajů.
func cacheWrap(_ seed: Int, _ captured: [UInt8]) -> String {
    var g = Generator(seed)
    let picture = Picture(1024, 1024), whole = Rectangle(width: 1024, height: 1024)
    picture.step(Rectangle(), captured)
    picture.step(whole, full(&g, whole, onlyTransformed: true))
    for _ in 0..<20 { picture.step(whole, [1] + g.bytes(16384 * 40)) }
    var commands = Bits(), data = Bits()
    commands.put(0, 1)
    let entries = [1, 2, 500, 20_000, 64_998, 64_999, 65_000, 65_001, 65_535, 0]
    for entry in entries {
        commands.put(6, 3)
        commands.put(0, 1)
        data.put(entry, 16)
        commands.put(7, 3)
        commands.put(0, 1)
    }
    commands.put(0x6d, 8)
    data.put(0x6d, 8)
    let first = commands.done()
    picture.step(Rectangle(width: entries.count * 16, height: 8), [0, 3, 5, 0, 0, UInt8(6 + first.count)] + first + data.done())
    return picture.line(seed)
}

func inflating(_ seed: Int, _ chunks: [[UInt8]], _ sizes: [Int]) -> String {
    var g = Generator(seed)
    let stream = InflateStream()
    var outcomes: [String] = []
    var hash = SHA256()
    for (index, chunk) in chunks.enumerated() {
        let input = seed > 0 && g.below(5) == 0 ? mutate(&g, chunk) : chunk
        let expected = seed > 0 && g.below(6) == 0 ? g.below(sizes[index] * 2) : sizes[index]
        do throws(CompressionError) {
            let output = try stream.inflate(Data(input), expecting: expected)
            outcomes.append("Ok")
            hash.update(data: output)
        } catch {
            switch error {
            case .corrupt: outcomes.append("Corrupt")
            case .tooLarge: outcomes.append("TooLarge")
            case .tooShort: outcomes.append("TooShort")
            }
        }
    }
    return "inflate \(seed) \(outcomes.joined(separator: ",")) \(hash.finalize().map { String(format: "%02x", $0) }.joined())"
}

/// Jeden proud o několika kusech, každý ukončený sync flushem.
func streamed(_ parts: [[UInt8]]) -> [[UInt8]] {
    var stream = z_stream()
    precondition(deflateInit_(&stream, 9, ZLIB_VERSION, Int32(MemoryLayout<z_stream>.size)) == Z_OK)
    defer { deflateEnd(&stream) }
    return parts.map { part in
        var part = part, output = [UInt8](repeating: 0, count: part.count + 1000)
        part.withUnsafeMutableBufferPointer { input in
            output.withUnsafeMutableBufferPointer { out in
                stream.next_in = input.baseAddress
                stream.avail_in = uInt(input.count)
                stream.next_out = out.baseAddress
                stream.avail_out = uInt(out.count)
                precondition(deflate(&stream, Z_SYNC_FLUSH) == Z_OK && stream.avail_in == 0)
            }
        }
        return Array(output.dropLast(Int(stream.avail_out)))
    }
}

@main enum Vectors {
    static func main() throws {
        let directory = URL(fileURLWithPath: CommandLine.arguments[1])
        let captures = try FileManager.default.contentsOfDirectory(at: directory, includingPropertiesForKeys: nil)
            .sorted { $0.lastPathComponent < $1.lastPathComponent }
            .map { url in
                let numbers = url.deletingPathExtension().lastPathComponent.split(separator: "-").suffix(4).map { Int($0)! }
                return (Rectangle(x: numbers[0], y: numbers[1], width: numbers[2], height: numbers[3]), [UInt8](try Data(contentsOf: url)))
            }
        for seed in 0..<400 { print(adaptive(seed, captures)) }
        print(cacheWrap(1000, captures[0].1))

        var g = Generator(7)
        let noise = g.bytes(300)
        let parts = [noise, (0..<3000).map { UInt8(truncatingIfNeeded: $0 / 16 * 31) }, noise + noise, [UInt8](repeating: 9, count: 20_000), Array(noise.prefix(1))]
        let chunks = streamed(parts)
        for (part, chunk) in zip(parts, chunks) { print("chunk \(part.count) \(Data(chunk).base64EncodedString())") }
        for seed in 0..<300 { print(inflating(seed, chunks, parts.map(\.count))) }
    }
}
