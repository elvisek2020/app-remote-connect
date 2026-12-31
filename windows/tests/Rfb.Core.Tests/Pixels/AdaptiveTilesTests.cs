// Copyright © 2026 Turing Software, LLC
// SPDX-License-Identifier: Apache-2.0
// Převedeno do C# z Marionette v1.0.2 (Tests/ARDProtocolTests/AdaptiveTilesTests.swift), upraveno pro RemoteApps.
//
// Ručně skládané proudy vycházejí z testů dekodéru pod licencí MIT z andrewtheguy/remotex
// (frontend/wasm/apple-adaptive/src/decoder.rs), © 2026 Andrew Chen.

using System.Globalization;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using Rfb.Core.Desktop;
using Rfb.Core.Pixels;

namespace Rfb.Core.Tests.Pixels;

/// <summary>Zapisuje bity od nejvyššího a konec doplní nulami.</summary>
internal sealed class BitWriter
{
    private readonly List<byte> _bytes = [];
    private ulong _window;
    private int _held;

    public BitWriter Put(int value, int count)
    {
        _window = _window << count | (uint)value & ((1UL << count) - 1);
        _held += count;
        while (_held >= 8)
        {
            _held -= 8;
            _bytes.Add((byte)(_window >> _held));
        }
        return this;
    }

    public BitWriter Ones(int count)
    {
        for (; count > 0; count--) Put(1, 1);
        return this;
    }

    public BitWriter Bits(string text)
    {
        foreach (var character in text)
            if (character is '0' or '1') Put(character - '0', 1);
        return this;
    }

    public byte[] Done()
    {
        if (_held > 0) Put(0, 8 - _held);
        return [.. _bytes];
    }
}

/// <summary>Obdélníky, které Mac s macOS 27.0 poslal pro hodiny v řádku nabídek; zachytil je marionettectl.</summary>
internal static class Captures
{
    public static (PixelRect Rect, byte[] Body)[] Load() =>
    [
        .. Directory.GetFiles(Path.Combine(AppContext.BaseDirectory, "Fixtures", "adaptive"), "*.bin").Order(StringComparer.Ordinal).Select(file =>
        {
            var numbers = Path.GetFileNameWithoutExtension(file).Split('-')[^4..].Select(number => int.Parse(number, CultureInfo.InvariantCulture)).ToArray();
            return (new PixelRect(numbers[0], numbers[1], numbers[2], numbers[3]), File.ReadAllBytes(file));
        }),
    ];
}

internal sealed class Picture
{
    public const uint White = 0xffff_ffff, Black = 0xff00_0000;
    /// <summary>Samé jedničky, takže koeficient je sám svou dekvantizovanou hodnotou.</summary>
    public static readonly byte[] Tables = [2, .. Enumerable.Repeat((byte)1, 128)];

    public readonly AdaptiveTileDecoder Decoder = new();
    public uint[] Pixels;
    private readonly int _width;

    public Picture(int width, int height, bool withTables = true)
    {
        _width = width;
        Pixels = [.. Enumerable.Repeat(Black, width * height)];
        Decoder.Resize(width, height);
        if (withTables) Decode(0, 0, 0, 0, Tables);
    }

    public bool Decode(int x, int y, int width, int height, byte[] body) => Decoder.Decode(body, x, y, width, height, Pixels);

    public uint[] Tile(int x, int y) => [.. Enumerable.Range(0, 64).Select(index => Pixels[(y + index / 8) * _width + x + index % 8])];
}

public class AdaptiveTilesTests
{
    private const uint White = Picture.White, Black = Picture.Black;

    private static uint Rgb(uint red, uint green, uint blue) => Black | red << 16 | green << 8 | blue;

    private static uint[] Solid(uint colour, int count = 64) => [.. Enumerable.Repeat(colour, count)];

    /// <summary>Úplná aktualizace; příkazy i data končí značkou, přesnosti jsou hrubé, jak s nimi Mac začíná.</summary>
    private static byte[] Full(BitWriter commands, BitWriter? data = null)
    {
        byte[] first = commands.Put(0x6d, 8).Done(), second = (data ?? new()).Put(0x6d, 8).Done();
        var offset = 6 + first.Length;
        return [0, 3, 5, (byte)(offset >> 16), (byte)(offset >> 8), (byte)offset, .. first, .. second];
    }

