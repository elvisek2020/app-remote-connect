// Copyright © 2026 Turing Software, LLC
// SPDX-License-Identifier: Apache-2.0
// Převedeno do C# z Marionette v1.0.2 (ARDCryptoTests/CryptoTests.swift, SRPLoginTests.swift), upraveno pro RemoteApps.

using System.Security.Cryptography;
using Rfb.Core.Crypto;
using Rfb.Core.Wire;

namespace Rfb.Core.Tests.Crypto;

public class RecordLayerTests
{
    private static RecordKeys Keys => new(Convert.FromHexString("00112233445566778899aabbccddeeff"), Convert.FromHexString("0f0e0d0c0b0a09080706050403020100"));
    private static RecordKeys SwiftKeys => new(Convert.FromHexString(SwiftVectors.RecordKey), Convert.FromHexString(SwiftVectors.RecordIV));

    private static byte[] Drain(InboundBuffer buffer) => buffer.TryParse((ref WireReader reader) => reader.Rest(), out var bytes) ? bytes : [];

    private static byte[] Open(byte[] ciphertext, int chunk, RecordOpener opener)
    {
        InboundBuffer cipher = new(), plain = new();
        foreach (var piece in ciphertext.Chunk(chunk))
        {
            cipher.Append(piece);
            opener.Open(cipher, plain);
        }
        Assert.True(cipher.IsEmpty);
        return Drain(plain);
    }

    /// <summary>Otevření musí selhat a nevydat nic.</summary>
    private static void Refused(byte[] ciphertext, RecordOpener opener)
    {
        InboundBuffer cipher = new(), plain = new();
        cipher.Append(ciphertext);
        Assert.Throws<RecordException>(() => opener.Open(cipher, plain));
        Assert.True(plain.IsEmpty);
    }

    private static byte[] DecryptCbc(RecordKeys keys, ReadOnlySpan<byte> ciphertext)
    {
        using var aes = Aes.Create();
        aes.Key = keys.Key;
        return aes.DecryptCbc(ciphertext, keys.IV, PaddingMode.None);
    }

    [Fact]
    public void RekeyHalvesAreUnwrappedIndependently()
    {
        byte[] wrapKey = Convert.FromHexString("000102030405060708090a0b0c0d0e0f"), key = Convert.FromHexString("a0a1a2a3a4a5a6a7a8a9aaabacadaeaf"), iv = Convert.FromHexString("b0b1b2b3b4b5b6b7b8b9babbbcbdbebf");
        using var aes = Aes.Create();
        aes.Key = wrapKey;
        byte[] body = [0, 0, 0, 3, .. aes.EncryptEcb(key, PaddingMode.None), .. aes.EncryptEcb(iv, PaddingMode.None)];
        var keys = RecordKeys.Unwrap(body, wrapKey, out var generation);
        Assert.Equal(3u, generation);
        Assert.Equal(key, keys.Key);
        Assert.Equal(iv, keys.IV);
        Assert.Throws<MalformedException>(() => RecordKeys.Unwrap(body.AsSpan(..^1), wrapKey, out _));
        Assert.Throws<MalformedException>(() => RecordKeys.Unwrap([.. body, 0], wrapKey, out _));
        keys.Clear();
        Assert.Equal(new byte[16], keys.Key);
    }

    [Fact]
    public void RekeyMatchesTheSwiftCode()
    {
        var keys = RecordKeys.Unwrap(Convert.FromHexString(SwiftVectors.Rekey), Convert.FromHexString(SwiftVectors.WrapKey), out var generation);
        Assert.Equal(SwiftVectors.RekeyGeneration, generation);
        Assert.Equal(SwiftVectors.UnwrappedKey, Convert.ToHexStringLower(keys.Key));
        Assert.Equal(SwiftVectors.UnwrappedIV, Convert.ToHexStringLower(keys.IV));
    }

