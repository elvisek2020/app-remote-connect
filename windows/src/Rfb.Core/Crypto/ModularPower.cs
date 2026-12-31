// Copyright © 2026 Turing Software, LLC
// SPDX-License-Identifier: Apache-2.0
// Převedeno do C# z Marionette v1.0.2 (ARDCrypto/ModularPower.swift), upraveno pro RemoteApps.

using System.Buffers.Binary;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Security.Cryptography;

namespace Rfb.Core.Crypto;

/// <summary>
/// Počítání modulo lichého čísla Montgomeryho násobením. Čísla jsou pole 64bitových slov od nejnižšího,
/// dlouhá přesně <see cref="Count"/> a menší než modul.
/// </summary>
/// <remarks>
/// BigInteger.ModPow větví podle bitů exponentu, a ten se tu odvozuje z hesla. Proto vlastní výpočet: pevná
/// 4bitová okna, délka exponentu daná délkou pole, z tabulky se čte vždy celá, žádná větev na tajné hodnotě.
/// Co zbývá: JIT nezaručuje, že z porovnání přenosu neudělá větev, a GC mohl pole před smazáním zkopírovat.
/// </remarks>
internal sealed class ModularPower
{
    private readonly ulong[] _modulus;
    /// <summary>−modul⁻¹ mod 2⁶⁴.</summary>
    private readonly ulong _inverse;
    /// <summary>R² mod modul, R = 2^(64·Count).</summary>
    private readonly ulong[] _rSquared;

    public int Count => _modulus.Length;

    public ModularPower(ReadOnlySpan<byte> modulus)
    {
        var value = new BigInteger(modulus, isUnsigned: true, isBigEndian: true);
        if (value <= 1 || value.IsEven) throw new ArgumentException("Modul musí být lichý a větší než 1.", nameof(modulus));
        var count = (int)((value.GetBitLength() + 63) / 64);
        _modulus = Limbs(modulus, count);
        // Newtonova iterace: každé kolo zdvojnásobí počet správných dolních bitů, 1 → 64 za šest kol.
        ulong x = 1;
        for (var round = 0; round < 6; round++) x *= 2 - _modulus[0] * x;
        _inverse = 0 - x;
        _rSquared = Limbs(((BigInteger.One << (128 * count)) % value).ToByteArray(isUnsigned: true, isBigEndian: true), count);
    }

    /// <summary>Číslo z bajtů big-endian. Co se do <paramref name="count"/> slov nevejde, musí být nula.</summary>
    public static ulong[] Limbs(ReadOnlySpan<byte> bytes, int count)
    {
        var limbs = new ulong[count];
        Span<byte> word = stackalloc byte[8];
        for (var index = 0; !bytes.IsEmpty; index++)
        {
            var take = Math.Min(8, bytes.Length);
            word.Clear();
            bytes[^take..].CopyTo(word[^take..]);
            bytes = bytes[..^take];
            var value = BinaryPrimitives.ReadUInt64BigEndian(word);
            if (index < count) limbs[index] = value;
            else if (value != 0) throw new ArgumentException("Číslo je delší než modul.", nameof(bytes));
        }
        CryptographicOperations.ZeroMemory(word);
        return limbs;
    }

    /// <summary>Bajty big-endian, vždy v plné délce i s nulami na začátku.</summary>
    public static byte[] Bytes(ReadOnlySpan<ulong> limbs)
    {
        var bytes = new byte[limbs.Length * 8];
        for (var index = 0; index < limbs.Length; index++) BinaryPrimitives.WriteUInt64BigEndian(bytes.AsSpan(bytes.Length - 8 * (index + 1)), limbs[index]);
        return bytes;
    }

    public static void Clear(Span<ulong> limbs) => CryptographicOperations.ZeroMemory(MemoryMarshal.AsBytes(limbs));

    /// <summary>number^exponent mod modul; exponent jsou bajty big-endian a jejich počet není tajný.</summary>
    [SkipLocalsInit]
    public ulong[] Power(ReadOnlySpan<ulong> number, ReadOnlySpan<byte> exponent)
    {
        var n = Count;
        Span<ulong> table = stackalloc ulong[16 * n], chosen = stackalloc ulong[n], one = stackalloc ulong[n];
        one.Clear();
        one[0] = 1;
        Montgomery(one, _rSquared, table[..n]);
        Montgomery(number, _rSquared, table.Slice(n, n));
        for (var index = 2; index < 16; index++) Montgomery(table.Slice((index - 1) * n, n), table.Slice(n, n), table.Slice(index * n, n));

        var result = table[..n].ToArray();
        for (var position = 0; position < exponent.Length * 2; position++)
        {
            for (var square = 0; square < 4; square++) Montgomery(result, result, result);
            var digit = (exponent[position >> 1] >> (4 * (~position & 1))) & 15;
            Choose(table, digit, chosen);
            Montgomery(result, chosen, result);
        }
        Montgomery(result, one, result);
        Clear(table);
        Clear(chosen);
        return result;
    }

    /// <summary>a·b mod modul.</summary>
    public ulong[] Multiply(ReadOnlySpan<ulong> a, ReadOnlySpan<ulong> b)
    {
        var result = new ulong[Count];
        Montgomery(a, b, result);
        Montgomery(result, _rSquared, result);
        return result;
    }

