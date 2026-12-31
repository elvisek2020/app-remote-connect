// Copyright © 2026 Turing Software, LLC
// SPDX-License-Identifier: Apache-2.0
// Převedeno do C# z Marionette v1.0.2 (ARDProtocol/EncryptedInput.swift), upraveno pro RemoteApps.

using System.Buffers.Binary;
using Rfb.Core.Wire;

namespace Rfb.Core.Protocol;

/// <summary>
/// Zpráva 0x10: klávesa nebo myš, jak je posílá Screen Sharing.app. Za typem a příznaky je jeden blok AES-128-ECB
/// pod klíčem záznamové vrstvy. Tady je jen rozložení bloku, šifruje ho ten, kdo má klíč.
/// </summary>
public static class EncryptedInput
{
    public const int BlockLength = 16;

    /// <summary>Myš a klávesy poslané jen znakem (keysym). Kliknutí si Mac počítá sám podle časů událostí.</summary>
    public const byte PlainFlags = 0x00;

    /// <summary>
    /// Klávesa s kódem macOS a typem klávesnice. Musí být nastavené oba bity: bit 0 čte screensharingd při rozbalení,
    /// bit 1 při zpracování. Mac pak pošle přímo klávesu i s drženým Option a Shift, které by jinak u znaků zahodil;
    /// jen při bezpečném zadávání hesla se vrací ke keysymu.
    /// </summary>
    public const byte KeyCodeFlags = 0x03;

    /// <param name="elapsedMicroseconds">Čas od předchozí klávesy nebo myši; podle něj Mac pozná dvojklik.</param>
    public static byte[] PointerBlock(byte buttonMask, ushort x, ushort y, uint elapsedMicroseconds) =>
        new WireWriter(BlockLength).Zeros(6).U32(elapsedMicroseconds).U8(0xff).U8(buttonMask).U16(x).U16(y).ToArray();

    /// <summary>S nulovým typem klávesnice a kódem si Mac najde klávesu ke keysymu ve svém rozložení.</summary>
    public static byte[] KeyBlock(uint keysym, bool isDown, uint elapsedMicroseconds, ushort keyboardType = 0, ushort virtualKeyCode = 0) =>
        new WireWriter(BlockLength).U8(0xff).U8(isDown ? (byte)1 : (byte)0).U32(keysym).U32(elapsedMicroseconds).Zeros(2)
            .U16(keyboardType).U16(virtualKeyCode).ToArray();

    public static byte[] Message(byte flags, ReadOnlySpan<byte> sealedBlock) =>
        new WireWriter(2 + BlockLength).U8(ClientMessageType.EncryptedInputEvent).U8(flags).Bytes(sealedBlock).ToArray();

    public abstract record Event;
    public sealed record PointerEvent(byte ButtonMask, ushort X, ushort Y) : Event;
    public sealed record KeyEvent(uint Keysym, bool IsDown, ushort KeyboardType = 0, ushort VirtualKeyCode = 0) : Event;

    /// <summary>Přečte rozšifrovaný blok; null, když v něm není značka myši ani klávesy.</summary>
    public static Event? Parse(ReadOnlySpan<byte> block)
    {
        if (block.Length != BlockLength) return null;
        if (block[10] == 0xff && block[0] == 0) return new PointerEvent(block[11], U16(block[12..]), U16(block[14..]));
        if (block[0] != 0xff) return null;
        return new KeyEvent(BinaryPrimitives.ReadUInt32BigEndian(block[2..]), block[1] != 0, U16(block[12..]), U16(block[14..]));
    }

    private static ushort U16(ReadOnlySpan<byte> bytes) => BinaryPrimitives.ReadUInt16BigEndian(bytes);
}
