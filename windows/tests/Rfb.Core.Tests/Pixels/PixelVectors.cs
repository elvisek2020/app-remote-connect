// Copyright © 2026 Turing Software, LLC
// SPDX-License-Identifier: Apache-2.0
// Převedeno do C# z Marionette v1.0.2 (Tests/ARDTestSupport/ARDTestSupport.swift), upraveno pro RemoteApps.

using System.Runtime.InteropServices;
using System.Security.Cryptography;
using Rfb.Core.Desktop;
using Rfb.Core.Pixels;

namespace Rfb.Core.Tests.Pixels;

/// <summary>
/// Porovnání s původním dekodérem ve Swiftu: tytéž pseudonáhodné a poškozené vstupy, tentýž výsledek každého kroku a tytéž pixely.
/// Vstupy skládá stejně <c>PixelVectors.swift</c>, který také vyrobil očekávané hodnoty v <c>PixelVectors.txt</c>; měnit se musí oba spolu.
/// </summary>
public class PixelVectorTests
{
    private static IEnumerable<string[]> Lines(string kind)
    {
        using var stream = typeof(PixelVectorTests).Assembly.GetManifestResourceStream("PixelVectors.txt") ?? throw new FileNotFoundException("PixelVectors.txt");
        using var reader = new StreamReader(stream);
        while (reader.ReadLine() is { } line)
            if (line.Split(' ') is var parts && parts[0] == kind) yield return parts;
    }

    [Fact]
    public void AdaptivePixelsAndErrorsAreTheSameAsInSwift()
    {
        var captures = Captures.Load();
        var lines = Lines("tiles").ToList();
        Assert.True(lines.Count > 400);
        Parallel.ForEach(lines, line =>
        {
            var seed = int.Parse(line[1]);
            var run = seed < 1000 ? Adaptive(seed, captures) : CacheWrap(seed, captures[0].Body);
            Assert.Equal((seed, line[2], line[3]), (seed, string.Join(',', run.Outcomes), run.Digest()));
        });
    }

    [Fact]
    public void InflatedBytesAndErrorsAreTheSameAsInSwift()
    {
        var chunks = Lines("chunk").Select(line => (Size: int.Parse(line[1]), Data: Convert.FromBase64String(line[2]))).ToArray();
        var lines = Lines("inflate").ToList();
        Assert.True(chunks.Length == 5 && lines.Count >= 300);
        foreach (var line in lines)
        {
            var seed = int.Parse(line[1]);
            var (outcomes, digest) = Inflating(seed, chunks);
            if (seed is 80 or 228)
            {
                // Jediná záměrná odchylka: poškozený kus dá o pár bajtů víc, než má, a ty uvízly v bitovém zásobníku zlibu.
                // Swift je nevidí a připletl by je do dalšího obdélníku; tady je to chyba hned.
                Assert.Equal(("Ok,Ok,Ok,Ok,Ok", "Ok,Ok,Ok,Ok,TooLarge"), (line[2], outcomes));
                continue;
            }
            Assert.Equal((seed, Merge(line[2]), line[3]), (seed, Merge(outcomes), digest));
        }

        // Na čem dřív ztroskotá kus poškozený i přerostlý zároveň, závisí na verzi zlibu; důsledek je stejný, proud začíná znovu.
        static string Merge(string outcomes) => outcomes.Replace("TooLarge", "Corrupt");
    }

    // Skládání vstupů, krok za krokem jako ve Swiftu

    internal struct Generator(int seed)
    {
        private ulong _state = (ulong)seed + 0x9E37_79B9_7F4A_7C15;

        public int Below(int limit)
        {
            _state += 0x9E37_79B9_7F4A_7C15;
            var z = _state;
            z = (z ^ (z >> 30)) * 0xBF58_476D_1CE4_E5B9;
            z = (z ^ (z >> 27)) * 0x94D0_49BB_1331_11EB;
            return (int)((z ^ (z >> 31)) % (ulong)limit);
        }