    /// <summary>Příkaz pro jednu dlaždici za jedním bitem, kterým proud začíná.</summary>
    private static BitWriter One(int command) => new BitWriter().Bits("0").Put(command, 3).Bits("0");

    private static byte[] Partial(BitWriter refinement, bool marked = true)
    {
        if (marked) refinement.Put(0x6d, 8).Put(0x76, 8).Put(0x73, 8);
        return [1, 14, 19, .. refinement.Done()];
    }

    /// <summary>Dlaždice DCT se stejnosměrnou složkou jasu −8 a jinak ničím: šedá 127.</summary>
    private static BitWriter FlatTile() => new BitWriter()
        // Není opakování, barva se posílá, první přesnost; obě stejnosměrné složky barvy 0.
        .Bits("0 0 0").Bits("00 00")
        // Jas 0 minus 8: tři jedničky a nula, tři nulové bity, kladné.
        .Bits("1110 000 0")
        .Bits("0 01 0");

    private static void Fails(AdaptiveTilesFailure failure, int value, Action decode)
    {
        var error = Assert.Throws<AdaptiveTilesException>(decode);
        Assert.Equal((failure, value), (error.Failure, error.Value));
    }

    [Fact]
    public void AWhiteTileFillsTheTileAndNothingElse()
    {
        var picture = new Picture(16, 8);
        Assert.True(picture.Decode(0, 0, 8, 8, Full(One(0))));
        Assert.Equal(Solid(White), picture.Tile(0, 0));
        Assert.Equal(Solid(Black), picture.Tile(8, 0));
    }

    [Fact]
    public void ARepeatCoversTheTilesInRowsAndClipsTheEdges()
    {
        var picture = new Picture(24, 16);
        // Pět dlaždic ze šesti jedním příkazem, poslední druhým.
        picture.Decode(0, 0, 20, 12, Full(new BitWriter().Bits("0").Put(0, 3).Bits("1 0011").Put(0, 3).Bits("0")));
        for (var y = 0; y < 16; y++)
            for (var x = 0; x < 24; x++)
                Assert.Equal((x, y, x < 20 && y < 12 ? White : Black), (x, y, picture.Pixels[y * 24 + x]));
    }

    [Fact]
    public void ARepeatOfMoreThanSixteenIsCountedInSevenBitGroups()
    {
        var bits = new BitWriter().Bits("0 1 0011 1 1111").Put(3, 8).Bits("1 1111").Put(0x80 | 5, 8).Put(2, 8)
            .Bits("1 1111").Put(0x80 | 5, 8).Put(0x80 | 2, 8).Put(0xff, 8);
        var reader = new BitReader(bits.Done(), 0);
        Assert.Equal(1, AdaptiveTileDecoder.TilesCovered(ref reader));
        Assert.Equal(5, AdaptiveTileDecoder.TilesCovered(ref reader));
        Assert.Equal(3 + 17, AdaptiveTileDecoder.TilesCovered(ref reader));
        Assert.Equal((2 << 7 | 5) + 17, AdaptiveTileDecoder.TilesCovered(ref reader));
        Assert.Equal((0xff << 14 | 2 << 7 | 5) + 17, AdaptiveTileDecoder.TilesCovered(ref reader));
    }

