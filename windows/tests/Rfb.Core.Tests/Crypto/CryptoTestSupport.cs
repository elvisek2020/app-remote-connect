// Copyright © 2026 Turing Software, LLC
// SPDX-License-Identifier: Apache-2.0
// Převedeno do C# z Marionette v1.0.2 (ARDTestSupport/ARDTestSupport.swift, ARDCryptoTests/SRPLoginTests.swift), upraveno pro RemoteApps.

namespace Rfb.Core.Tests.Crypto;

/// <summary>SplitMix64 s daným semínkem, aby náhodné testy dopadly pokaždé stejně.</summary>
internal sealed class SeededGenerator(ulong seed)
{
    private ulong _state = seed + 0x9E37_79B9_7F4A_7C15;

    public ulong Next()
    {
        _state += 0x9E37_79B9_7F4A_7C15;
        var z = _state;
        z = (z ^ (z >> 30)) * 0xBF58_476D_1CE4_E5B9;
        z = (z ^ (z >> 27)) * 0x94D0_49BB_1331_11EB;
        return z ^ (z >> 31);
    }

    public int Below(int bound) => (int)(Next() % (ulong)bound);
    public byte[] Bytes(int count) => [.. Enumerable.Range(0, count).Select(_ => (byte)Next())];

    /// <summary>Kopie s jedním až pěti poškozeními: změna, useknutí, vložení, úsek jedniček.</summary>
    public byte[] Damaged(byte[] data)
    {
        var bytes = data.ToList();
        for (var round = 1 + Below(5); round > 0 && bytes.Count > 0; round--)
        {
            var index = Below(bytes.Count);
            switch (Below(4))
            {
                case 0: bytes[index] = (byte)Next(); break;
                case 1: bytes.RemoveRange(index, bytes.Count - index); break;
                case 2: bytes.Insert(index, (byte)Next()); break;
                default: for (var offset = index; offset < Math.Min(bytes.Count, index + 4); offset++) bytes[offset] = 0xff; break;
            }
        }
        return [.. bytes];
    }
}
