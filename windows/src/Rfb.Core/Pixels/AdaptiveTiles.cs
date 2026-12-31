// Copyright © 2026 Turing Software, LLC
// SPDX-License-Identifier: Apache-2.0
// Převedeno do C# z Marionette v1.0.2 (ARDProtocol/AdaptiveTiles.swift), upraveno pro RemoteApps.
//
// Pravidla dekódování vycházejí z popisu (docs/apple-vnc-889.md) a dekodéru pod licencí MIT
// (frontend/wasm/apple-adaptive/src/decoder.rs) z andrewtheguy/remotex, © 2026 Andrew Chen.

namespace Rfb.Core.Pixels;

public enum AdaptiveTilesFailure
{
    /// <summary>Tělo je kratší než jeho vlastní hlavička.</summary>
    TooShort,
    UnknownKind,
    WrongTableLength,
    /// <summary>Obraz přišel dřív než kvantizační tabulky.</summary>
    NoTables,
    OutOfBounds,
    BadDataOffset,
    /// <summary>Proud došel před poslední dlaždicí obdélníku.</summary>
    Overrun,
    /// <summary>Proud neskončil svou značkou.</summary>
    MissingMark,
    BadCoefficients,
    /// <summary>Částečná aktualizace zpřesňuje dlaždici, kterou poslední úplná nezakódovala koeficienty.</summary>
    Unrefinable,
}

/// <param name="value">Délka, druh, posun nebo nalezená značka – podle druhu chyby.</param>
public sealed class AdaptiveTilesException(AdaptiveTilesFailure failure, int value = 0) : Exception($"Chybná data adaptivního obrazu: {failure} ({value}).")
{
    public AdaptiveTilesFailure Failure { get; } = failure;
    public int Value { get; } = value;
}

/// <summary>
/// Dekóduje obraz, který Mac posílá ve Standardním režimu při adaptivní kvalitě (kódování 0x3f3), po dlaždicích 8 × 8.
/// První bajt těla říká, co v něm je:
/// 2 = kvantizační tabulky, jednou před prvním obrazem;
/// 0 = úplná aktualizace: každá dlaždice obdélníku nahrubo – barvou, kopií souseda, z mezipaměti nebo koeficienty DCT bez nejnižších bitů;
/// 1 = částečná aktualizace, která dlaždicím poslední úplné dodá vynechané bity.
/// </summary>
/// <remarks>
/// Mac kóduje každou aktualizaci proti tomu, co si prohlížeč udělal z předchozích. Dekodér si proto pamatuje každou dlaždici
/// a mezipaměť zpřesněných a chová se jako prohlížeč od Applu i k datům, která nejsou v pořádku. Není pro souběžné použití.
/// </remarks>
public sealed class AdaptiveTileDecoder
{
    private const byte FullUpdate = 0;
    private const byte PartialUpdate = 1;
    private const byte TablesUpdate = 2;
    private const int TablesLength = 129;
    private const uint Mark = 0x6d;
    /// <summary>Dlaždice v mezipaměti se číslují od 1, zapisují do 64 999 a pak zase od 1; číst jde do 65 000.</summary>
    private const int CacheReadLimit = 65_000;
    private const int CacheWriteLimit = 64_999;
    private const int CachedY = 64;
    private const int CachedCr = 15;
    private const int CachedCb = 20;
    private const int CacheEntrySize = CachedY + CachedCr + CachedCb;
    /// <summary>Do tolika pixelů se žádný výpočet pozice (ani o osm řádků vedle) nedostane za rozsah int.</summary>
    internal const int MaximumPixels = 1 << 27;

    private const uint White = 0xffff_ffff;
    private const uint Black = 0xff00_0000;

    private static ReadOnlySpan<byte> PartialMarks => [0x6d, 0x76, 0x73];

    /// <summary>Cikcak z JPEGu: kde v bloku leží k-tý koeficient. Položky navíc jsou pro běh, který přečte přes konec.</summary>
    private static ReadOnlySpan<byte> Natural =>
    [
        0, 1, 8, 16, 9, 2, 3, 10, 17, 24, 32, 25, 18, 11, 4, 5, 12, 19, 26, 33, 40, 48, 41, 34, 27, 20,
        13, 6, 7, 14, 21, 28, 35, 42, 49, 56, 57, 50, 43, 36, 29, 22, 15, 23, 30, 37, 44, 51, 58, 59,
        52, 45, 38, 31, 39, 46, 53, 60, 61, 54, 47, 55, 62, 63, 63, 63, 63, 63, 63, 63, 63, 63, 63, 63,
        63, 63, 63, 63, 63, 63,
    ];