    /// <summary>Jeden sealer a jeden opener přes všechny záznamy po sobě: sedí tvar, řetězec CBC i pořadí.</summary>
    [Fact]
    public void ASequenceOfRecordsMatchesTheSwiftCodeByteForByte()
    {
        using var sealer = new RecordSealer(SwiftKeys);
        using var opener = new RecordOpener(SwiftKeys);
        foreach (var (length, expected) in SwiftVectors.Records)
        {
            Assert.Equal(expected, Convert.ToHexStringLower(sealer.Seal(SwiftVectors.Body(length))));
            Assert.Equal(SwiftVectors.Body(length), Open(Convert.FromHexString(expected), 7, opener));
        }
        foreach (var (length, sealedLength, digest) in SwiftVectors.LargeRecords)
        {
            var output = sealer.Seal(SwiftVectors.Body(length));
            Assert.Equal(sealedLength, output.Length);
            Assert.Equal(digest, Convert.ToHexStringLower(SHA256.HashData(output)));
            Assert.Equal(SwiftVectors.Body(length), Open(output, 7919, opener));
        }
        Assert.Equal(SwiftVectors.LastRecordOfThree, Convert.ToHexStringLower(sealer.Seal(SwiftVectors.Body(3))));
        Assert.Equal(SwiftVectors.Body(3), Open(Convert.FromHexString(SwiftVectors.LastRecordOfThree), 100, opener));
    }

    [Fact]
    public void RecordHasTheSpecifiedShape()
    {
        // Tělo 4: 2 + 4 + výplň + 20 se zaokrouhlí na 32, výplň je tedy 6.
        byte[] message = [0x0a, 0x00, 0x00, 0x01];
        var output = new RecordSealer(Keys).Seal(message);
        Assert.Equal(2 + 32, output.Length);
        Assert.Equal([0x00, 0x20], output[..2]);
        var clear = DecryptCbc(Keys, output.AsSpan(2));
        Assert.Equal([0x00, 0x04, .. message, 0, 0, 0, 0, 0, 0], clear[..12]);
        Assert.Equal(SHA1.HashData([0, 0, 0, 0, .. clear[..12]]), clear[12..]);
    }

    /// <summary>Pracovní pole se používá znovu; zbytky delší zprávy se do výplně kratší dostat nesmí.</summary>
    [Fact]
    public void FillerNeverCarriesAnEarlierMessage()
    {
        using var sealer = new RecordSealer(Keys);
        var first = sealer.Seal([.. Enumerable.Repeat((byte)0xee, 200)]);
        var clear = DecryptCbc(new(Keys.Key, first[^16..]), sealer.Seal([1, 2, 3, 4]).AsSpan(2));
        Assert.Equal(new byte[6], clear[6..12]);
    }

    [Theory]
    [InlineData(0), InlineData(1), InlineData(9), InlineData(10), InlineData(11), InlineData(26), InlineData(27), InlineData(4096), InlineData(65_497), InlineData(65_498)]
    public void RoundTripsSingleRecordSizes(int length)
    {
        var message = SwiftVectors.Body(length);
        var output = new RecordSealer(Keys).Seal(message);
        var recordLength = output[0] << 8 | output[1];
        Assert.Equal(0, recordLength % 16);
        Assert.Equal(output.Length - 2, recordLength);
        Assert.InRange(recordLength, 32, 65_520);
        Assert.Equal(message, Open(output, output.Length, new RecordOpener(Keys)));
    }

    [Fact]
    public void LargeMessageSpansRecordsAndReassembles()
    {
        byte[] message = [.. Enumerable.Range(0, 200_000).Select(index => (byte)(index * 31))];
        var output = new RecordSealer(Keys).Seal(message);
        var count = 0;
        for (var offset = 0; offset < output.Length; offset += 2 + (output[offset] << 8 | output[offset + 1])) count++;
        Assert.Equal(4, count);
        Assert.Equal(message, Open(output, 1, new RecordOpener(Keys)));
        Assert.Equal(message, Open(output, 7919, new RecordOpener(Keys)));
        Assert.Equal(message, Open(output, output.Length, new RecordOpener(Keys)));
    }

    [Fact]
    public void ConsecutiveMessagesChainAndCount()
    {
        var sealer = new RecordSealer(Keys);
        byte[] first = sealer.Seal("one"u8), second = sealer.Seal("one"u8);
        Assert.NotEqual(first, second);
        Assert.Equal("oneone"u8.ToArray(), Open([.. first, .. second], 5, new RecordOpener(Keys)));
    }

    [Fact]
    public void ReorderedReplayedAndMissingRecordsAreRefused()
    {
        var sealer = new RecordSealer(Keys);
        byte[] first = sealer.Seal("first"u8), second = sealer.Seal("second"u8), third = sealer.Seal("third"u8);
        Refused(second, new RecordOpener(Keys));

        foreach (var next in new[] { first, third })
        {
            var opener = new RecordOpener(Keys);
            Assert.Equal("first"u8.ToArray(), Open(first, 100, opener));
            Refused(next, opener);
        }
    }