    [Fact]
    public void SignedNumbersCoverEveryLength()
    {
        // 0; 1; −1; 2 + 1 = 3; −(4 + 2) = −6; 8 + 5 = 13; 16 + 7 = 23, záporné.
        var bits = new BitWriter().Bits("0 0").Bits("0 1 0").Bits("0 1 1").Bits("10 1 0").Bits("110 10 1").Bits("1110 101 0").Bits("11110 111 1");
        var reader = new BitReader(bits.Done(), 0);
        foreach (var expected in new short[] { 0, 1, -1, 3, -6, 13, -23 }) Assert.Equal(expected, AdaptiveTileDecoder.SignedNumber(ref reader));
        // Nejdelší povolený běh jedniček z nezarovnané pozice; o jednu víc už je chyba.
        reader = new BitReader(new BitWriter().Put(0, 7).Ones(38).Bits("0 111 1").Done(), 0);
        reader.Skip(7);
        Assert.Equal(-(8 * 36 + 7), AdaptiveTileDecoder.SignedNumber(ref reader));
        Fails(AdaptiveTilesFailure.BadCoefficients, 0, () =>
        {
            var endless = new BitReader(new BitWriter().Ones(39).Done(), 0);
            AdaptiveTileDecoder.SignedNumber(ref endless);
        });
    }

    [Fact]
    public void PastItsEndAStreamReadsZerosAndIsOnlyThenPast()
    {
        var reader = new BitReader([0xff, 0xff, 0xff], 1);
        Assert.Equal(0xffffu, reader.Get(16));
        Assert.Equal(0u, reader.Get(24));
        reader.Skip(8 * (BitReader.Overread - 3));
        Assert.False(reader.IsPast);
        Assert.Equal(0u, reader.Get(1));
        Assert.True(reader.IsPast);
    }

    [Fact]
    public void ABlackAndWhiteTileIsARowMaskThenItsPixels()
    {
        var picture = new Picture(8, 8);
        // Každý řádek kromě prvního je bílý; první má masku pixelů.
        picture.Decode(0, 0, 8, 8, Full(One(3), new BitWriter().Put(0b0111_1111, 8).Put(0b1000_0001, 8)));
        Assert.Equal([White, Black, Black, Black, Black, Black, Black, White, .. Solid(White, 56)], picture.Tile(0, 0));
    }

    [Fact]
    public void AColouredTileIsOneColourOrTwoAndMayTakeTheLastOnesAgain()
    {
        var picture = new Picture(32, 8);
        var commands = new BitWriter().Bits("0").Put(4, 3).Bits("1 0010");
        var data = new BitWriter();
        // Jedna barva: Y 76, Cb a Cr uprostřed, tedy šedá.
        data.Bits("0 0").Put(76, 8).Put(32, 6).Put(32, 6);
        // Dvě, červená a modrá: každý řádek má masku a jednička je první barva.
        data.Bits("1 0").Put(76, 8).Put(21, 6).Put(63, 6).Put(29, 8).Put(63, 6).Put(26, 6).Put(0, 8);
        for (var row = 0; row < 8; row++) data.Put(0b1111_0000, 8);
        // Znovu ta jedna barva bez čtení a znovu ty dvě.
        data.Bits("0 1").Bits("1 1").Put(0xff, 8);
        picture.Decode(0, 0, 32, 8, Full(commands, data));

        var grey = TileTransform.Pixel(76, 128, 128);
        Assert.Equal(Rgb(76, 76, 76), grey);
        Assert.Equal(Solid(grey), picture.Tile(0, 0));
        uint red = TileTransform.Pixel(76, 84, 252), blue = TileTransform.Pixel(29, 252, 104);
        // Červená je opravdu červená a modrá modrá: kanály nejsou prohozené.
        Assert.True((red >> 16 & 0xff) > 200 && (red & 0xff) < 40);
        Assert.True((blue & 0xff) > 200 && (blue >> 16 & 0xff) < 40);
        Assert.Equal([red, red, red, red, blue, blue, blue, blue], picture.Tile(8, 0)[..8]);
        Assert.Equal(Solid(grey), picture.Tile(16, 0));
        Assert.Equal(Solid(red), picture.Tile(24, 0));
    }

    [Fact]
    public void TwoColoursReusedBeforeAnyWereReadAreTheViewersOwn()
    {
        var picture = new Picture(8, 8);
        var data = new BitWriter().Bits("1 1").Put(0, 8);
        for (var row = 0; row < 8; row++) data.Put(0b1010_1010, 8);
        picture.Decode(0, 0, 8, 8, Full(One(4), data));
        Assert.Equal([White, Rgb(254, 213, 181), White, Rgb(254, 213, 181)], picture.Tile(0, 0)[..4]);
    }

