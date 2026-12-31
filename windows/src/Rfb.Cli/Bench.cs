using System.Diagnostics;
using System.IO.Compression;
using System.Runtime.InteropServices;
using Rfb.Core.Crypto;
using Rfb.Core.Desktop;
using Rfb.Core.Pixels;
using Rfb.Core.Protocol;
using Rfb.Core.Wire;
using Rfb.Core.Tests.Session;

namespace Rfb.Cli;

/// <summary>Celé snímky 5K cestou, kterou jdou v relaci: šifrované záznamy, parser a dekodér.</summary>
internal static class Bench
{
    private static readonly PixelSize Size = new(5120, 2880);
    private const int Frames = 40;

    public static int Run()
    {
#if DEBUG
        Console.WriteLine("Pozor: ladicí sestavení. Pro čísla spusť s -c Release.");
#endif
        Console.WriteLine($"{RuntimeInformation.OSDescription}, {RuntimeInformation.ProcessArchitecture}, {RuntimeInformation.FrameworkDescription}");
        Console.WriteLine($"Snímky {Size.Width} × {Size.Height}, každý přes celý obraz\n");
        Console.WriteLine($"{"",-34}{"na drátě",12}{"dekodér",12}{"celá cesta",12}{"",14}");
        var random = new Random(1);
        Measure("zlib, plocha s okny a textem", RfbEncoding.Zlib, Zlib(Desktop(random)));
        Measure("Adaptive, jednolitá plocha", RfbEncoding.AppleAdaptive, Enumerable.Repeat(ScriptedMac.WhiteTiles(Size.Width / 8 * (Size.Height / 8)), Frames));
        Measure("Adaptive, fotka v každé dlaždici", RfbEncoding.AppleAdaptive, Enumerable.Repeat(Photo(random), Frames));
        return 0;
    }

    private static void Measure(string name, RfbEncoding encoding, IEnumerable<byte[]> bodies)
    {
        var keys = new RecordKeys(new byte[16], new byte[16]);
        using var sealer = new RecordSealer(keys);
        using var opener = new RecordOpener(keys);
        using var picture = new Framebuffer(Size);
        var tables = new byte[129];
        tables.AsSpan().Fill(16);
        tables[0] = 2;
        picture.WriteAdaptive(tables, default);
        InboundBuffer wire = new(), plain = new();
        var parser = new ServerMessageParser();
        List<double> decoding = [], whole = [];
        var bytes = 0L;
        foreach (var body in bodies)
        {
            var message = ScriptedMac.Update(encoding, new WireWriter(4 + body.Length).U32((uint)body.Length).Bytes(body).ToArray(), 0, 0, Size.Width, Size.Height);
            wire.Append(sealer.Seal(message));
            bytes += message.Length;
            var started = Stopwatch.GetTimestamp();
            opener.Open(wire, plain);
            while (parser.TryNext(plain, out var next))
            {
                if (next is not ServerEvent.Rectangle(_, var content)) continue;
                var decodingStarted = Stopwatch.GetTimestamp();
                if (content is RectangleBody.Zlib(var chunk)) picture.WriteZlib(chunk, new(Size));
                else if (content is RectangleBody.Adaptive(var tiles)) picture.WriteAdaptive(tiles, new(Size));
                decoding.Add(Stopwatch.GetElapsedTime(decodingStarted).TotalMilliseconds);
            }
            whole.Add(Stopwatch.GetElapsedTime(started).TotalMilliseconds);
        }
        // Prvních pár snímků ještě překládá JIT.
        double decoder = Median(decoding[(Frames / 4)..]), path = Median(whole[(Frames / 4)..]);
        Console.WriteLine($"{name,-34}{bytes / Frames / 1024,9} kB{decoder,9:F1} ms{path,9:F1} ms{1000 / path,8:F0} sn./s");
    }

    private static double Median(List<double> values) { values.Sort(); return values[values.Count / 2]; }

    /// <summary>Další kusy jednoho proudu, jako je posílá Mac.</summary>
    private static IEnumerable<byte[]> Zlib(byte[] pixels)
    {
        using var output = new MemoryStream();
        using var deflater = new ZLibStream(output, CompressionLevel.Optimal);
        for (var frame = 0; frame < Frames; frame++)
        {
            output.SetLength(0);
            deflater.Write(pixels);
            deflater.Flush();
            yield return output.ToArray();
        }
    }

    private static byte[] Desktop(Random random)
    {
        var pixels = new uint[Size.Width * Size.Height];
        for (var index = 0; index < pixels.Length; index++) pixels[index] = 0xff000000 | (uint)((index % Size.Width / 20 * 7 + index / Size.Width / 9) & 0xff) * 0x010101;
        for (var letter = 0; letter < 60_000; letter++)
        {
            int x = random.Next(Size.Width - 16), y = random.Next(Size.Height - 8);
            var color = (uint)random.Next(1 << 24);
            for (var row = 0; row < 8; row++) pixels.AsSpan((y + row) * Size.Width + x, random.Next(3, 14)).Fill(color);
        }
        return MemoryMarshal.AsBytes(pixels.AsSpan()).ToArray();
    }

    /// <summary>Každá dlaždice nese kolem čtrnácti koeficientů, tedy nejhorší případ: plocha plná detailů.</summary>
    private static byte[] Photo(Random random)
    {
        var count = Size.Width / 8 * (Size.Height / 8);
        var data = new Bits();
        var level = 0;
        for (var tile = 0; tile < count; tile++)
        {
            data.Put(0b010, 3);
            var next = random.Next(-60, 60);
            var difference = level - next;
            level = next;
            var (size, sign) = (Math.Abs(difference), difference < 0 ? 1 : 0);
            if (size == 0) data.Put(0, 2);
            else if (size == 1) data.Put(0b01, 2).Put(sign, 1);
            else if (size < 4) data.Put(0b10, 2).Put(size - 2, 1).Put(sign, 1);
            else if (size < 8) data.Put(0b110, 3).Put(size - 4, 2).Put(sign, 1);
            else data.Put((1 << (size / 8 + 2)) - 1, size / 8 + 2).Put(0, 1).Put(size % 8, 3).Put(sign, 1);
            for (var position = 1; position < 20;)
            {
                switch (random.Next(8))
                {
                    case < 4: data.Put(0, 3); position++; break;
                    case < 6: data.Put(2 | random.Next(2), 3); position++; break;
                    case 6: data.Put(0b10, 2).Put(random.Next(position < 6 ? 4 : 2), position < 6 ? 2 : 1).Put(random.Next(2), 1); position++; break;
                    default: data.Put(0b0011, 4).Put(0, 2); position += 3; break;
                }
            }
            data.Put(0b0010, 4);
        }
        var rest = count - 17;
        var commands = new Bits().Put(0, 1).Put(5, 3).Put(0b11111, 5).Put(rest & 0x7f | 0x80, 8).Put(rest >> 7 & 0x7f | 0x80, 8).Put(rest >> 14, 8).Put(0x6d, 8).Done();
        return [0, 10, 12, 0, 0, (byte)(6 + commands.Length), .. commands, .. data.Put(0x6d, 8).Done()];
    }

    private sealed class Bits
    {
        private readonly List<byte> _bytes = [];
        private ulong _window;
        private int _held;

        public Bits Put(int value, int count)
        {
            _window = _window << count | (uint)value & ((1UL << count) - 1);
            for (_held += count; _held >= 8; _held -= 8) _bytes.Add((byte)(_window >> (_held - 8)));
            return this;
        }

        public byte[] Done() => _held == 0 ? [.. _bytes] : [.. _bytes, (byte)(_window << (8 - _held))];
    }
}