    /// <summary>Řetězec CBC sám opakování nepozná, když útočník trefí stejný předchozí blok; to hlídá až pořadí v hashi.</summary>
    [Fact]
    public void TheSequenceNumberAloneStopsAReplay()
    {
        var clear = DecryptCbc(Keys, new RecordSealer(Keys).Seal("one"u8).AsSpan(2));
        using var aes = Aes.Create();
        aes.Key = Keys.Key;
        var first = aes.EncryptCbc(clear, Keys.IV, PaddingMode.None);
        var again = aes.EncryptCbc(clear, first.AsSpan(^16..), PaddingMode.None);
        var opener = new RecordOpener(Keys);
        Assert.Equal("one"u8.ToArray(), Open([0, 32, .. first], 100, opener));
        Refused([0, 32, .. again], opener);
    }

    [Fact]
    public void TamperingAnywhereYieldsNoPlaintext()
    {
        var output = new RecordSealer(Keys).Seal("attack at dawn, bring snacks"u8);
        for (var index = 2; index < output.Length; index++)
        {
            var tampered = output.ToArray();
            tampered[index] ^= 0x01;
            Refused(tampered, new RecordOpener(Keys));
        }
    }

    [Fact]
    public void ABodyLengthPastTheRecordIsRefusedEvenWithAGoodHash()
    {
        foreach (var body in new[] { 11, 30, 0xffff })
        {
            byte[] covered = [(byte)(body >> 8), (byte)body, .. new byte[10]];
            using var aes = Aes.Create();
            aes.Key = Keys.Key;
            byte[] clear = [.. covered, .. SHA1.HashData([0, 0, 0, 0, .. covered])];
            Refused([0, 32, .. aes.EncryptCbc(clear, Keys.IV, PaddingMode.None)], new RecordOpener(Keys));
        }
    }

    [Theory]
    [InlineData(0), InlineData(16), InlineData(17), InlineData(31), InlineData(33), InlineData(65_535)]
    public void MisframedLengthIsRefusedBeforeTheRestArrives(int length)
    {
        Refused([(byte)(length >> 8), (byte)length], new RecordOpener(Keys));
        Refused([(byte)(length >> 8), (byte)length, .. new byte[length]], new RecordOpener(Keys));
    }

    [Fact]
    public void WrongKeyFailsIntegrity()
    {
        var other = Keys;
        other.Key[0] ^= 0xff;
        Refused(new RecordSealer(Keys).Seal("secret"u8), new RecordOpener(other));
        Assert.Throws<ArgumentOutOfRangeException>(() => new RecordKeys(new byte[32], new byte[16]));
        Assert.Throws<ArgumentOutOfRangeException>(() => new RecordKeys(new byte[16], new byte[8]));
    }

    [Fact]
    public void PartialRecordWaitsWithoutAdvancingTheChain()
    {
        var output = new RecordSealer(Keys).Seal("patience"u8);
        var opener = new RecordOpener(Keys);
        InboundBuffer cipher = new(), plain = new();
        cipher.Append(output.AsSpan(..^1));
        opener.Open(cipher, plain);
        opener.Open(cipher, plain);
        Assert.True(plain.IsEmpty);
        Assert.Equal(output.Length - 1, cipher.Count);
        cipher.Append(output.AsSpan(^1..));
        opener.Open(cipher, plain);
        Assert.Equal("patience"u8.ToArray(), Drain(plain));
    }

    [Fact]
    public void DamageIsRefusedWithoutAnyOtherException()
    {
        var generator = new SeededGenerator(30);
        var message = SwiftVectors.Body(3000);
        var output = new RecordSealer(Keys).Seal(message);
        for (var round = 0; round < 1500; round++)
        {
            using var opener = new RecordOpener(Keys);
            InboundBuffer cipher = new(), plain = new();
            cipher.Append(generator.Damaged(output));
            try { opener.Open(cipher, plain); }
            catch (RecordException) { }
            // Poškození za koncem záznamu nevadí, jinak nesmí vyjít nic.
            if (!plain.IsEmpty) Assert.Equal(message, Drain(plain));
        }
    }
}
