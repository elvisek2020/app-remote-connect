// Copyright © 2026 Turing Software, LLC
// SPDX-License-Identifier: Apache-2.0
// Převedeno do C# z Marionette v1.0.2 (ARDCrypto/RecordLayer.swift), upraveno pro RemoteApps.

using System.Buffers.Binary;
using System.Security.Cryptography;
using Rfb.Core.Wire;

namespace Rfb.Core.Crypto;

/// <summary>Klíč AES-128 a IV z výměny klíčů. Oba směry z nich vycházejí a pak se jejich řetězce rozejdou.</summary>
public sealed class RecordKeys
{
    /// <summary>Délka těla výměny: u32 generace, zabalený klíč, zabalený IV.</summary>
    public const int RekeyLength = 36;

    public byte[] Key { get; }
    public byte[] IV { get; }

    public RecordKeys(byte[] key, byte[] iv)
    {
        // Bez kontroly by z delšího klíče tiše vznikl AES-256.
        ArgumentOutOfRangeException.ThrowIfNotEqual(key.Length, RecordFormat.Block);
        ArgumentOutOfRangeException.ThrowIfNotEqual(iv.Length, RecordFormat.Block);
        (Key, IV) = (key, iv);
    }

    /// <summary>Rozbalí klíče z těla výměny. Každá půlka je samostatný blok AES pod klíčem z přihlášení.</summary>
    public static RecordKeys Unwrap(ReadOnlySpan<byte> body, ReadOnlySpan<byte> wrapKey, out uint generation)
    {
        if (body.Length != RekeyLength) throw new MalformedException($"výměna klíčů má {body.Length} B");
        ArgumentOutOfRangeException.ThrowIfNotEqual(wrapKey.Length, RecordFormat.Block);
        generation = BinaryPrimitives.ReadUInt32BigEndian(body);
        using var aes = Aes.Create();
        aes.SetKey(wrapKey);
        return new(aes.DecryptEcb(body[4..20], PaddingMode.None), aes.DecryptEcb(body[20..36], PaddingMode.None));
    }

    /// <summary>Smaže klíče. Zavolat, až z nich vznikne <see cref="RecordSealer"/>, <see cref="RecordOpener"/> a <see cref="InputCipher"/>.</summary>
    public void Clear()
    {
        CryptographicOperations.ZeroMemory(Key);
        CryptographicOperations.ZeroMemory(IV);
    }
}

/// <summary>Po této chybě je směr nepoužitelný a spojení se musí zavřít.</summary>
public sealed class RecordException(string message) : Exception(message);

/// <summary>
/// u16 délka šifry, pak AES-128-CBC( u16 délka těla ‖ tělo ‖ výplň ‖ SHA1(u32 pořadí ‖ vše před ním) ).
/// </summary>
internal static class RecordFormat
{
    public const int Block = 16;
    public const int Trailer = SHA1.HashSizeInBytes;
    public const int BodyLengthField = 2;
    /// <summary>Největší šifra, jakou délka popíše, v celých blocích.</summary>
    public const int MaximumCiphertext = ushort.MaxValue / Block * Block;
    public const int MaximumBody = MaximumCiphertext - BodyLengthField - Trailer;
    public const int MinimumCiphertext = (BodyLengthField + Trailer + Block - 1) / Block * Block;
    /// <summary>Před otevřeným textem v pracovním poli leží pořadí záznamu, aby se hash počítal z jednoho kusu.</summary>
    public const int SequenceLength = 4;

    public static int CiphertextLength(int body) => (BodyLengthField + body + Trailer + Block - 1) / Block * Block;

    /// <param name="scratch">Pořadí a za ním otevřený text včetně místa na hash.</param>
    public static void ComputeTrailer(Span<byte> scratch, uint sequence, Span<byte> trailer)
    {
        BinaryPrimitives.WriteUInt32BigEndian(scratch, sequence);
        SHA1.HashData(scratch[..^Trailer], trailer);
    }
}

/// <summary>
/// Balí odchozí zprávy do záznamů. Není pro víc vláken: zabalení a odeslání musí být jedna kritická sekce, protože
/// záznam jde rozšifrovat jen v pořadí, v jakém vznikl.
/// </summary>
public sealed class RecordSealer : IDisposable
{
    private readonly ICryptoTransform _cipher;
    private readonly byte[] _clear = new byte[RecordFormat.SequenceLength + RecordFormat.MaximumCiphertext];
    private uint _sequence;

    public RecordSealer(RecordKeys keys)
    {
        using var aes = Aes.Create();
        (aes.Mode, aes.Padding) = (CipherMode.CBC, PaddingMode.None);
        _cipher = aes.CreateEncryptor(keys.Key, keys.IV);
    }

