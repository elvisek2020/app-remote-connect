// Copyright © 2026 Turing Software, LLC
// SPDX-License-Identifier: Apache-2.0
// Převedeno do C# z Marionette v1.0.2 (ARDProtocol/ClientMessages.swift), upraveno pro RemoteApps.

using Rfb.Core.Desktop;
using Rfb.Core.Wire;

namespace Rfb.Core.Protocol;

/// <summary>První bajt zpráv pro server.</summary>
public static class ClientMessageType
{
    public const byte SetPixelFormat = 0x00;
    public const byte SetEncodings = 0x02;
    public const byte FramebufferUpdateRequest = 0x03;
    public const byte KeyEvent = 0x04;
    public const byte PointerEvent = 0x05;
    public const byte SetServerScaling = 0x08;
    public const byte AutoFramebufferUpdate = 0x09;
    public const byte SetMode = 0x0a;
    public const byte PasteboardFetch = 0x0b;
    public const byte SetDisplay = 0x0d;
    /// <summary>Klávesa nebo myš v jednom šifrovaném bloku (<see cref="EncryptedInput"/>).</summary>
    public const byte EncryptedInputEvent = 0x10;
    public const byte SetEncryption = 0x12;
    public const byte AutoPasteboard = 0x15;
    /// <summary>Druhá zpráva o vstupu; posun je jeden z jejích druhů.</summary>
    public const byte Event2 = 0x17;
    public const byte PasteboardData = 0x1f;
    public const byte ViewerInfo = 0x21;
}

/// <summary>Kódování obrazu a pseudokódování, kterými chodí všechno ostatní.</summary>
public enum RfbEncoding
{
    Raw = 0,
    Zlib = 6,
    Zrle = 16,
    DesktopSize = -223,
    LastRect = -224,
    AppleMediaStream = 0x3f2,
    /// <summary>Dlaždice 8×8, obraz v kvalitě Adaptive.</summary>
    AppleAdaptive = 0x3f3,
    AppleCursorPosition = 0x44c,
    AppleDisplayInfo = 0x44d,
    AppleUserInfo = 0x44e,
    AppleRekey = 0x44f,
    AppleCursorImage = 0x450,
    AppleDisplayLayout = 0x451,
    AppleVendorKeysyms = 0x453,
    AppleKeyboardSource = 0x455,
    AppleDeviceInfo = 0x456,
}

public static class EncodingLists
{
    // Mac posílá všechno, co v seznamu najde; každou položku tedy umíme přečíst, nebo aspoň přeskočit.
    private static readonly RfbEncoding[] Metadata =
    [
        RfbEncoding.Raw, RfbEncoding.AppleCursorPosition, RfbEncoding.AppleDisplayInfo, RfbEncoding.AppleRekey, RfbEncoding.AppleCursorImage,
        RfbEncoding.AppleDisplayLayout, RfbEncoding.AppleVendorKeysyms, RfbEncoding.AppleKeyboardSource, RfbEncoding.DesktopSize, RfbEncoding.LastRect,
    ];

    /// <summary>Plná kvalita: jen zlib, takže Mac posílá bezeztrátově a nemá v záloze nic, co neumíme.</summary>
    public static readonly IReadOnlyList<RfbEncoding> StandardFull = [.. Metadata, RfbEncoding.Zlib];

    /// <summary>Kvalita Adaptive. Mac kóduje prvním obrazovým kodekem v seznamu a poslední bezeztrátový si nechává v záloze.</summary>
    public static readonly IReadOnlyList<RfbEncoding> StandardAdaptive = [.. Metadata, RfbEncoding.AppleAdaptive, RfbEncoding.Zlib];
}

public enum ViewerMode : ushort
{
    Observe = 0,
    Control = 1,
    /// <summary>Ovládání s odpojenou klávesnicí a myší Macu.</summary>
    ExclusiveControl = 2,
}

/// <summary>Zprávy pro server; každá metoda vrací celou zprávu.</summary>
public static class ClientMessage
{
    private const ushort ScrollWheelKind = 11;
    private const uint ContinuousScroll = 1 << 1;

    public static byte[] ClientInit(ClientInitFlags flags) => [(byte)flags];

    public static byte[] SetPixelFormat(PixelFormat format)
    {
        var writer = new WireWriter(20).U8(ClientMessageType.SetPixelFormat).Zeros(3);
        format.Write(writer);
        return writer.ToArray();
    }

    public static byte[] SetEncodings(IReadOnlyList<RfbEncoding> encodings)
    {
        var writer = new WireWriter(4 + encodings.Count * 4).U8(ClientMessageType.SetEncodings).U8(0).U16(checked((ushort)encodings.Count));
        foreach (var encoding in encodings) writer.I32((int)encoding);
        return writer.ToArray();
    }

    public static byte[] FramebufferUpdateRequest(bool incremental, ushort x, ushort y, ushort width, ushort height) =>
        new WireWriter().U8(ClientMessageType.FramebufferUpdateRequest).U8(incremental ? (byte)1 : (byte)0).U16(x).U16(y).U16(width).U16(height).ToArray();

    /// <summary>Nešifrovaná podoba, jen pro Mac, který <see cref="EncryptedInput"/> nepřijímá.</summary>
    public static byte[] KeyEvent(uint keysym, bool isDown) =>
        new WireWriter().U8(ClientMessageType.KeyEvent).U8(isDown ? (byte)1 : (byte)0).U16(0).U32(keysym).ToArray();