    /// <summary>Co po dlaždici z úplné aktualizace zůstane, aby ji částečná mohla zpřesnit.</summary>
    private struct Coded
    {
        /// <summary>Jas v cikcakovém pořadí, každý koeficient v bajtu se znaménkem.</summary>
        public Block64<sbyte> Y;
        public byte Precision;
        public sbyte Cr;
        public sbyte Cb;
        /// <summary>Dlaždici už někdy zakódovala úplná aktualizace, takže má barvu, kterou jde zpřesnit.</summary>
        public bool HasChroma;
    }

    private struct TileRecord
    {
        public Coded Coded;
        /// <summary>Úplná aktualizace, která dlaždici naposledy kreslila.</summary>
        public uint Update;
        /// <summary>Dlaždice, ze které ji zkopírovala, nebo −1, a pixel, na kterém kopie začínala.</summary>
        public int CopiedTile;
        public int CopiedPixel;
    }

    private struct Refined
    {
        /// <summary>V cikcakovém pořadí, jak ho drží mezipaměť; barva je v přirozeném.</summary>
        public Block64<sbyte> Y;
        public Block64<short> Cr;
        public Block64<short> Cb;
    }

    private int _tilesAcross;
    private TileRecord[] _tiles = [];
    private QuantizationTables? _tables;
    private uint _updates;
    /// <summary>Dlaždice jedna za druhou; pole vznikne až s první z nich.</summary>
    private sbyte[] _cache = [];
    private uint _cachedCount;
    private int _lastWritten;
    /// <summary>Číslo, pod kterým se naposledy kreslilo z mezipaměti; od něj se počítá „ta další“.</summary>
    private ushort _lastDrawn;

    public int Width { get; private set; }
    public int Height { get; private set; }
    public bool HasTables => _tables is not null;

    /// <summary>Začne znovu pro obraz nové velikosti. Tabulky a mezipaměť změnu velikosti přežijí, stejně jako na Macu.</summary>
    public void Resize(int width, int height)
    {
        width = Math.Max(0, width);
        height = Math.Max(0, height);
        ArgumentOutOfRangeException.ThrowIfGreaterThan((long)width * height, MaximumPixels, nameof(width));
        Width = width;
        Height = height;
        _tilesAcross = (int)((width + 7L) / 8);
        _tiles = new TileRecord[width == 0 || height == 0 ? 0 : _tilesAcross * (int)((height + 7L) / 8)];
        foreach (ref var tile in _tiles.AsSpan()) tile.CopiedTile = -1;
    }

    /// <summary>Nakreslí tělo jednoho obdélníku (bajty za jeho délkou) do <paramref name="pixels"/>, kde jsou řádky obrazu za sebou
    /// a modrá je v nejnižším bajtu. Vrací, zda kreslil; tabulky nekreslí.</summary>
    /// <remarks>Po chybě v obrazu zůstane, co se stihlo nakreslit.</remarks>
    public bool Decode(ReadOnlySpan<byte> body, int x, int y, int width, int height, Span<uint> pixels)
    {
        if (body.IsEmpty) throw new AdaptiveTilesException(AdaptiveTilesFailure.TooShort);
        switch (body[0])
        {
            case TablesUpdate:
                if (body.Length != TablesLength) throw new AdaptiveTilesException(AdaptiveTilesFailure.WrongTableLength, body.Length);
                _tables = new QuantizationTables(body.Slice(1, 64), body.Slice(65, 64));
                return false;
            case FullUpdate or PartialUpdate:
                if (pixels.Length < (long)Width * Height) throw new ArgumentException("Pole pixelů je menší než obraz.", nameof(pixels));
                if (x < 0 || y < 0 || width < 0 || height < 0 || x >= Width || width > Width - x || y >= Height || height > Height - y)
                    throw new AdaptiveTilesException(AdaptiveTilesFailure.OutOfBounds);
                // Obdélník leží v obrazu, takže i každá jeho dlaždice má svůj záznam a její oříznutá část své pixely.
                var scan = new Scan(x, y, width, height, _tilesAcross, Width);
                var canvas = new Canvas(pixels, Width);
                if (body[0] == FullUpdate) Full(ref scan, body, canvas); else Partial(ref scan, body, canvas);
                return true;
            default:
                throw new AdaptiveTilesException(AdaptiveTilesFailure.UnknownKind, body[0]);
        }
    }