    /// <summary>Jedna celá zpráva jako jeden nebo víc záznamů.</summary>
    public byte[] Seal(ReadOnlySpan<byte> message)
    {
        var (full, rest) = Math.DivRem(message.Length, RecordFormat.MaximumBody);
        var length = full * (2L + RecordFormat.MaximumCiphertext);
        if (rest > 0 || full == 0) length += 2 + RecordFormat.CiphertextLength(rest);
        var output = new byte[checked((int)length)];
        var offset = 0;
        do
        {
            var body = message[..Math.Min(RecordFormat.MaximumBody, message.Length)];
            message = message[body.Length..];
            offset += SealRecord(body, output, offset);
        } while (!message.IsEmpty);
        return output;
    }

    private int SealRecord(ReadOnlySpan<byte> body, byte[] output, int offset)
    {
        var length = RecordFormat.CiphertextLength(body.Length);
        var scratch = _clear.AsSpan(0, RecordFormat.SequenceLength + length);
        var plaintext = scratch[RecordFormat.SequenceLength..];
        BinaryPrimitives.WriteUInt16BigEndian(plaintext, (ushort)body.Length);
        body.CopyTo(plaintext[RecordFormat.BodyLengthField..]);
        plaintext[(RecordFormat.BodyLengthField + body.Length)..^RecordFormat.Trailer].Clear();
        RecordFormat.ComputeTrailer(scratch, _sequence++, plaintext[^RecordFormat.Trailer..]);
        BinaryPrimitives.WriteUInt16BigEndian(output.AsSpan(offset), (ushort)length);
        // TransformBlock nese řetězec CBC z volání do volání.
        if (_cipher.TransformBlock(_clear, RecordFormat.SequenceLength, length, output, offset + 2) != length) throw new CryptographicException();
        return 2 + length;
    }

    public void Dispose()
    {
        _cipher.Dispose();
        CryptographicOperations.ZeroMemory(_clear);
    }
}

/// <summary>Rozbaluje příchozí záznamy zpátky do proudu bajtů. Není pro víc vláken.</summary>
public sealed class RecordOpener : IDisposable
{
    private readonly ICryptoTransform _cipher;
    private readonly byte[] _record = new byte[RecordFormat.MaximumCiphertext];
    private readonly byte[] _clear = new byte[RecordFormat.SequenceLength + RecordFormat.MaximumCiphertext];
    private readonly WireParser<int> _takeRecord;
    private uint _sequence;

    public RecordOpener(RecordKeys keys)
    {
        using var aes = Aes.Create();
        (aes.Mode, aes.Padding) = (CipherMode.CBC, PaddingMode.None);
        _cipher = aes.CreateDecryptor(keys.Key, keys.IV);
        _takeRecord = TakeRecord;
    }

    /// <summary>
    /// Přesune všechny celé záznamy z <paramref name="ciphertext"/> do <paramref name="plaintext"/>. Necelý počká, až
    /// dorazí zbytek. Zpráva může přesahovat přes záznamy, výsledek je tedy proud, ne zprávy.
    /// </summary>
    public void Open(InboundBuffer ciphertext, InboundBuffer plaintext)
    {
        while (ciphertext.TryParse(_takeRecord, out var length) && length > 0) plaintext.Append(Decrypt(length));
    }

    /// <summary>Zkopíruje celý záznam do pracovního pole. Nula znamená, že ještě nedorazil; bez výjimky, protože to
    /// nastane skoro po každém čtení ze sítě.</summary>
    private int TakeRecord(ref WireReader reader)
    {
        var ahead = reader;
        if (ahead.Remaining < 2) return 0;
        int length = ahead.U16();
        if (length % RecordFormat.Block != 0 || length < RecordFormat.MinimumCiphertext) throw new RecordException($"Záznam má nemožnou délku {length} B.");
        if (ahead.Remaining < length) return 0;
        ahead.Span(length).CopyTo(_record);
        reader = ahead;
        return length;
    }

    /// <summary>Volá se jen s celým záznamem v ruce: dešifrování posune řetězec CBC nenávratně.</summary>
    private ReadOnlySpan<byte> Decrypt(int length)
    {
        if (_cipher.TransformBlock(_record, 0, length, _clear, RecordFormat.SequenceLength) != length) throw new CryptographicException();
        var sequence = _sequence++;
        var scratch = _clear.AsSpan(0, RecordFormat.SequenceLength + length);
        ReadOnlySpan<byte> plaintext = scratch[RecordFormat.SequenceLength..];
        int body = BinaryPrimitives.ReadUInt16BigEndian(plaintext);
        Span<byte> expected = stackalloc byte[RecordFormat.Trailer];
        RecordFormat.ComputeTrailer(scratch, sequence, expected);
        if (!CryptographicOperations.FixedTimeEquals(expected, plaintext[^RecordFormat.Trailer..]) || body > length - RecordFormat.Trailer - RecordFormat.BodyLengthField)
            throw new RecordException($"Záznam {sequence} neprošel kontrolou neporušenosti.");
        return plaintext.Slice(RecordFormat.BodyLengthField, body);
    }

    public void Dispose()
    {
        _cipher.Dispose();
        CryptographicOperations.ZeroMemory(_clear);
    }
}