    [Fact]
    public void CopiesTakeTheTileBeforeAndTheTileAbove()
    {
        var picture = new Picture(16, 16);
        // Bílá, její kopie vpravo, pak kopie shora a černá.
        var commands = new BitWriter().Bits("0").Put(0, 3).Bits("0").Put(1, 3).Bits("0").Put(2, 3).Bits("0").Put(3, 3).Bits("0");
        var data = new BitWriter().Put(0, 8);
        for (var row = 0; row < 8; row++) data.Put(0, 8);
        picture.Decode(0, 0, 16, 16, Full(commands, data));
        Assert.Equal(Solid(White), picture.Tile(8, 0));
        Assert.Equal(Solid(White), picture.Tile(0, 8));
        Assert.Equal(Solid(Black), picture.Tile(8, 8));
    }

    [Fact]
    public void ADctTileIsInvertedByTheReferenceTransform()
    {
        var picture = new Picture(8, 8);
        picture.Decode(0, 0, 8, 8, Full(One(5), FlatTile()));
        Assert.Equal(Solid(Rgb(127, 127, 127)), picture.Tile(0, 0));
    }

    [Fact]
    public void ARefinedTileIsCachedAndDrawnAgainByItsIndex()
    {
        var picture = new Picture(16, 8);
        var grey = Solid(Rgb(127, 127, 127));
        picture.Decode(0, 0, 16, 8, Full(new BitWriter().Bits("0").Put(5, 3).Bits("0").Put(0, 3).Bits("0"), FlatTile()));

        // Zpřesnění: jediný koeficient jasu, obě barvy zůstanou na nule a hned končí.
        Assert.True(picture.Decode(0, 0, 8, 8, Partial(new BitWriter().Bits("01").Put(0, 6).Bits("0 1010").Bits("0 1010"))));
        Assert.Equal(grey, picture.Tile(0, 0));
        Assert.Equal(Solid(White), picture.Tile(8, 0));

        // „Ta další“, když se ještě z mezipaměti nekreslilo, je první: ta zpřesněná.
        Assert.True(picture.Decode(8, 0, 8, 8, Full(One(7))));
        Assert.Equal(grey, picture.Tile(8, 0));
        // I podle čísla; číslo, pod kterým nic není, nekreslí nic.
        picture.Decode(0, 0, 8, 8, Full(One(0)));
        picture.Decode(0, 0, 8, 8, Full(One(6), new BitWriter().Put(1, 16)));
        Assert.Equal(grey, picture.Tile(0, 0));
        picture.Decode(0, 0, 8, 8, Full(One(0)));
        picture.Decode(0, 0, 8, 8, Full(One(6), new BitWriter().Put(9, 16)));
        Assert.Equal(Solid(White), picture.Tile(0, 0));
    }

    [Fact]
    public void ATileTheFullUpdateDidNotCodeCannotBeRefined()
    {
        var picture = new Picture(8, 8);
        picture.Decode(0, 0, 8, 8, Full(One(0)));
        var refinement = Partial(new BitWriter().Bits("01").Put(0, 6).Bits("0 1010").Bits("0 1010"), marked: false);
        Fails(AdaptiveTilesFailure.Unrefinable, 0, () => picture.Decode(0, 0, 8, 8, refinement));
    }

    [Fact]
    public void APartialCopyRepeatsTheFullUpdatesCopy()
    {
        var picture = new Picture(16, 8);
        picture.Decode(0, 0, 16, 8, Full(new BitWriter().Bits("0").Put(0, 3).Bits("0").Put(1, 3).Bits("0")));
        picture.Pixels[8] = Black;
        picture.Pixels[0] = Rgb(1, 2, 3);
        picture.Decode(0, 0, 16, 8, Partial(new BitWriter().Bits("00 10")));
        Assert.Equal(Rgb(1, 2, 3), picture.Pixels[8]);
    }

