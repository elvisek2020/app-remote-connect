// Copyright © 2026 Turing Software, LLC
// SPDX-License-Identifier: Apache-2.0
// Převedeno do C# z Marionette v1.0.2 (ARDProtocol/AdaptiveTiles.swift), upraveno pro RemoteApps.

using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.Arm;
using System.Runtime.Intrinsics.X86;

namespace Rfb.Core.Pixels;

[InlineArray(64)]
internal struct Block64<T> where T : unmanaged
{
    private T _first;
}

/// <summary>Kvantizační tabulky z Macu, v přirozeném pořadí koeficientů.</summary>
internal sealed class QuantizationTables(ReadOnlySpan<byte> luminance, ReadOnlySpan<byte> chrominance)
{
    public readonly Block64<int> Luminance = Widen(luminance);
    public readonly Block64<int> Chrominance = Widen(chrominance);

    private static Block64<int> Widen(ReadOnlySpan<byte> bytes)
    {
        var table = new Block64<int>();
        for (var index = 0; index < 64; index++) table[index] = bytes[index];
        return table;
    }
}

/// <summary>
/// Z koeficientů pixely: přesná celočíselná inverzní DCT referenční knihovny JPEG (jidctint.c) i s jejím ořezem rozsahu
/// a převod YCbCr na RGB jejími konstantami. Vektorová cesta dává bit po bitu totéž co skalární.
/// </summary>
internal static class TileTransform
{
    private const int ConstBits = 13;
    private const int Pass1Bits = 2;
    /// <summary>
    /// Výstup jednoho průchodu je nejvýš 87 733× větší než jeho největší vstup, takže vstupy pod touto mezí se vejdou do 32 bitů
    /// (mezisoučty smějí přetéct, na výsledku se to neprojeví). Větší umí poslat jen poškozená data a počítají se na 64 bitů.
    /// </summary>
    private const int NarrowLimit = 1 << 14;

    /// <summary>Dlaždice, jejíž barevné bloky mají jen stejnosměrnou složku (všechny v úplné aktualizaci).</summary>
    public static void Render(in Block64<short> y, short cb, short cr, QuantizationTables tables, Span<uint> tile)
    {
        var quantization = tables.Chrominance[0];
        int blue = Flat(cb, quantization), red = Flat(cr, quantization);
        if (IsFlat(y))
        {
            tile.Fill(Pixel(Flat(y[0], tables.Luminance[0]), blue, red));
            return;
        }
        Unsafe.SkipInit(out Block64<int> luminance);
        InverseDct(y, tables.Luminance, ref luminance);
        Paint(ref luminance, blue, red, tile);
    }

    public static void Render(in Block64<short> y, in Block64<short> cb, in Block64<short> cr, QuantizationTables tables, Span<uint> tile)
    {
        if (IsFlat(cb) && IsFlat(cr))
        {
            Render(y, cb[0], cr[0], tables, tile);
            return;
        }
        Unsafe.SkipInit(out Block64<int> luminance);
        Unsafe.SkipInit(out Block64<int> blue);
        Unsafe.SkipInit(out Block64<int> red);
        InverseDct(y, tables.Luminance, ref luminance);
        InverseDct(cb, tables.Chrominance, ref blue);
        InverseDct(cr, tables.Chrominance, ref red);
        Paint(ref luminance, ref blue, ref red, tile);
    }

    public static uint Pixel(int y, int cb, int cr)
    {
        var (red, green, blue) = ColourOffsets(cb, cr);
        return 0xff00_0000 | (uint)Math.Clamp(y + red, 0, 255) << 16 | (uint)Math.Clamp(y + green, 0, 255) << 8 | (uint)Math.Clamp(y + blue, 0, 255);
    }

    private static (int Red, int Green, int Blue) ColourOffsets(int cb, int cr)
    {
        const int half = 1 << 15;
        cb -= 128;
        cr -= 128;
        return ((91_881 * cr + half) >> 16, (-46_802 * cr - 22_554 * cb + half) >> 16, (116_130 * cb + half) >> 16);
    }

    private static void Paint(ref Block64<int> luminance, int cb, int cr, Span<uint> tile)
    {
        var (r, g, b) = ColourOffsets(cb, cr);
        Vector128<int> red = Vector128.Create(r), green = Vector128.Create(g), blue = Vector128.Create(b);
        for (var index = 0; index < 64; index += 4)
        {
            var y = Vector128.Create<int>(((ReadOnlySpan<int>)luminance)[index..]);
            Compose(y + red, y + green, y + blue).CopyTo(tile[index..]);
        }
    }