    // Úplné aktualizace

    private void Full(ref Scan scan, ReadOnlySpan<byte> body, Canvas canvas)
    {
        if (body.Length < 6) throw new AdaptiveTilesException(AdaptiveTilesFailure.TooShort, body.Length);
        var tables = _tables ?? throw new AdaptiveTilesException(AdaptiveTilesFailure.NoTables);
        var offset = body[3] << 16 | body[4] << 8 | body[5];
        if (offset > body.Length) throw new AdaptiveTilesException(AdaptiveTilesFailure.BadDataOffset, offset);
        var commands = new BitReader(body, 6);
        var data = new BitReader(body, offset);
        // Jeden bit prohlížeč přeskakuje.
        commands.Skip(1);
        _updates++;

        Span<uint> drawn = stackalloc uint[64], transformed = stackalloc uint[64];
        var single = Black;
        // Čím kreslí dvoubarevná dlaždice, která chce předchozí barvy dřív, než nějaké přišly.
        var (set, clear) = (0xffff_ffffu, 0xfffe_d5b5u);
        var block = default(CoarseBlock);
        var lastCoded = -1;
        // Kde je předchozí dlaždice, kterou bere „kopie předchozí“; u první dlaždice aktualizace ona sama.
        var before = scan.Pixel;
        while (true)
        {
            if (commands.IsPast) throw new AdaptiveTilesException(AdaptiveTilesFailure.Overrun);
            var command = commands.Get(3);
            for (var left = TilesCovered(ref commands); left > 0; left--)
            {
                var index = scan.Index;
                var here = scan.Pixel;
                ref var tile = ref _tiles[index];
                tile.Update = _updates;
                tile.CopiedTile = -1;
                switch (command)
                {
                    case 0:
                        canvas.Fill(scan, White);
                        break;
                    case 1:
                        if (index >= 1) (tile.CopiedTile, tile.CopiedPixel) = (index - 1, before);
                        canvas.Copy(scan, before, drawn);
                        break;
                    case 2:
                        var above = here - 8 * Width;
                        if (index >= _tilesAcross) (tile.CopiedTile, tile.CopiedPixel) = (index - _tilesAcross, Math.Max(above, 0));
                        canvas.Copy(scan, above, drawn);
                        break;
                    case 3:
                        Masked(ref data, drawn, White, Black);
                        canvas.Write(scan, drawn);
                        break;
                    case 4:
                        var two = data.Bit();
                        var reuse = data.Bit();
                        if (two)
                        {
                            if (!reuse) (set, clear) = (Colour(ref data), Colour(ref data));
                            Masked(ref data, drawn, set, clear);
                            canvas.Write(scan, drawn);
                        }
                        else
                        {
                            if (!reuse) single = Colour(ref data);
                            canvas.Fill(scan, single);
                        }
                        break;
                    case 5:
                        // Opakování předchozí dlaždice DCT: tytéž koeficienty, tedy tytéž pixely.
                        if (data.Bit())
                        {
                            if (lastCoded >= 0) tile.Coded = _tiles[lastCoded].Coded;
                            else TileTransform.Render(block.Y, block.Cb, block.Cr, tables, transformed);
                        }
                        else
                        {
                            Expand(ref data, ref block, body[1], body[2], ref tile.Coded);
                            TileTransform.Render(block.Y, block.Cb, block.Cr, tables, transformed);
                        }
                        lastCoded = index;
                        canvas.Write(scan, transformed);
                        break;
                    case 6:
                        if (DrawCached((ushort)data.Get(16), tables, drawn)) canvas.Write(scan, drawn);
                        break;
                    default:
                        if (DrawCached((ushort)(_lastDrawn + 1), tables, drawn)) canvas.Write(scan, drawn);
                        break;
                }
                before = here;
                if (!scan.Advance()) continue;
                ExpectMark(ref commands, Mark);
                ExpectMark(ref data, Mark);
                return;
            }
            if (data.IsPast) throw new AdaptiveTilesException(AdaptiveTilesFailure.Overrun);
        }
    }