    /// <inheritdoc cref="KeyEvent"/>
    public static byte[] PointerEvent(byte buttonMask, ushort x, ushort y) =>
        new WireWriter().U8(ClientMessageType.PointerEvent).U8(buttonMask).U16(x).U16(y).ToArray();

    /// <summary>Tlačítka v číslování Applu: bit 0 levé, 1 pravé, 2 prostřední (RFB má pravé a prostřední obráceně).</summary>
    public static byte ButtonMask(PointerButtons buttons) =>
        (byte)((buttons.HasFlag(PointerButtons.Left) ? 1 : 0) | (buttons.HasFlag(PointerButtons.Right) ? 2 : 0) | (buttons.HasFlag(PointerButtons.Middle) ? 4 : 0));

    /// <summary>Posun o vzdálenost v bodech, v místě kurzoru. Kladné hodnoty jsou nahoru a doleva.</summary>
    /// <param name="isContinuous">Přesná vzdálenost z touchpadu, ne zoubky kolečka.</param>
    public static byte[] Scroll(int deltaX, int deltaY, ushort x, ushort y, bool isContinuous = true)
    {
        const int pointsPerLine = 10;
        ReadOnlySpan<int> axes = [deltaX, deltaY, 0];
        var writer = new WireWriter(58).U8(ClientMessageType.Event2).U8(0).U16(54).U16(1).U16(ScrollWheelKind);
        foreach (var points in axes) writer.I16((short)Math.Clamp(points / pointsPerLine, short.MinValue, short.MaxValue));
        foreach (var points in axes) writer.I32((int)Math.Clamp(points * 65536L / pointsPerLine, int.MinValue, int.MaxValue));
        foreach (var points in axes) writer.I32(points);
        // Fáze gesta, fáze setrvačnosti a počet posunů: kolečko ani touchpad ve Windows je nehlásí.
        return writer.Zeros(12).U32(isContinuous ? ContinuousScroll : 0).U16(x).U16(y).ToArray();
    }

    /// <summary>Představí prohlížeč. Bez toho Mac neposílá stavové zprávy.</summary>
    public static byte[] ViewerInfo()
    {
        var writer = new WireWriter(66).U8(ClientMessageType.ViewerInfo).U8(0).U16(62)
            .U16(1) // druh aplikace: obecný prohlížeč
            .U32(2) // aplikace: Screen Sharing
            .U32(6).U32(1).U32(0) // její verze
            .U32(26).U32(6).U32(2); // verze macOS
        // Typy zpráv, které prohlížeč zvládá, stejně jako je uvádí Apple. Bit 20 Mac zkoumá před každým stavem.
        Span<byte> handled = stackalloc byte[32];
        handled.Clear();
        handled[0] = 0xb0;
        handled[2] = 0x0c;
        handled[3] = 0x03;
        handled[4] = 0x90;
        handled[10] = 0x40;
        return writer.Bytes(handled).ToArray();
    }

    public static byte[] SetMode(ViewerMode mode) => new WireWriter().U8(ClientMessageType.SetMode).U8(0).U16((ushort)mode).ToArray();

    /// <summary>Mac vygeneruje nový klíč a začne posílat šifrované záznamy.</summary>
    public static byte[] StartEncryption() => [ClientMessageType.SetEncryption, 0, 0, 1, 0, 1, 0, 1, 0, 0, 0, 1];

    /// <summary>Oznámí, že všechno, co po výměně klíče pošleme, je v záznamech.</summary>
    public static byte[] EnableInboundDecryption() => [ClientMessageType.SetEncryption, 0, 0, 2, 0, 1, 0, 0];

    public static byte[] AutoPasteboard(bool enabled) => [ClientMessageType.AutoPasteboard, 0, 0, enabled ? (byte)1 : (byte)2, 0, 0, 0, 0];

    /// <summary>Vyžádá schránku Macu; <paramref name="token"/> se vrátí v odpovědi.</summary>
    public static byte[] PasteboardFetch(uint token) => new WireWriter().U8(ClientMessageType.PasteboardFetch).Zeros(3).U32(token).ToArray();

    /// <summary>Mac bude posílat změny obdélníku sám. Nulový interval znamená tak často, jak snímá; null posílání vypne.</summary>
    public static byte[] AutoFramebufferUpdate(TimeSpan? interval, ushort width, ushort height)
    {
        var microseconds = interval is { } time ? (uint)Math.Clamp(time.Ticks / TimeSpan.TicksPerMicrosecond, 0, uint.MaxValue - 1) : uint.MaxValue;
        return new WireWriter().U8(ClientMessageType.AutoFramebufferUpdate).U8(0).U16(1).U32(microseconds).U16(0).U16(0).U16(width).U16(height).ToArray();
    }

    /// <summary>Sdílí jeden displej, nebo všechny dohromady, když je <paramref name="id"/> null.</summary>
    public static byte[] SetDisplay(uint? id) =>
        new WireWriter().U8(ClientMessageType.SetDisplay).U8(id is null ? (byte)1 : (byte)0).U16(0).U32(id ?? 0).ToArray();

    /// <summary>Mac obraz před kódováním zmenší na <paramref name="factor"/> (nad 0, nejvýš 1) skutečné velikosti.</summary>
    public static byte[] SetServerScaling(double factor)
    {
        if (!(factor > 0 && factor <= 1)) throw new ArgumentOutOfRangeException(nameof(factor));
        return new WireWriter().U8(ClientMessageType.SetServerScaling).U8(0).F64(factor).ToArray();
    }
}
