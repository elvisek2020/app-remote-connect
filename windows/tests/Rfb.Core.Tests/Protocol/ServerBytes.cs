// Copyright © 2026 Turing Software, LLC
// SPDX-License-Identifier: Apache-2.0
// Převedeno do C# z Marionette v1.0.2 (ARDProtocolTests/TestSupport.swift, HostileInputTests.swift), upraveno pro RemoteApps.

using System.Security.Cryptography;
using System.Text;
using Rfb.Core.Pixels;
using Rfb.Core.Protocol;
using Rfb.Core.Wire;

namespace Rfb.Core.Tests.Protocol;

/// <summary>Bajty, které by poslal server.</summary>
internal static class ServerBytes
{
    public delegate T SpanParser<out T>(ref WireReader reader);

    public static byte[] Hex(string text) => Convert.FromHexString(string.Concat(text.Where(c => !char.IsWhiteSpace(c))));
    public static string Hex(byte[] bytes) => Convert.ToHexStringLower(bytes);

    public static T Parse<T>(byte[] data, SpanParser<T> parse)
    {
        var reader = new WireReader(data);
        return parse(ref reader);
    }

    public static byte[] Join(params byte[][] parts) => [.. parts.SelectMany(part => part)];

    public static byte[] Update(params byte[][] rectangles) =>
        [0, 0, (byte)(rectangles.Length >> 8), (byte)rectangles.Length, .. Join(rectangles)];

    public static byte[] Rectangle(RfbEncoding encoding, byte[]? body = null, ushort x = 0, ushort y = 0, ushort width = 0, ushort height = 0) =>
        new WireWriter().U16(x).U16(y).U16(width).U16(height).I32((int)encoding).Bytes(body ?? []).ToArray();

    public static byte[] Counted32(byte[] payload) => new WireWriter().U32((uint)payload.Length).Bytes(payload).ToArray();
    public static byte[] Counted16(byte[] payload) => new WireWriter().U16((ushort)payload.Length).Bytes(payload).ToArray();
    public static byte[] Status(MiscStatus status) => [0x14, 0, 0, 4, 0, 1, (byte)((ushort)status >> 8), (byte)status];

    /// <summary>Typ 0x15 má pole v pořadí little-endian.</summary>
    public static readonly byte[] Accessibility = Hex("15 01000000 02000000 03000000 0200 6178");
    public static readonly byte[] UserRequest = Hex("23 00 0016 0001 00000007 00000001 00000002 0102030405060708");
    /// <summary>Délka je menší než pevná část, která přijde i tak.</summary>
    public static readonly byte[] ShortUserRequest = Hex("23 00 0004 0001 00000009 00000000 00000000");
    public static readonly byte[] SystemInfo = MakeSystemInfo();
    /// <summary>Čtyři zprávy zachycené z macOS 27: stažení jednoho souboru.</summary>
    public static readonly byte[] CapturedDownload = Hex("""
        22000000003c000100640000000300000001000000000000000000000013000000000000100000000000000000010000000000000000000000000000000000000000
        220000000086000100650000000301000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000130000e729bbf5
        41130000e729bbf541470000e729bbf5a11f0000e729bbf687ac00000000000000000000000081a40000007e001500007766682d7472616e736665722d746573742e74787400
        22000000001f00010066000000030000001368656c6c6f2066726f6d20746865204d61630a
        22000000000c000100680000000300000000
        """);
    public static readonly byte[] CapturedDrop = Hex("1e000000327b23c7000000122f55736572732f6465762f4465736b746f70");
    public static readonly byte[] Drag = Hex("20 000000 00000001 00000db1 00000003 010203");

    private static byte[] MakeSystemInfo()
    {
        var text = "<plist><dict><key>model</key><string>Mac</string></dict></plist>"u8;
        var payload = Deflate.Compress(text);
        return new WireWriter().U8(0x51).U8(0).U32((uint)(18 + payload.Length)).U16(1).U32(9).U32(1).U32((uint)text.Length)
            .U32((uint)payload.Length).Bytes(payload).ToArray();
    }

    public record struct Edges(short Top, short Left, short Bottom, short Right);