    private static void ExpectMark(ref BitReader bits, uint expected)
    {
        var found = bits.Get(8);
        if (found != expected) throw new AdaptiveTilesException(AdaptiveTilesFailure.MissingMark, (int)found);
    }

    /// <summary>Kolik dlaždic příkaz pokrývá.</summary>
    internal static int TilesCovered(ref BitReader bits)
    {
        if (!bits.Bit()) return 1;
        var few = (int)bits.Get(4);
        if (few != 15) return few + 2;
        var first = (int)bits.Get(8);
        if ((first & 0x80) == 0) return first + 17;
        var second = (int)bits.Get(8);
        if ((second & 0x80) == 0) return (second << 7 | first & 0x7f) + 17;
        var third = (int)bits.Get(8);
        return (third << 14 | (second & 0x7f) << 7 | first & 0x7f) + 17;
    }

    /// <summary>Číslo se znaménkem: k jedniček a nula, pak nízké bity hodnoty a znaménko.</summary>
    internal static short SignedNumber(ref BitReader bits)
    {
        // Nejdelší platné číslo má 38 + 1 + 3 + 1 bitů, takže se celé vejde do jednoho náhledu.
        var window = bits.Peek();
        var ones = BitReader.LeadingOnes(window);
        if (ones >= 39) throw new AdaptiveTilesException(AdaptiveTilesFailure.BadCoefficients);
        window <<= ones + 1;
        if (ones == 0)
        {
            var isZero = window >> 63 == 0;
            bits.Skip(isZero ? 2 : 3);
            return isZero ? (short)0 : (window << 1) >> 63 == 0 ? (short)1 : (short)-1;
        }
        var extra = Math.Min(ones, 3);
        var low = (int)(window >> (64 - extra));
        var magnitude = ones switch { 1 => 2 + low, 2 => 4 + low, _ => 8 * (ones - 2) + low };
        bits.Skip(ones + 1 + extra + 1);
        return (short)((window << extra) >> 63 == 0 ? magnitude : -magnitude);
    }

    /// <summary>Maska řádků a za ní pro každý řádek s nulovým bitem maska pixelů; řádek s jedničkou je celý barvou <paramref name="set"/>.</summary>
    private static void Masked(ref BitReader data, scoped Span<uint> tile, uint set, uint clear)
    {
        var rows = data.Get(8);
        for (var row = 0; row < 8; row++)
        {
            var mask = (rows & 0x80u >> row) != 0 ? 0xff : data.Get(8);
            var line = tile.Slice(row * 8, 8);
            for (var column = 0; column < line.Length; column++) line[column] = (mask & 0x80u >> column) != 0 ? set : clear;
        }
    }

    /// <summary>Barva: osm bitů Y a horních šest bitů Cb a Cr.</summary>
    private static uint Colour(ref BitReader data)
    {
        var bits = (int)data.Get(20);
        return TileTransform.Pixel(bits >> 12, (bits >> 6 & 0x3f) << 2, (bits & 0x3f) << 2);
    }

    /// <summary>Dlaždice DCT z úplné aktualizace: jas v přirozeném pořadí a z barvy jen stejnosměrné složky.</summary>
    private struct CoarseBlock
    {
        public Block64<short> Y;
        public short Cb;
        public short Cr;
    }