    /// <summary>a − b mod modul.</summary>
    public ulong[] Subtract(ReadOnlySpan<ulong> a, ReadOnlySpan<ulong> b)
    {
        var result = new ulong[Count];
        ulong borrow = 0, carry = 0;
        for (var j = 0; j < result.Length; j++)
        {
            var difference = a[j] - b[j];
            result[j] = difference - borrow;
            borrow = (a[j] < b[j] ? 1UL : 0) | (difference < borrow ? 1UL : 0);
        }
        // Po podtečení se modul přičte zpátky; maska místo větve.
        var mask = 0 - borrow;
        for (var j = 0; j < result.Length; j++)
        {
            var addend = _modulus[j] & mask;
            var partial = result[j] + addend;
            var sum = partial + carry;
            carry = (partial < addend ? 1UL : 0) | (sum < partial ? 1UL : 0);
            result[j] = sum;
        }
        return result;
    }

    /// <summary>a + b·c bez modula, big-endian, délka b a c dohromady. Pro stejně dlouhá a, b, c se výsledek vždy vejde.</summary>
    public static byte[] MultiplyAdd(ReadOnlySpan<byte> a, ReadOnlySpan<byte> b, ReadOnlySpan<byte> c)
    {
        var n = a.Length / 8;
        if (a.Length % 8 != 0 || b.Length != a.Length || c.Length != a.Length) throw new ArgumentException("Čísla musí mít stejnou délku v celých slovech.");
        ulong[] sum = new ulong[2 * n], left = Limbs(b, n), right = Limbs(c, n), start = Limbs(a, n);
        start.CopyTo(sum, 0);
        for (var i = 0; i < n; i++)
        {
            ulong carry = 0;
            for (var j = 0; j < n; j++) sum[i + j] = Accumulate(left[j], right[i], sum[i + j], ref carry);
            // Do slova i+n se ještě nic nepřičetlo, takže přenos stačí uložit.
            sum[i + n] = carry;
        }
        var bytes = Bytes(sum);
        foreach (var secret in new[] { sum, left, right, start }) Clear(secret);
        return bytes;
    }

    /// <summary>x·y + add + carry; vejde se přesně do dvou slov.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static ulong Accumulate(ulong x, ulong y, ulong add, ref ulong carry)
    {
        var high = Math.BigMul(x, y, out var low);
        var partial = low + add;
        high += partial < low ? 1UL : 0;
        var sum = partial + carry;
        carry = high + (sum < partial ? 1UL : 0);
        return sum;
    }

    /// <summary>Přečte celou tabulku a nechá si jen jednu položku, aby přístup do paměti neprozradil kterou.</summary>
    private static void Choose(ReadOnlySpan<ulong> table, int digit, Span<ulong> chosen)
    {
        chosen.Clear();
        for (var index = 0; index < 16; index++)
        {
            var mask = 0 - (((ulong)(index ^ digit) - 1) >> 63);
            var entry = table.Slice(index * chosen.Length, chosen.Length);
            for (var j = 0; j < chosen.Length; j++) chosen[j] |= entry[j] & mask;
        }
    }

    /// <summary>a·b·R⁻¹ mod modul (CIOS). Výsledek smí být totéž pole jako vstup.</summary>
    // Optimalizovat hned: přihlášení je jedno a na postupné zrychlování JITem by nedošlo.
    [SkipLocalsInit, MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private void Montgomery(ReadOnlySpan<ulong> a, ReadOnlySpan<ulong> b, Span<ulong> result)
    {
        ReadOnlySpan<ulong> m = _modulus;
        var n = m.Length;
        a = a[..n];
        b = b[..n];
        result = result[..n];
        Span<ulong> t = stackalloc ulong[n + 2];
        t.Clear();
        for (var i = 0; i < n; i++)
        {
            // t += a · b[i]
            ulong carry = 0;
            for (var j = 0; j < n; j++) t[j] = Accumulate(a[j], b[i], t[j], ref carry);
            var top = t[n] + carry;
            t[n + 1] = top < carry ? 1UL : 0;
            t[n] = top;
            // t = (t + q · modul) / 2⁶⁴, q je zvolené tak, aby nejnižší slovo vyšlo nula.
            var q = t[0] * _inverse;
            carry = 0;
            Accumulate(m[0], q, t[0], ref carry);
            for (var j = 1; j < n; j++) t[j - 1] = Accumulate(m[j], q, t[j], ref carry);
            var shifted = t[n] + carry;
            t[n - 1] = shifted;
            t[n] = t[n + 1] + (shifted < carry ? 1UL : 0);
        }
        // t < 2·modul: nejvýš jednou odečíst. Rozdíl platí, pokud nepodtekl přes nejvyšší slovo.
        ulong borrow = 0;
        for (var j = 0; j < n; j++)
        {
            var difference = t[j] - m[j];
            result[j] = difference - borrow;
            borrow = (t[j] < m[j] ? 1UL : 0) | (difference < borrow ? 1UL : 0);
        }
        var keepDifference = 0 - (t[n] | (borrow ^ 1));
        for (var j = 0; j < n; j++) result[j] = (result[j] & keepDifference) | (t[j] & ~keepDifference);
        Clear(t);
    }
}