        public byte[] Bytes(int count)
        {
            var bytes = new byte[count];
            for (var index = 0; index < count; index++) bytes[index] = (byte)Below(256);
            return bytes;
        }
    }

    private static int Tiles(PixelRect rect) => Math.Max(1, (rect.Width + 7) / 8) * Math.Max(1, (rect.Height + 7) / 8);

    private static void Signed(ref Generator g, BitWriter bits)
    {
        var ones = g.Below(10) < 9 ? g.Below(4) : g.Below(30);
        bits.Ones(ones).Put(0, 1);
        if (ones == 0)
        {
            var one = g.Below(2);
            bits.Put(one, 1);
            if (one == 0) return;
        }
        else
        {
            var extra = Math.Min(ones, 3);
            bits.Put(g.Below(1 << extra), extra);
        }
        bits.Put(g.Below(2), 1);
    }

    private static void Transformed(ref Generator g, BitWriter data, bool clean, bool first)
    {
        if (!(clean && first) && g.Below(8) == 0)
        {
            data.Put(1, 1);
            return;
        }
        data.Put(0, 1);
        var keeps = g.Below(2);
        data.Put(keeps, 1);
        data.Put(g.Below(2), 1);
        if (keeps == 0)
        {
            Signed(ref g, data);
            Signed(ref g, data);
        }
        Signed(ref g, data);
        for (var k = 1; k < 64;)
        {
            switch (g.Below(16))
            {
                case <= 3:
                    data.Put(0b000, 3);
                    k++;
                    break;
                case 4 or 5:
                    data.Put(0b010 | g.Below(2), 3);
                    k++;
                    break;
                case >= 6 and <= 9:
                    var ones = g.Below(10) < 9 ? g.Below(5) : g.Below(k < 6 ? 33 : 19);
                    data.Put(1, 1).Ones(ones).Put(0, 1);
                    var extra = k < 6 ? (ones < 4 ? 2 : 3) : Math.Min(ones + 1, 3);
                    data.Put(g.Below(1 << extra), extra);
                    data.Put(g.Below(2), 1);
                    k++;
                    break;
                case 10 or 11:
                    var run = g.Below(3);
                    data.Put(0b0011, 4).Put(run, 2);
                    k += run + 3;
                    break;
                case 12:
                    var more = g.Below(7);
                    if (k + 6 + more > 63) break;
                    data.Put(0b001111, 6).Put(more, 3);
                    k += 6 + more;
                    break;
                case 13:
                    if (k < 6 || clean || g.Below(40) != 0) break;
                    data.Ones(20);
                    return;
                default:
                    data.Put(0b0010, 4);
                    return;
            }
        }
    }

    private static void Mask(ref Generator g, BitWriter data)
    {
        var rows = g.Below(256);
        data.Put(rows, 8);
        for (var row = 0; row < 8; row++)
            if ((rows & 0x80 >> row) == 0) data.Put(g.Below(256), 8);
    }

    private static void Covers(int count, BitWriter commands)
    {
        if (count == 1) { commands.Put(0, 1); return; }
        commands.Put(1, 1);
        if (count <= 16) { commands.Put(count - 2, 4); return; }
        commands.Put(15, 4);
        var rest = count - 17;
        if (rest < 1 << 7) { commands.Put(rest, 8); return; }
        commands.Put(rest & 0x7f | 0x80, 8);
        if (rest < 1 << 14) { commands.Put(rest >> 7, 8); return; }
        commands.Put(rest >> 7 & 0x7f | 0x80, 8).Put(rest >> 14, 8);
    }