    private static void Paint(ref Block64<int> luminance, ref Block64<int> cb, ref Block64<int> cr, Span<uint> tile)
    {
        Vector128<int> half = Vector128.Create(1 << 15), centre = Vector128.Create(128);
        for (var index = 0; index < 64; index += 4)
        {
            var y = Vector128.Create<int>(((ReadOnlySpan<int>)luminance)[index..]);
            var blue = Vector128.Create<int>(((ReadOnlySpan<int>)cb)[index..]) - centre;
            var red = Vector128.Create<int>(((ReadOnlySpan<int>)cr)[index..]) - centre;
            Compose(
                y + Vector128.ShiftRightArithmetic(red * 91_881 + half, 16),
                y + Vector128.ShiftRightArithmetic(red * -46_802 - blue * 22_554 + half, 16),
                y + Vector128.ShiftRightArithmetic(blue * 116_130 + half, 16)).CopyTo(tile[index..]);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<uint> Compose(Vector128<int> red, Vector128<int> green, Vector128<int> blue) =>
        Vector128.Create(0xff00_0000) | ((Clamp(red) << 16) | (Clamp(green) << 8) | Clamp(blue)).AsUInt32();

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<int> Clamp(Vector128<int> value) => Vector128.Min(Vector128.Max(value, Vector128<int>.Zero), Vector128.Create(255));

    private static bool IsFlat(in Block64<short> block)
    {
        ReadOnlySpan<Vector128<short>> rows = MemoryMarshal.Cast<short, Vector128<short>>((ReadOnlySpan<short>)block);
        var any = rows[0].WithElement(0, (short)0) | rows[1] | rows[2] | rows[3] | rows[4] | rows[5] | rows[6] | rows[7];
        return any == Vector128<short>.Zero;
    }

    /// <summary>Čím je každý vzorek bloku, který má jen stejnosměrnou složku.</summary>
    private static int Flat(short dc, int quantization) => Limit((((long)dc * quantization << Pass1Bits) + (1 << (Pass1Bits + 2))) >> (Pass1Bits + 3));

    /// <summary>Vzorek mimo 0–255 řeší tabulka knihovny čtená přes desetibitovou masku; tohle je táž tabulka jako výraz.</summary>
    private static int Limit(long value) => Math.Clamp(((int)value << 22 >> 22) + 128, 0, 255);

    public static void InverseDct(in Block64<short> coefficients, in Block64<int> quantization, ref Block64<int> samples)
    {
        if (!TryInverseDctNarrow(coefficients, quantization, ref samples)) InverseDctWide(coefficients, quantization, ref samples);
    }

    /// <summary>Čtyři sloupce (pak řádky) najednou na 32 bitů. Vrací false, když by se výsledek nemusel vejít.</summary>
    internal static bool TryInverseDctNarrow(in Block64<short> coefficients, in Block64<int> quantization, ref Block64<int> samples)
    {
        ReadOnlySpan<Vector128<short>> input = MemoryMarshal.Cast<short, Vector128<short>>((ReadOnlySpan<short>)coefficients);
        ReadOnlySpan<Vector128<int>> scale = MemoryMarshal.Cast<int, Vector128<int>>((ReadOnlySpan<int>)quantization);
        Span<Vector128<int>> output = MemoryMarshal.Cast<int, Vector128<int>>((Span<int>)samples);

        // Vlevo sloupce 0–3, vpravo 4–7.
        Eight left, right;
        left.V0 = Vector128.WidenLower(input[0]) * scale[0]; right.V0 = Vector128.WidenUpper(input[0]) * scale[1];
        left.V1 = Vector128.WidenLower(input[1]) * scale[2]; right.V1 = Vector128.WidenUpper(input[1]) * scale[3];
        left.V2 = Vector128.WidenLower(input[2]) * scale[4]; right.V2 = Vector128.WidenUpper(input[2]) * scale[5];
        left.V3 = Vector128.WidenLower(input[3]) * scale[6]; right.V3 = Vector128.WidenUpper(input[3]) * scale[7];
        left.V4 = Vector128.WidenLower(input[4]) * scale[8]; right.V4 = Vector128.WidenUpper(input[4]) * scale[9];
        left.V5 = Vector128.WidenLower(input[5]) * scale[10]; right.V5 = Vector128.WidenUpper(input[5]) * scale[11];
        left.V6 = Vector128.WidenLower(input[6]) * scale[12]; right.V6 = Vector128.WidenUpper(input[6]) * scale[13];
        left.V7 = Vector128.WidenLower(input[7]) * scale[14]; right.V7 = Vector128.WidenUpper(input[7]) * scale[15];
        if (!left.IsNarrow || !right.IsNarrow) return false;
        Butterfly(ref left, ConstBits - Pass1Bits);
        Butterfly(ref right, ConstBits - Pass1Bits);
        if (!left.IsNarrow || !right.IsNarrow) return false;

        // Z polovin podle sloupců poloviny podle řádků.
        Eight top, bottom;
        Transpose(left.V0, left.V1, left.V2, left.V3, out top.V0, out top.V1, out top.V2, out top.V3);
        Transpose(right.V0, right.V1, right.V2, right.V3, out top.V4, out top.V5, out top.V6, out top.V7);
        Transpose(left.V4, left.V5, left.V6, left.V7, out bottom.V0, out bottom.V1, out bottom.V2, out bottom.V3);
        Transpose(right.V4, right.V5, right.V6, right.V7, out bottom.V4, out bottom.V5, out bottom.V6, out bottom.V7);
        Butterfly(ref top, ConstBits + Pass1Bits + 3);
        Butterfly(ref bottom, ConstBits + Pass1Bits + 3);
        top.Limit();
        bottom.Limit();
        Transpose(top.V0, top.V1, top.V2, top.V3, out output[0], out output[2], out output[4], out output[6]);
        Transpose(top.V4, top.V5, top.V6, top.V7, out output[1], out output[3], out output[5], out output[7]);
        Transpose(bottom.V0, bottom.V1, bottom.V2, bottom.V3, out output[8], out output[10], out output[12], out output[14]);
        Transpose(bottom.V4, bottom.V5, bottom.V6, bottom.V7, out output[9], out output[11], out output[13], out output[15]);
        return true;
    }

    private struct Eight
    {
        public Vector128<int> V0, V1, V2, V3, V4, V5, V6, V7;

        public readonly bool IsNarrow
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            get
            {
                var bits = Magnitude(V0) | Magnitude(V1) | Magnitude(V2) | Magnitude(V3) | Magnitude(V4) | Magnitude(V5) | Magnitude(V6) | Magnitude(V7);
                return (bits & Vector128.Create(-NarrowLimit)) == Vector128<int>.Zero;
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void Limit()
        {
            V0 = Limit(V0); V1 = Limit(V1); V2 = Limit(V2); V3 = Limit(V3);
            V4 = Limit(V4); V5 = Limit(V5); V6 = Limit(V6); V7 = Limit(V7);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static Vector128<int> Magnitude(Vector128<int> value) => value ^ Vector128.ShiftRightArithmetic(value, 31);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static Vector128<int> Limit(Vector128<int> value) => Clamp(Vector128.ShiftRightArithmetic(value << 22, 22) + Vector128.Create(128));
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Transpose(
        Vector128<int> a, Vector128<int> b, Vector128<int> c, Vector128<int> d,
        out Vector128<int> x0, out Vector128<int> x1, out Vector128<int> x2, out Vector128<int> x3)
    {
        Vector128<int> acLow = ZipLow(a, c), acHigh = ZipHigh(a, c), bdLow = ZipLow(b, d), bdHigh = ZipHigh(b, d);
        x0 = ZipLow(acLow, bdLow);
        x1 = ZipHigh(acLow, bdLow);
        x2 = ZipLow(acHigh, bdHigh);
        x3 = ZipHigh(acHigh, bdHigh);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<int> ZipLow(Vector128<int> a, Vector128<int> b) =>
        Sse2.IsSupported ? Sse2.UnpackLow(a, b) : AdvSimd.Arm64.IsSupported ? AdvSimd.Arm64.ZipLow(a, b) : Vector128.Create(a[0], b[0], a[1], b[1]);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<int> ZipHigh(Vector128<int> a, Vector128<int> b) =>
        Sse2.IsSupported ? Sse2.UnpackHigh(a, b) : AdvSimd.Arm64.IsSupported ? AdvSimd.Arm64.ZipHigh(a, b) : Vector128.Create(a[2], b[2], a[3], b[3]);

    private static void Butterfly(ref Eight v, int shift)
    {
        var z1 = (v.V2 + v.V6) * 4433;
        var tmp2 = z1 - v.V6 * 15137;
        var tmp3 = z1 + v.V2 * 6270;
        // Zaokrouhlení se přičte jednou už tady, projde do všech osmi výstupů.
        var rounding = Vector128.Create(1 << (shift - 1));
        var tmp0 = ((v.V0 + v.V4) << ConstBits) + rounding;
        var tmp1 = ((v.V0 - v.V4) << ConstBits) + rounding;
        Vector128<int> tmp10 = tmp0 + tmp3, tmp13 = tmp0 - tmp3, tmp11 = tmp1 + tmp2, tmp12 = tmp1 - tmp2;
        Vector128<int> t0 = v.V7, t1 = v.V5, t2 = v.V3, t3 = v.V1;
        Vector128<int> s3 = t0 + t2, s4 = t1 + t3;
        var z5 = (s3 + s4) * 9633;
        var m1 = (t0 + t3) * -7373;
        var m2 = (t1 + t2) * -20995;
        var m3 = s3 * -16069 + z5;
        var m4 = s4 * -3196 + z5;
        t0 = t0 * 2446 + m1 + m3;
        t1 = t1 * 16819 + m2 + m4;
        t2 = t2 * 25172 + m2 + m3;
        t3 = t3 * 12299 + m1 + m4;
        v.V0 = Vector128.ShiftRightArithmetic(tmp10 + t3, shift);
        v.V1 = Vector128.ShiftRightArithmetic(tmp11 + t2, shift);
        v.V2 = Vector128.ShiftRightArithmetic(tmp12 + t1, shift);
        v.V3 = Vector128.ShiftRightArithmetic(tmp13 + t0, shift);
        v.V4 = Vector128.ShiftRightArithmetic(tmp13 - t0, shift);
        v.V5 = Vector128.ShiftRightArithmetic(tmp12 - t1, shift);
        v.V6 = Vector128.ShiftRightArithmetic(tmp11 - t2, shift);
        v.V7 = Vector128.ShiftRightArithmetic(tmp10 - t3, shift);
    }

    internal static void InverseDctWide(in Block64<short> coefficients, in Block64<int> quantization, ref Block64<int> samples)
    {
        Span<long> line = stackalloc long[8];
        Unsafe.SkipInit(out Block64<int> workspace);
        for (var column = 0; column < 8; column++)
        {
            for (var row = 0; row < 8; row++) line[row] = (long)coefficients[row * 8 + column] * quantization[row * 8 + column];
            Butterfly(line, ConstBits - Pass1Bits);
            for (var row = 0; row < 8; row++) workspace[row * 8 + column] = (int)line[row];
        }
        for (var row = 0; row < 8; row++)
        {
            for (var column = 0; column < 8; column++) line[column] = workspace[row * 8 + column];
            Butterfly(line, ConstBits + Pass1Bits + 3);
            for (var column = 0; column < 8; column++) samples[row * 8 + column] = Limit(line[column]);
        }
    }

    private static void Butterfly(Span<long> v, int shift)
    {
        var z1 = (v[2] + v[6]) * 4433;
        var tmp2 = z1 + v[6] * -15137;
        var tmp3 = z1 + v[2] * 6270;
        var rounding = 1L << (shift - 1);
        var tmp0 = ((v[0] + v[4]) << ConstBits) + rounding;
        var tmp1 = ((v[0] - v[4]) << ConstBits) + rounding;
        long tmp10 = tmp0 + tmp3, tmp13 = tmp0 - tmp3, tmp11 = tmp1 + tmp2, tmp12 = tmp1 - tmp2;
        long t0 = v[7], t1 = v[5], t2 = v[3], t3 = v[1];
        long s3 = t0 + t2, s4 = t1 + t3;
        var z5 = (s3 + s4) * 9633;
        var m1 = (t0 + t3) * -7373;
        var m2 = (t1 + t2) * -20995;
        var m3 = s3 * -16069 + z5;
        var m4 = s4 * -3196 + z5;
        t0 = t0 * 2446 + m1 + m3;
        t1 = t1 * 16819 + m2 + m4;
        t2 = t2 * 25172 + m2 + m3;
        t3 = t3 * 12299 + m1 + m4;
        v[0] = (tmp10 + t3) >> shift;
        v[1] = (tmp11 + t2) >> shift;
        v[2] = (tmp12 + t1) >> shift;
        v[3] = (tmp13 + t0) >> shift;
        v[4] = (tmp13 - t0) >> shift;
        v[5] = (tmp12 - t1) >> shift;
        v[6] = (tmp11 - t2) >> shift;
        v[7] = (tmp10 - t3) >> shift;
    }
}