    /// <summary>Dlaždice DCT z úplné aktualizace, za bitem opakování: bity barvy a přesnosti, stejnosměrné složky barvy, jsou-li poslané,
    /// stejnosměrná složka jasu a jeho ostatní koeficienty. <paramref name="block"/> vstupuje jako předchozí dlaždice.</summary>
    private static void Expand(ref BitReader data, ref CoarseBlock block, byte precision0, byte precision1, ref Coded record)
    {
        var keepsChroma = data.Bit();
        var precision = data.Bit() ? precision1 : precision0;
        if (!keepsChroma)
        {
            // Polovina předchozí hodnoty zaokrouhlená k nule, minus číslo, krát dvě; přetečení se zahazuje.
            block.Cb = (short)((block.Cb / 2 - SignedNumber(ref data)) * 2);
            block.Cr = (short)((block.Cr / 2 - SignedNumber(ref data)) * 2);
        }
        var dc = (short)(block.Y[0] - SignedNumber(ref data));
        block.Y = default;
        block.Y[0] = dc;
        Coded coded = default;
        coded.Precision = precision;
        coded.HasChroma = true;
        coded.Cr = (sbyte)block.Cr;
        coded.Cb = (sbyte)block.Cb;
        coded.Y[0] = (sbyte)dc;

        var fine = precision >= 15;
        var natural = Natural;
        Span<short> y = block.Y;
        Span<sbyte> kept = coded.Y;
        for (var k = 1; k < 64;)
        {
            // Nejdelší koeficient má 1 + 32 + 1 + 3 + 1 bitů, do náhledu se vejde celý.
            var window = data.Peek();
            var isEarly = k < 6;
            // Koeficient přichází bez nejnižších bitů: jednotka je 1 posunutá doleva o tolik.
            var shift = k < precision ? (fine ? 1 : 3) : (fine ? 3 : 4);
            int value;
            if (window >> 63 != 0)
            {
                var ones = BitReader.LeadingOnes(window) - 1;
                if (isEarly && ones >= 33) throw new AdaptiveTilesException(AdaptiveTilesFailure.BadCoefficients);
                if (!isEarly && ones >= 19)
                {
                    // Prohlížeč si nechá, co má, a záznam dlaždice nechá, jak byl.
                    data.Skip(1 + 19);
                    return;
                }
                window <<= ones + 2;
                int extra, start;
                if (isEarly) (extra, start) = ones < 4 ? (2, 2 + 4 * ones) : (3, 18 + 8 * (ones - 4));
                else (extra, start) = ones switch { 0 => (1, 2), 1 => (2, 4), _ => (3, 8 * (ones - 1)) };
                var magnitude = start + (int)(window >> (64 - extra));
                value = (window << extra) >> 63 != 0 ? -magnitude : magnitude;
                data.Skip(ones + 2 + extra + 1);
            }
            else
            {
                var code = (int)(window >> 61);
                if (code == 0b000)
                {
                    data.Skip(3);
                    k++;
                    continue;
                }
                if (code == 0b001)
                {
                    if (window << 3 >> 63 == 0)
                    {
                        data.Skip(4);
                        break;
                    }
                    data.Skip(6);
                    k += SkippedCoefficients(ref data, (int)(window << 4 >> 62), k);
                    continue;
                }
                data.Skip(3);
                value = code == 0b010 ? 1 : -1;
            }
            value <<= shift;
            y[natural[k]] = (short)value;
            kept[k] = (sbyte)value;
            k++;
        }
        record = coded;
    }

    private static int SkippedCoefficients(ref BitReader data, int code, int k)
    {
        var run = code + 3;
        if (code != 3) return run;
        uint more;
        do
        {
            more = data.Get(3);
            run += (int)more;
        } while (more == 7 && k + (run & 0xff) < 64);
        run &= 0xff;
        return k + run <= 63 ? run : throw new AdaptiveTilesException(AdaptiveTilesFailure.BadCoefficients);
    }

    // Částečné aktualizace

    private void Partial(ref Scan scan, ReadOnlySpan<byte> body, Canvas canvas)
    {
        if (body.Length < 3) throw new AdaptiveTilesException(AdaptiveTilesFailure.TooShort, body.Length);
        var tables = _tables ?? throw new AdaptiveTilesException(AdaptiveTilesFailure.NoTables);
        int crCount = Math.Min((int)body[1], 64), cbCount = Math.Min((int)body[2], 64);
        var bits = new BitReader(body, 3);
        Span<uint> drawn = stackalloc uint[64];
        while (true)
        {
            ref readonly var tile = ref _tiles[scan.Index];
            switch (bits.Get(2))
            {
                case 0:
                    break;
                case 1:
                    Refine(ref bits, tile.Coded, crCount, cbCount, out var refined);
                    Block64<short> y = default;
                    for (var index = 0; index < 64; index++) y[Natural[index]] = refined.Y[index];
                    TileTransform.Render(y, refined.Cb, refined.Cr, tables, drawn);
                    Store(refined);
                    canvas.Write(scan, drawn);
                    break;
                case 2:
                    // Kopie, kterou udělala úplná aktualizace, dokud zdrojová dlaždice pochází z téže.
                    if (tile.CopiedTile >= 0 && _tiles[tile.CopiedTile].Update == tile.Update) canvas.Copy(scan, tile.CopiedPixel, drawn);
                    break;
                default:
                    var entry = bits.Bit() ? (ushort)(_lastDrawn + 1) : (ushort)bits.Get(16);
                    if (DrawCached(entry, tables, drawn)) canvas.Write(scan, drawn);
                    break;
            }
            if (scan.Advance())
            {
                foreach (var expected in PartialMarks) ExpectMark(ref bits, expected);
                return;
            }
            if (bits.IsPast) throw new AdaptiveTilesException(AdaptiveTilesFailure.Overrun);
        }
    }