    internal static byte[] Full(ref Generator g, PixelRect rect, bool onlyTransformed)
    {
        BitWriter commands = new(), data = new();
        commands.Put(0, 1);
        var all = Tiles(rect);
        for (var left = all; left > 0;)
        {
            var command = onlyTransformed ? 5 : g.Below(8);
            var count = g.Below(3) == 0 ? 1 : 1 + g.Below(left);
            commands.Put(command, 3);
            Covers(count, commands);
            for (var tile = 0; tile < count; tile++)
            {
                switch (command)
                {
                    case 3:
                        Mask(ref g, data);
                        break;
                    case 4:
                        int two = g.Below(2), reuse = g.Below(2);
                        data.Put(two, 1).Put(reuse, 1);
                        for (var colour = 0; reuse == 0 && colour <= two; colour++) data.Put(g.Below(1 << 20), 20);
                        if (two == 1) Mask(ref g, data);
                        break;
                    case 5:
                        Transformed(ref g, data, onlyTransformed, left == all && tile == 0);
                        break;
                    case 6:
                        data.Put(g.Below(g.Below(4) == 0 ? 65536 : 200), 16);
                        break;
                }
            }
            left -= count;
        }
        byte[] first = commands.Put(0x6d, 8).Done(), second = data.Put(0x6d, 8).Done();
        var offset = 6 + first.Length;
        byte coarse = (byte)g.Below(24), fine = (byte)g.Below(24);
        return [0, coarse, fine, (byte)(offset >> 16), (byte)(offset >> 8), (byte)offset, .. first, .. second];
    }

    private static byte[] Copying(ref Generator g, PixelRect rect)
    {
        var bits = new BitWriter();
        for (var left = Tiles(rect); left > 0; left--)
        {
            var code = g.Below(3) switch { 0 => 0, 1 => 2, _ => 3 };
            bits.Put(code, 2);
            if (code < 3) continue;
            var next = g.Below(2);
            bits.Put(next, 1);
            if (next == 0) bits.Put(g.Below(200), 16);
        }
        return [1, 14, 19, .. bits.Put(0x6d, 8).Put(0x76, 8).Put(0x73, 8).Done()];
    }

    private static byte[] Refining(ref Generator g, PixelRect rect)
    {
        var count = Tiles(rect) * g.Below(60) + 8;
        return [1, .. g.Bytes(count + 2)];
    }

    internal static byte[] Mutate(ref Generator g, byte[] original)
    {
        var body = original.ToList();
        for (var left = g.Below(4) + 1; left > 0 && body.Count > 0; left--)
        {
            var at = g.Below(body.Count);
            switch (g.Below(5))
            {
                case 0: body[at] ^= (byte)(1 << g.Below(8)); break;
                case 1: body[at] = (byte)g.Below(256); break;
                case 2: body.Insert(at, (byte)g.Below(256)); break;
                case 3: for (var index = at; index < Math.Min(at + 8, body.Count); index++) body[index] = 0xff; break;
                default: if (g.Below(3) == 0) body.RemoveRange(at, body.Count - at); break;
            }
        }
        return [.. body];
    }

    private static PixelRect RandomRect(ref Generator g, int width, int height)
    {
        if (g.Below(3) == 0) return new(0, 0, width, height);
        if (g.Below(20) == 0) return new(g.Below(width + 9), g.Below(height + 9), g.Below(width), g.Below(height));
        int x = g.Below(width), y = g.Below(height);
        if (g.Below(3) > 0) (x, y) = (x & ~7, y & ~7);
        return new(x, y, g.Below(width - x + 1), g.Below(height - y + 1));
    }

    private sealed class Run
    {
        private readonly AdaptiveTileDecoder _decoder = new();
        private readonly IncrementalHash _hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        private uint[] _pixels = [];

        public Run(int width, int height) => Resize(width, height);

        public List<string> Outcomes { get; } = [];

        public void Resize(int width, int height)
        {
            _pixels = new uint[width * height];
            _decoder.Resize(width, height);
        }

        public void Step(PixelRect rect, byte[] body)
        {
            try
            {
                Outcomes.Add(_decoder.Decode(body, rect.X, rect.Y, rect.Width, rect.Height, _pixels) ? "Drew" : "Tables");
            }
            catch (AdaptiveTilesException error)
            {
                Outcomes.Add($"{error.Failure}:{error.Value}");
            }
            _hash.AppendData(MemoryMarshal.AsBytes(_pixels.AsSpan()));
        }