    [Fact]
    public void WhatDoesNotFitOrDoesNotEndOnItsMarkIsRefused()
    {
        var picture = new Picture(8, 8, withTables: false);
        var body = Full(One(0));
        Fails(AdaptiveTilesFailure.NoTables, 0, () => picture.Decode(0, 0, 8, 8, body));
        Assert.False(picture.Decoder.HasTables);
        Assert.False(picture.Decode(0, 0, 0, 0, Picture.Tables));
        Assert.True(picture.Decoder.HasTables);
        Fails(AdaptiveTilesFailure.OutOfBounds, 0, () => picture.Decode(0, 0, 16, 8, body));
        Fails(AdaptiveTilesFailure.OutOfBounds, 0, () => picture.Decode(8, 0, 0, 0, body));
        Fails(AdaptiveTilesFailure.OutOfBounds, 0, () => picture.Decode(1, 1, int.MaxValue, int.MaxValue, body));
        Fails(AdaptiveTilesFailure.MissingMark, 0, () => picture.Decode(0, 0, 8, 8, [.. body[..^1], 0]));
        Fails(AdaptiveTilesFailure.WrongTableLength, 2, () => picture.Decode(0, 0, 0, 0, [2, 1]));
        Fails(AdaptiveTilesFailure.UnknownKind, 7, () => picture.Decode(0, 0, 8, 8, [7]));
        Fails(AdaptiveTilesFailure.TooShort, 0, () => picture.Decode(0, 0, 8, 8, []));
        Fails(AdaptiveTilesFailure.TooShort, 3, () => picture.Decode(0, 0, 8, 8, [0, 3, 5]));
        Fails(AdaptiveTilesFailure.BadDataOffset, 0x010000, () => picture.Decode(0, 0, 8, 8, [0, 3, 5, 1, 0, 0]));
        Assert.Throws<ArgumentException>(() => picture.Decoder.Decode(body, 0, 0, 8, 8, new uint[63]));
        Assert.Throws<ArgumentOutOfRangeException>(() => picture.Decoder.Resize(65535, 65535));
    }

    [Fact]
    public void AStreamThatNeverEndsIsRefusedNotReadForEver()
    {
        var picture = new Picture(64, 64);
        // Příkazy dojdou dávno před 64. dlaždicí; nuly za nimi se čtou jako další bílé, dokud neselžou značky.
        Assert.Throws<AdaptiveTilesException>(() => picture.Decode(0, 0, 64, 64, [0, 3, 5, 0, 0, 6, 0, 0]));
        // Částečná aktualizace ze samých nul nechá dlaždice být a pak nemá značky.
        Assert.Throws<AdaptiveTilesException>(() => picture.Decode(0, 0, 64, 64, [1, 14, 19, 0]));
    }

    [Fact]
    public void RandomBodiesNeverCrashOrWriteOutsideTheFramebuffer()
    {
        var generator = new PixelVectorTests.Generator(3);
        for (var round = 0; round < 300; round++)
        {
            var picture = new Picture(40, 24);
            // Za obrazem 40 × 24 leží pás, na který dekodér nesmí sáhnout.
            picture.Pixels = [.. picture.Pixels, .. Solid(0x1234_5678, 40 * 8)];
            for (var step = 0; step < 6; step++)
            {
                var body = generator.Bytes(1 + generator.Below(400));
                body[0] = (byte)generator.Below(2);
                if (body.Length > 6 && body[0] == 0) (body[3], body[4], body[5]) = (0, 0, (byte)(6 + generator.Below(Math.Min(body.Length, 255) - 5)));
                int x = generator.Below(40), y = generator.Below(24);
                try
                {
                    picture.Decode(x, y, 1 + generator.Below(40 - x), 1 + generator.Below(24 - y), body);
                }
                catch (AdaptiveTilesException)
                {
                }
            }
            Assert.All(picture.Pixels[(40 * 24)..], pixel => Assert.Equal(0x1234_5678u, pixel));
        }
    }

    private static int[] Inverse(params (int Index, short Value)[] coefficients)
    {
        Block64<short> block = default;
        foreach (var (index, value) in coefficients) block[index] = value;
        Block64<int> samples = default;
        TileTransform.InverseDct(block, Ones(1), ref samples);
        return ((ReadOnlySpan<int>)samples).ToArray();
    }