    public record struct ScreenRecord(uint Id, double Density, Edges Points, Edges Pixels, double Scale = 1, uint Flags = 1);

    public static byte[] Layout(ushort width, ushort height, uint? current, uint flags, ScreenRecord[] screens, ushort? declaredCount = null)
    {
        var writer = new WireWriter().U16(5)
            .U16((ushort)screens.Sum(screen => screen.Points.Right - screen.Points.Left))
            .U16((ushort)screens.Select(screen => screen.Points.Bottom - screen.Points.Top).DefaultIfEmpty().Max())
            .U16(width).U16(height).U32(current ?? uint.MaxValue).U32(flags).U16(declaredCount ?? (ushort)screens.Length);
        foreach (var screen in screens)
        {
            writer.F64(screen.Density).F64(screen.Scale).U32(screen.Id);
            foreach (var (top, left, bottom, right) in new[] { screen.Points, screen.Pixels }) writer.I16(top).I16(left).I16(bottom).I16(right);
            writer.U32(screen.Flags);
            PixelFormat.Bgrx.Write(writer);
        }
        return writer.ToArray();
    }

    /// <summary>Dva displeje s různou hustotou.</summary>
    public static readonly byte[] MixedLayout = Layout(4480, 1800, null, 0x4,
    [
        new(4, 2, new(0, 0, 900, 1600), new(0, 0, 1800, 3200)),
        new(1, 1, new(0, 1600, 800, 2880), new(0, 3200, 800, 4480), Flags: 0),
    ]);

    /// <summary>Proud s každým druhem zprávy a obdélníku, který parser zná.</summary>
    public static readonly byte[] SampleStream = Join(
        Status(MiscStatus.Heartbeat),
        [0x02],
        Update(Rectangle(RfbEncoding.AppleDisplayLayout, Counted16(MixedLayout))),
        Update(
            Rectangle(RfbEncoding.AppleCursorImage, Join(Hex("00000007"), Counted32([1, 2, 3])), 2, 1, 16, 16),
            Rectangle(RfbEncoding.AppleCursorImage, Hex("00000007 00000000")),
            Rectangle(RfbEncoding.AppleCursorPosition, x: 10, y: 20),
            Rectangle(RfbEncoding.AppleKeyboardSource, Counted16(Join(Hex("0001 00000001 0017"), "com.apple.keylayout.ABC"u8.ToArray()))),
            Rectangle(RfbEncoding.AppleVendorKeysyms, Counted16(Hex("0001 0004 1008fd00 1008fd01 1008fd02 1008fd03"))),
            Rectangle(RfbEncoding.AppleDisplayInfo, Join(Hex("0800 0600 00000000 0001"), new byte[0x1c])),
            Rectangle(RfbEncoding.AppleMediaStream, Counted16([9, 8, 7]))),
        Update(
            Rectangle(RfbEncoding.Raw, [.. Enumerable.Repeat((byte)0x55, 16)], 0, 0, 2, 2),
            Rectangle(RfbEncoding.Zlib, Counted32([.. Enumerable.Repeat((byte)0xab, 300)]), 4, 4, 64, 64),
            Rectangle(RfbEncoding.Zrle, Counted32([.. Enumerable.Repeat((byte)0xcd, 5)]), 4, 4, 64, 64),
            Rectangle(RfbEncoding.AppleAdaptive, Counted32([4, 4]), 8, 8, 8, 8),
            Rectangle(RfbEncoding.DesktopSize, width: 800, height: 600)),
        Hex("03 000000 00000005"), "hello"u8.ToArray(),
        Hex("1f 00 01 00 0000002a 00000010 00000003 aabbcc"),
        Update(),
        // Otevřený konec podle RFB: počet 0xffff ukončený obdélníkem LastRect.
        Hex("00 00 ffff"), Rectangle(RfbEncoding.Raw, new byte[4], 1, 1, 1, 1), Rectangle(RfbEncoding.LastRect),
        Status(MiscStatus.PasteboardChanged),
        Accessibility, UserRequest, ShortUserRequest, SystemInfo, Drag, CapturedDrop, CapturedDownload);

