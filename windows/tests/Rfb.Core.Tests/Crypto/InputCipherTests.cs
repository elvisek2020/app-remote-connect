// Copyright © 2026 Turing Software, LLC
// SPDX-License-Identifier: Apache-2.0
// Převedeno do C# z Marionette v1.0.2 (ARDCryptoTests/InputCipherTests.swift), upraveno pro RemoteApps.

using System.Security.Cryptography;
using Rfb.Core.Crypto;

namespace Rfb.Core.Tests.Crypto;

public class InputCipherTests
{
    // FIPS-197, příloha C.1.
    private static readonly byte[] FipsKey = Convert.FromHexString("000102030405060708090a0b0c0d0e0f");
    private static readonly byte[] FipsPlain = Convert.FromHexString("00112233445566778899aabbccddeeff");
    private static readonly byte[] FipsCipher = Convert.FromHexString("69c4e0d86a7b0430d8cdb78070b4c55a");

    [Fact]
    public void SealsOneBlockUnderItsKey()
    {
        using var cipher = new InputCipher(FipsKey);
        Assert.Equal([0x10, 0x00, .. FipsCipher], cipher.Message(0x00, FipsPlain));
        Assert.Equal([0x10, 0x03, .. FipsCipher], cipher.Message(0x03, FipsPlain));
    }

    [Fact]
    public void MatchesTheSwiftCodeForEventBlocks()
    {
        using var cipher = new InputCipher(Convert.FromHexString(SwiftVectors.RecordKey));
        foreach (var (block, message) in SwiftVectors.InputEvents) Assert.Equal(message, Convert.ToHexStringLower(cipher.Message(3, Convert.FromHexString(block))));
    }

    [Fact]
    public void EveryMessageStandsAlone()
    {
        using var cipher = new InputCipher(FipsKey);
        var first = cipher.Message(1, FipsPlain);
        cipher.Message(1, new byte[16]);
        Assert.Equal(first, cipher.Message(1, FipsPlain));
    }

    [Fact]
    public void OnlyAnAes128KeyAndAWholeBlockAreTaken()
    {
        foreach (var length in new[] { 0, 15, 24, 32 }) Assert.Throws<ArgumentOutOfRangeException>(() => new InputCipher(new byte[length]));
        using var cipher = new InputCipher(FipsKey);
        foreach (var length in new[] { 0, 15, 17, 32 }) Assert.Throws<ArgumentOutOfRangeException>(() => cipher.Message(0, new byte[length]));
    }

    /// <summary>Klávesy chodí z jednoho vlákna a myš z druhého, šifra je pro obě jedna.</summary>
    [Fact]
    public void SealsCorrectlyFromManyThreadsAtOnce()
    {
        using var cipher = new InputCipher(FipsKey);
        using var aes = Aes.Create();
        aes.Key = FipsKey;
        byte[][] blocks = [.. Enumerable.Range(0, 64).Select(index => (byte[])[0, 0, 0, 0, 0, 0, 0, 0, (byte)index, 1, 0xff, 1, 0, (byte)index, 0, (byte)(index * 3)])];
        byte[][] expected = [.. blocks.Select(block => (byte[])[0x10, 3, .. aes.EncryptEcb(block, PaddingMode.None)])];
        var wrong = 0;
        Parallel.For(0, 20_000, index =>
        {
            if (!cipher.Message(3, blocks[index % 64]).AsSpan().SequenceEqual(expected[index % 64])) Interlocked.Increment(ref wrong);
        });
        Assert.Equal(0, wrong);
    }
}
