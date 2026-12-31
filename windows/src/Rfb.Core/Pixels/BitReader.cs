// Copyright © 2026 Turing Software, LLC
// SPDX-License-Identifier: Apache-2.0
// Převedeno do C# z Marionette v1.0.2 (ARDProtocol/AdaptiveTiles.swift), upraveno pro RemoteApps.

using System.Buffers.Binary;
using System.Diagnostics;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace Rfb.Core.Pixels;

/// <summary>Čte bity od nejvyššího. Za koncem dat čte nuly.</summary>
internal ref struct BitReader(ReadOnlySpan<byte> bytes, int offset)
{
    /// <summary>Kolik bitů z <see cref="Peek"/> je vždy platných.</summary>
    public const int PeekBits = 57;
    /// <summary>O kolik bajtů smí proud přečíst za konec těla, než se odmítne. Čte se o kousek napřed
    /// a poslední dlaždice může končit posledním bajtem.</summary>
    public const int Overread = 500;

    private readonly ReadOnlySpan<byte> _bytes = bytes;
    private long _position = offset * 8L;

    /// <summary>Zda se četlo dál za tělo, než by četl správný proud.</summary>
    public readonly bool IsPast => (_position + 7) >> 3 > _bytes.Length + (long)Overread;

    /// <summary>Další bity zarovnané doleva; nic nespotřebuje.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public readonly ulong Peek()
    {
        var at = _position >> 3;
        // Pozice nikdy neklesá pod nulu a podmínka zaručuje osm bajtů, proto smí čtení obejít kontrolu mezí.
        if (at > _bytes.Length - 8) return PeekPastEnd(at);
        var word = Unsafe.ReadUnaligned<ulong>(ref Unsafe.Add(ref MemoryMarshal.GetReference(_bytes), (nint)at));
        return (BitConverter.IsLittleEndian ? BinaryPrimitives.ReverseEndianness(word) : word) << (int)(_position & 7);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private readonly ulong PeekPastEnd(long at)
    {
        ulong word = 0;
        for (var index = at; index < at + 8; index++) word = word << 8 | (index < _bytes.Length ? _bytes[(int)index] : 0u);
        return word << (int)(_position & 7);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void Skip(int count) => _position += count;

    /// <summary>Dalších <paramref name="count"/> bitů, 1 až 24.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public uint Get(int count)
    {
        Debug.Assert(count is >= 1 and <= 24);
        var value = (uint)(Peek() >> (64 - count));
        _position += count;
        return value;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool Bit() => Get(1) != 0;

    /// <summary>Kolik jedniček je na začátku <paramref name="window"/>.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static int LeadingOnes(ulong window) => BitOperations.LeadingZeroCount(~window);
}

/// <summary>Standardní Huffmanova tabulka JPEG pro střídavé koeficienty jasu; zpřesnění jí kóduje barvu.</summary>
internal static class LuminanceHuffman
{
    private static ReadOnlySpan<byte> Counts => [0, 2, 1, 3, 3, 2, 4, 3, 5, 5, 4, 4, 0, 0, 1, 0x7d];

    private static ReadOnlySpan<byte> Values =>
    [
        0x01, 0x02, 0x03, 0x00, 0x04, 0x11, 0x05, 0x12, 0x21, 0x31, 0x41, 0x06, 0x13, 0x51, 0x61, 0x07,
        0x22, 0x71, 0x14, 0x32, 0x81, 0x91, 0xa1, 0x08, 0x23, 0x42, 0xb1, 0xc1, 0x15, 0x52, 0xd1, 0xf0,
        0x24, 0x33, 0x62, 0x72, 0x82, 0x09, 0x0a, 0x16, 0x17, 0x18, 0x19, 0x1a, 0x25, 0x26, 0x27, 0x28,
        0x29, 0x2a, 0x34, 0x35, 0x36, 0x37, 0x38, 0x39, 0x3a, 0x43, 0x44, 0x45, 0x46, 0x47, 0x48, 0x49,
        0x4a, 0x53, 0x54, 0x55, 0x56, 0x57, 0x58, 0x59, 0x5a, 0x63, 0x64, 0x65, 0x66, 0x67, 0x68, 0x69,
        0x6a, 0x73, 0x74, 0x75, 0x76, 0x77, 0x78, 0x79, 0x7a, 0x83, 0x84, 0x85, 0x86, 0x87, 0x88, 0x89,
        0x8a, 0x92, 0x93, 0x94, 0x95, 0x96, 0x97, 0x98, 0x99, 0x9a, 0xa2, 0xa3, 0xa4, 0xa5, 0xa6, 0xa7,
        0xa8, 0xa9, 0xaa, 0xb2, 0xb3, 0xb4, 0xb5, 0xb6, 0xb7, 0xb8, 0xb9, 0xba, 0xc2, 0xc3, 0xc4, 0xc5,
        0xc6, 0xc7, 0xc8, 0xc9, 0xca, 0xd2, 0xd3, 0xd4, 0xd5, 0xd6, 0xd7, 0xd8, 0xd9, 0xda, 0xe1, 0xe2,
        0xe3, 0xe4, 0xe5, 0xe6, 0xe7, 0xe8, 0xe9, 0xea, 0xf1, 0xf2, 0xf3, 0xf4, 0xf5, 0xf6, 0xf7, 0xf8,
        0xf9, 0xfa,
    ];

    /// <summary>Největší kód každé délky, nebo −1, když žádný není, a posun od kódu k pořadí hodnoty.</summary>
    private static readonly (int Largest, int Offset)[] Lengths = Build();

    private static (int, int)[] Build()
    {
        var lengths = new (int, int)[17];
        int code = 0, first = 0;
        lengths[0] = (-1, 0);
        for (var length = 1; length <= 16; length++)
        {
            int count = Counts[length - 1];
            lengths[length] = count > 0 ? (code + count - 1, first - code) : (-1, 0);
            first += count;
            code = (code + count) << 1;
        }
        return lengths;
    }

    /// <summary>Další symbol, nebo 0 (konec bloku) pro kód, který žádná délka nemá – tak ho čte i prohlížeč od Applu.</summary>
    public static byte Decode(ref BitReader bits)
    {
        var window = bits.Peek();
        for (var length = 1; length <= 16; length++)
        {
            var code = (int)(window >> (64 - length));
            var (largest, offset) = Lengths[length];
            if (code > largest) continue;
            bits.Skip(length);
            return Values[code + offset];
        }
        bits.Skip(17);
        return 0;
    }
}