    private static Block64<int> Ones(int value)
    {
        Block64<int> table = default;
        ((Span<int>)table).Fill(value);
        return table;
    }

    [Fact]
    public void TheReferenceTransformMatchesItsKnownOutputs()
    {
        // Samotná stejnosměrná složka je průměr, k tomu zaokrouhlení transformace.
        Assert.All(Inverse((0, 80)), sample => Assert.Equal(138, sample));
        // Jedna vodorovná frekvence: všechny řádky stejné, liché kolem středu.
        var wave = Inverse((1, 100));
        for (var index = 0; index < 64; index++)
        {
            Assert.Equal(wave[index % 8], wave[index]);
            Assert.Equal(wave[index] - 128, 128 - wave[index / 8 * 8 + 7 - index % 8]);
        }
        Assert.True(wave[0] > wave[3] && wave[3] > 128);
        // Vzorky mimo rozsah se zastaví na kraji, nepřetočí se.
        Assert.All(Inverse((0, 2000)), sample => Assert.Equal(255, sample));
        Assert.All(Inverse((0, -2000)), sample => Assert.Equal(0, sample));
    }

    /// <summary>Rychlá cesta na 32 bitů musí dát totéž co 64bitová, nebo se vzdát – i těsně u své meze.</summary>
    [Fact]
    public void TheNarrowTransformAgreesWithTheWideOne()
    {
        var generator = new PixelVectorTests.Generator(11);
        int agreed = 0, refused = 0;
        for (var round = 0; round < 60_000; round++)
        {
            Block64<short> block = default;
            var limit = 1 << (3 + generator.Below(13));
            for (var left = 1 + generator.Below(64); left > 0; left--) block[generator.Below(64)] = (short)(generator.Below(2 * limit) - limit);
            // Všechny koeficienty na kraji a se stejným znaménkem dají největší možné mezisoučty.
            if (round % 50 == 0) for (var index = 0; index < 64; index++) block[index] = (short)(generator.Below(2) == 0 ? limit / 2 - 1 : -limit / 2);
            var table = Ones(1 + generator.Below(round % 3 == 0 ? 255 : 3));
            Block64<int> narrow = default, wide = default;
            TileTransform.InverseDctWide(block, table, ref wide);
            if (!TileTransform.TryInverseDctNarrow(block, table, ref narrow))
            {
                refused++;
                continue;
            }
            agreed++;
            Assert.True(((ReadOnlySpan<int>)wide).SequenceEqual(narrow));
        }
        Assert.True(agreed > 10_000 && refused > 1000, $"{agreed}, {refused}");
    }

    [Fact]
    public void AMacsOwnRectanglesDecodeToTheirLastTile()
    {
        var picture = new Picture(2048, 64, withTables: false);
        foreach (var (index, (rect, body)) in Captures.Load().Index())
        {
            // Proud musí skončit přesně na své značce; jediný špatně přečtený bit kdekoli a neskončí.
            Assert.Equal(index > 0, picture.Decode(rect.X, rect.Y, rect.Width, rect.Height, body));
        }
        for (var y = 0; y < 64; y++) Assert.Equal(-1, picture.Pixels.AsSpan(y * 2048, 1752).IndexOfAnyExcept(Black));
        // Hodiny jsou světlý text v řádku nabídek: světlé i tmavé pixely, nic křiklavého.
        var light = 0;
        for (var y = 8; y < 56; y++)
            foreach (var pixel in picture.Pixels.AsSpan(y * 2048 + 1752, 296))
                if ((pixel & 0xff) > 200 && (pixel >> 8 & 0xff) > 200 && (pixel >> 16 & 0xff) > 200) light++;
        Assert.InRange(light, 301, 48 * 296 / 4 - 1);
        Assert.Equal(
            "f39cbc17c9377392ebc929922f5dba500187ff331320e2884f513fe704ba2680",
            Convert.ToHexStringLower(SHA256.HashData(MemoryMarshal.AsBytes(picture.Pixels.AsSpan()))));
    }
}