    /// <summary>Bity, které úplná aktualizace z koeficientů jasu vynechala, a barva kódovaná jako v JPEGu.</summary>
    private static void Refine(ref BitReader bits, in Coded coded, int crCount, int cbCount, out Refined refined)
    {
        refined = default;
        int precision = coded.Precision;
        var count = (int)bits.Get(6) + 1;
        var fine = precision >= 15;
        refined.Y[0] = coded.Y[0];
        for (var k = 1; k < count; k++)
        {
            var coefficient = coded.Y[k];
            if (coefficient != 0) refined.Y[k] = Further(ref bits, coefficient, k < precision ? (fine ? 1 : 3) : (fine ? 3 : 4));
            // Pod přesností jemné dlaždice nula skoro stačí: bit, a je-li nastavený, znaménko k jedničce.
            else if (fine && k < precision) refined.Y[k] = UnitOrZero(ref bits);
            else refined.Y[k] = (sbyte)SignedNumber(ref bits);
        }
        if (!coded.HasChroma) throw new AdaptiveTilesException(AdaptiveTilesFailure.Unrefinable);
        Chroma(ref bits, coded.Cr, crCount, ref refined.Cr);
        Chroma(ref bits, coded.Cb, cbCount, ref refined.Cb);
    }

    /// <summary>Posune koeficient dál od nuly o dalších <paramref name="width"/> bitů; přetečení bajtu se zahazuje.</summary>
    private static sbyte Further(ref BitReader bits, sbyte coefficient, int width)
    {
        var more = (int)bits.Get(width);
        return (sbyte)(coefficient < 0 ? coefficient - more : coefficient + more);
    }

    private static sbyte UnitOrZero(ref BitReader bits) => !bits.Bit() ? (sbyte)0 : bits.Bit() ? (sbyte)-1 : (sbyte)1;

    private static void Chroma(ref BitReader bits, sbyte dc, int count, ref Block64<short> block)
    {
        block[0] = dc == 0 ? UnitOrZero(ref bits) : Further(ref bits, dc, 1);
        for (var k = 0; k < count; k++)
        {
            var symbol = LuminanceHuffman.Decode(ref bits);
            var run = symbol >> 4;
            var size = symbol & 15;
            k += run;
            if (size == 0)
            {
                if (run != 15) break;
                continue;
            }
            var value = (int)bits.Get(size);
            if (value < 1 << (size - 1)) value += 1 - (1 << size);
            // Nejvýš 63 + 15 + 1; přesně proto má cikcak položky navíc.
            block[Natural[k + 1]] = (short)value;
        }
    }

    // Mezipaměť

    /// <summary>Uloží zpřesněnou dlaždici pod další číslo: 64 koeficientů Y, 15 Cr a 20 Cb v cikcakovém pořadí.</summary>
    private void Store(in Refined refined)
    {
        if (_cache.Length == 0) _cache = new sbyte[(CacheReadLimit + 1) * CacheEntrySize];
        _cachedCount++;
        _lastWritten = _lastWritten == CacheWriteLimit ? 1 : _lastWritten + 1;
        var entry = _cache.AsSpan(_lastWritten * CacheEntrySize, CacheEntrySize);
        ((ReadOnlySpan<sbyte>)refined.Y).CopyTo(entry);
        for (var index = 0; index < CachedCr; index++) entry[CachedY + index] = (sbyte)refined.Cr[Natural[index]];
        for (var index = 0; index < CachedCb; index++) entry[CachedY + CachedCr + index] = (sbyte)refined.Cb[Natural[index]];
    }