    /// <summary>Přečte celý proud, když dorazí po kusech daných velikostí; poslední se opakuje.</summary>
    public static List<string> Events(byte[] stream, params ReadOnlySpan<int> chunkSizes)
    {
        var parser = new ServerMessageParser();
        var buffer = new InboundBuffer();
        List<string> events = [];
        for (int offset = 0, chunk = 0; ; chunk++)
        {
            while (parser.TryNext(buffer, out var next)) events.Add(Describe(next));
            if (offset == stream.Length) return events;
            var size = Math.Min(chunkSizes[Math.Min(chunk, chunkSizes.Length - 1)], stream.Length - offset);
            buffer.Append(stream.AsSpan(offset, size));
            offset += size;
        }
    }

    public static string Describe(ServerEvent next) => next switch
    {
        ServerEvent.UpdateBegan(var count) => $"begin({count})",
        ServerEvent.UpdateEnded => "end",
        ServerEvent.Bell => "bell",
        ServerEvent.Status(var status) => $"status({(ushort)status})",
        ServerEvent.Pasteboard(var data) => $"pasteboard({data.Token},{data.IsPromisesOnly},{data.UncompressedLength},{Data(data.Compressed)})",
        ServerEvent.Skipped(var type, var length) => $"skipped({type:x2},{length})",
        ServerEvent.Rectangle(var header, var body) => body switch
        {
            RectangleBody.Raw(var data) => $"raw({Data(data)})",
            RectangleBody.Zlib(var data) => $"zlib({Data(data)})",
            RectangleBody.Adaptive(var data) => $"adaptive({Data(data)})",
            RectangleBody.Rekey(var data) => $"rekey({Data(data)})",
            RectangleBody.CursorShape(var id, var data) => $"cursor({id},{Data(data)})@{header.X},{header.Y}",
            RectangleBody.CursorPosition => $"cursorPos({header.X},{header.Y})",
            RectangleBody.Layout(var layout) => $"layout({layout.Screens.Count})",
            RectangleBody.KeyboardSource(var id, var secure) => $"keyboard({id},{secure})",
            RectangleBody.DesktopSize => $"desktopSize({header.Width}x{header.Height})",
            RectangleBody.LastRectangle => "last",
            RectangleBody.Ignored => "ignored",
            RectangleBody.Unusable => "unusable",
            _ => throw new InvalidOperationException(),
        },
        _ => throw new InvalidOperationException(),
    };

    /// <summary>Délka a krátký otisk, aby se poznala i prohozená data.</summary>
    private static string Data(byte[] data) => data.Length <= 3 ? $"{data.Length}:{Hex(data)}" : $"{data.Length}:{Hex(SHA256.HashData(data))[..6]}";

    /// <summary>Poškodí zprávu tak, jak by to udělala rozbitá nebo zlá protistrana.</summary>
    public static byte[] Mutate(byte[] data, Random random)
    {
        List<byte> bytes = [.. data];
        for (var round = random.Next(1, 7); round > 0 && bytes.Count > 0; round--)
        {
            var index = random.Next(bytes.Count);
            switch (random.Next(5))
            {
                case 0: bytes[index] = (byte)random.Next(256); break;
                case 1: bytes.RemoveAt(index); break;
                case 2: bytes.Insert(index, (byte)random.Next(256)); break;
                case 3: bytes.RemoveRange(index, bytes.Count - index); break;
                default:
                    // Pole s délkou na maximu.
                    for (var end = Math.Min(bytes.Count, index + random.Next(2, 5)); index < end; index++) bytes[index] = 0xff;
                    break;
            }
        }
        return [.. bytes];
    }

    /// <summary>Zkusí mnoho poškozených podob; každá se musí přečíst, nebo skončit očekávanou chybou.</summary>
    public static void Survives(byte[] sample, int seed, Action<byte[]> parse, int rounds = 2000)
    {
        var random = new Random(seed);
        for (var round = 0; round <= rounds; round++)
        {
            try { parse(round == 0 ? sample : Mutate(sample, random)); }
            catch (Exception error) when (error is MalformedException or TruncatedException) { }
        }
    }
}