        public string Digest() => Convert.ToHexStringLower(_hash.GetHashAndReset());
    }

    private static Run Adaptive(int seed, (PixelRect Rect, byte[] Body)[] captures)
    {
        var g = new Generator(seed);
        if (seed % 5 == 0)
        {
            var captured = new Run(2048, 64);
            foreach (var (rect, body) in captures) captured.Step(rect, seed > 0 && g.Below(2) == 0 ? Mutate(ref g, body) : body);
            foreach (var (rect, _) in captures.Skip(1)) captured.Step(rect, Refining(ref g, rect));
            return captured;
        }
        int width = 1 + g.Below(120), height = 1 + g.Below(90);
        var run = new Run(width, height);
        run.Step(default, g.Below(3) switch
        {
            0 => Picture.Tables,
            1 => captures[0].Body,
            _ => [2, .. g.Bytes(128)],
        });
        run.Step(new(0, 0, width, height), Full(ref g, new(0, 0, width, height), true));
        for (var step = 0; step < 8; step++)
        {
            if (g.Below(16) == 0)
            {
                width = 1 + g.Below(120);
                height = 1 + g.Below(90);
                run.Resize(width, height);
            }
            var rect = RandomRect(ref g, width, height);
            byte[] body;
            if (seed % 5 == 4)
            {
                body = g.Bytes(1 + g.Below(400));
                body[0] = (byte)g.Below(2);
                if (body.Length > 6 && body[0] == 0) (body[3], body[4], body[5]) = (0, 0, (byte)(6 + g.Below(Math.Min(body.Length, 255) - 5)));
            }
            else
            {
                body = g.Below(5) switch
                {
                    0 or 1 => g.Below(3) == 0 ? Full(ref g, rect, true) : Full(ref g, rect, false),
                    2 => Copying(ref g, rect),
                    _ => Refining(ref g, rect),
                };
                if (seed % 5 == 3) body = Mutate(ref g, body);
            }
            run.Step(rect, body);
        }
        return run;
    }

    private static Run CacheWrap(int seed, byte[] captured)
    {
        var g = new Generator(seed);
        var run = new Run(1024, 1024);
        var whole = new PixelRect(0, 0, 1024, 1024);
        run.Step(default, captured);
        run.Step(whole, Full(ref g, whole, true));
        for (var round = 0; round < 20; round++) run.Step(whole, [1, .. g.Bytes(16384 * 40)]);
        BitWriter commands = new(), data = new();
        commands.Put(0, 1);
        int[] entries = [1, 2, 500, 20_000, 64_998, 64_999, 65_000, 65_001, 65_535, 0];
        foreach (var entry in entries)
        {
            commands.Put(6, 3).Put(0, 1).Put(7, 3).Put(0, 1);
            data.Put(entry, 16);
        }
        var first = commands.Put(0x6d, 8).Done();
        run.Step(new(0, 0, entries.Length * 16, 8), [0, 3, 5, 0, 0, (byte)(6 + first.Length), .. first, .. data.Put(0x6d, 8).Done()]);
        return run;
    }

    private static (string Outcomes, string Digest) Inflating(int seed, (int Size, byte[] Data)[] chunks)
    {
        var g = new Generator(seed);
        using var stream = new InflateStream();
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        List<string> outcomes = [];
        foreach (var (size, data) in chunks)
        {
            var input = seed > 0 && g.Below(5) == 0 ? Mutate(ref g, data) : data;
            var expected = seed > 0 && g.Below(6) == 0 ? g.Below(size * 2) : size;
            try
            {
                var output = stream.Inflate(input, expected);
                outcomes.Add("Ok");
                hash.AppendData(output);
            }
            catch (CompressionException error)
            {
                outcomes.Add(error.Failure.ToString());
            }
        }
        return (string.Join(',', outcomes), Convert.ToHexStringLower(hash.GetHashAndReset()));
    }
}