    /// <summary>Připraví dlaždici z mezipaměti, pokud tam nějaká je; „ta další“ se pak počítá od ní.</summary>
    private bool DrawCached(ushort number, QuantizationTables tables, Span<uint> tile)
    {
        if (number == 0 || number > CacheReadLimit || number > _cachedCount || _cache.Length == 0) return false;
        ReadOnlySpan<sbyte> entry = _cache.AsSpan(number * CacheEntrySize, CacheEntrySize);
        Block64<short> y = default, cr = default, cb = default;
        for (var index = 0; index < CachedY; index++) y[Natural[index]] = entry[index];
        for (var index = 0; index < CachedCr; index++) cr[Natural[index]] = entry[CachedY + index];
        for (var index = 0; index < CachedCb; index++) cb[Natural[index]] = entry[CachedY + CachedCr + index];
        TileTransform.Render(y, cb, cr, tables, tile);
        _lastDrawn = number;
        return true;
    }

    /// <summary>Dlaždice obdélníku po řádcích, zleva doprava a shora dolů.</summary>
    private struct Scan(int x, int y, int width, int height, int tilesAcross, int pictureWidth)
    {
        private int _dx;
        private int _dy;
        private int _rowStart = (y >> 3) * tilesAcross + (x >> 3);

        /// <summary>Pořadí mezi dlaždicemi celého obrazu.</summary>
        public int Index { get; private set; } = (y >> 3) * tilesAcross + (x >> 3);
        /// <summary>Kde v obrazu leží levý horní pixel dlaždice.</summary>
        public readonly int Pixel => (y + _dy) * pictureWidth + x + _dx;
        /// <summary>Kolik z dlaždice obdélník pokrývá.</summary>
        public readonly int Columns => Math.Min(width - _dx, 8);
        public readonly int Rows => Math.Min(height - _dy, 8);

        /// <summary>Jde dál. Vrací, zda právě hotová dlaždice byla poslední.</summary>
        public bool Advance()
        {
            _dx += 8;
            if (_dx < width)
            {
                Index++;
                return false;
            }
            _dy += 8;
            if (_dy >= height) return true;
            _dx = 0;
            _rowStart += tilesAcross;
            Index = _rowStart;
            return false;
        }
    }

    /// <summary>Pixely volajícího a jak se jich dlaždice dotýkají.</summary>
    private readonly ref struct Canvas(Span<uint> pixels, int width)
    {
        private readonly Span<uint> _pixels = pixels;

        /// <summary>Nakreslí z dlaždice tu část, kterou obdélník pokrývá.</summary>
        public void Write(in Scan scan, ReadOnlySpan<uint> tile)
        {
            int start = scan.Pixel, columns = scan.Columns, rows = scan.Rows;
            if (columns == 8)
                for (var row = 0; row < rows; row++) tile.Slice(row * 8, 8).CopyTo(_pixels.Slice(start + row * width, 8));
            else
                for (var row = 0; row < rows; row++) tile.Slice(row * 8, columns).CopyTo(_pixels[(start + row * width)..]);
        }

        public void Fill(in Scan scan, uint colour)
        {
            int start = scan.Pixel, columns = scan.Columns, rows = scan.Rows;
            for (var row = 0; row < rows; row++) _pixels.Slice(start + row * width, columns).Fill(colour);
        }

        /// <summary>Zkopíruje osm řádků po osmi pixelech od pixelu <paramref name="from"/>; obraz se čte jako jeden sled řádků.
        /// Řádek, který začíná před obrazem, a pixel za jeho koncem zůstanou, jak jsou.</summary>
        public void Copy(in Scan scan, int from, Span<uint> tile)
        {
            // Zdroj a cíl se u okraje mohou překrývat, proto se nejdřív celý přečte.
            if (from >= 0 && from + 7 * width + 8 <= _pixels.Length)
            {
                for (var row = 0; row < 8; row++) _pixels.Slice(from + row * width, 8).CopyTo(tile.Slice(row * 8, 8));
            }
            else
            {
                Read(scan, tile);
                for (var row = 0; row < 8; row++)
                {
                    var start = from + row * width;
                    if (start < 0 || start >= _pixels.Length) continue;
                    _pixels.Slice(start, Math.Min(8, _pixels.Length - start)).CopyTo(tile[(row * 8)..]);
                }
            }
            Write(scan, tile);
        }

        private void Read(in Scan scan, Span<uint> tile)
        {
            for (var row = 0; row < scan.Rows; row++) _pixels.Slice(scan.Pixel + row * width, scan.Columns).CopyTo(tile[(row * 8)..]);
        }
    }
}
