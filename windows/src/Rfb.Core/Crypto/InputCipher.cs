// Copyright © 2026 Turing Software, LLC
// SPDX-License-Identifier: Apache-2.0
// Převedeno do C# z Marionette v1.0.2 (ARDCrypto/InputCipher.swift), upraveno pro RemoteApps.

using System.Security.Cryptography;

namespace Rfb.Core.Crypto;

/// <summary>
/// Šifruje události klávesnice a myši do zpráv `EncryptedInputEvent`: každá je jeden blok AES-128-ECB pod klíčem
/// záznamové vrstvy (tím z výměny klíčů, ne z přihlášení). Jde volat z libovolného vlákna.
/// </summary>
public sealed class InputCipher : IDisposable
{
    public const int BlockLength = 16;
    private const byte MessageType = 0x10;

    private readonly Aes _aes = Aes.Create();
    private readonly Lock _lock = new();

    public InputCipher(ReadOnlySpan<byte> key)
    {
        ArgumentOutOfRangeException.ThrowIfNotEqual(key.Length, BlockLength);
        _aes.SetKey(key);
    }

    /// <summary>Celá zpráva pro jeden blok události: typ, příznaky, zašifrovaný blok.</summary>
    public byte[] Message(byte flags, ReadOnlySpan<byte> block)
    {
        ArgumentOutOfRangeException.ThrowIfNotEqual(block.Length, BlockLength);
        var message = new byte[2 + BlockLength];
        (message[0], message[1]) = (MessageType, flags);
        lock (_lock) _aes.EncryptEcb(block, message.AsSpan(2), PaddingMode.None);
        return message;
    }

    public void Dispose()
    {
        lock (_lock) _aes.Dispose();
    }
}
