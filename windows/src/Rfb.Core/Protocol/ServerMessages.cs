// Copyright © 2026 Turing Software, LLC
// SPDX-License-Identifier: Apache-2.0
// Převedeno do C# z Marionette v1.0.2 (ARDProtocol/ServerMessages.swift, FileTransfer.swift), upraveno pro RemoteApps.

using System.Buffers.Binary;
using System.Diagnostics.CodeAnalysis;
using System.Text;
using Rfb.Core.Wire;

namespace Rfb.Core.Protocol;

/// <summary>První bajt zpráv od serveru.</summary>
public static class ServerMessageType
{
    public const byte FramebufferUpdate = 0x00;
    public const byte Bell = 0x02;
    public const byte CutText = 0x03;
    public const byte Status = 0x14;
    public const byte Accessibility = 0x15;
    public const byte DropDestination = 0x1e;
    public const byte PasteboardData = 0x1f;
    public const byte DragPasteboard = 0x20;
    public const byte FileTransfer = 0x22;
    public const byte UserRequest = 0x23;
    public const byte SystemInfo = 0x51;
}

/// <summary>Stavy, které Mac hlásí, jakmile se prohlížeč představí. Přijít může i jiné číslo.</summary>
public enum MiscStatus : ushort
{
    /// <summary>Uživatel Macu relaci ukončil; hned potom se zavře spojení.</summary>
    SessionEndedByUser = 1,
    PasteboardChanged = 2,
    PasteboardDataNeeded = 3,
    /// <summary>Chodí, když dvě sekundy nic jiného nepřišlo.</summary>
    Heartbeat = 4,
    DisplaysAsleep = 5,
    DisplaysAwake = 6,
    ControlAllowed = 9,
    ObserveOnly = 10,
    PointerHidden = 11,
    PointerShown = 12,
    /// <summary>Na Macu se někdo přihlásil nebo odhlásil.</summary>
    UserSessionChanged = 17,
}

/// <summary>Hlavička obdélníku. Pseudokódování pole používají po svém, nebo je nechávají nulová.</summary>
public readonly record struct RectangleHeader(ushort X, ushort Y, ushort Width, ushort Height, RfbEncoding Encoding);

public abstract record RectangleBody
{
    private RectangleBody() { }

    /// <summary>Nezabalené pixely ve formátu relace.</summary>
    public sealed record Raw(byte[] Pixels) : RectangleBody;
    /// <summary>Další kus společného proudu zlib; rozbalí se na pixely.</summary>
    public sealed record Zlib(byte[] Chunk) : RectangleBody;
    /// <summary>Dlaždice 8×8 v podobě, jak přišly.</summary>
    public sealed record Adaptive(byte[] Data) : RectangleBody;
    /// <summary>Zabalený klíč a IV pro záznamovou vrstvu, 36 bajtů. Co je v proudu za ním, je už šifrované.</summary>
    public sealed record Rekey(byte[] WrappedKeys) : RectangleBody;
    /// <summary>Uloží tvar kurzoru, nebo (s prázdnými daty) vybere uložený. Patří do <see cref="CursorCache"/>.</summary>
    public sealed record CursorShape(uint CacheId, byte[] Deflated) : RectangleBody;
    /// <summary>Kurzor na Macu někdo posunul; pozice je v hlavičce.</summary>
    public sealed record CursorPosition : RectangleBody;
    public sealed record Layout(DisplayLayout Value) : RectangleBody;
    /// <summary>Rozložení klávesnice, které má Mac zapnuté, a jestli je kurzor v poli pro heslo.</summary>
    public sealed record KeyboardSource(string InputSourceId, bool IsSecureInputActive) : RectangleBody;
    /// <summary>Nová velikost obrazu je v hlavičce.</summary>
    public sealed record DesktopSize : RectangleBody;
    public sealed record LastRectangle : RectangleBody;
    /// <summary>Obsah, pro který tahle aplikace nemá použití (i ZRLE a video, o které nežádá); už přeskočený.</summary>
    public sealed record Ignored : RectangleBody;
    /// <summary>Obsah se známou délkou, který nešel přečíst; přeskočený. Důvod je pro diagnostiku.</summary>
    public sealed record Unusable(string Reason) : RectangleBody;
}

/// <summary>Obsah schránky od Macu; čte ho <see cref="PasteboardArchive.Items"/>.</summary>
/// <param name="IsPromisesOnly">V archivu jsou jen názvy typů bez dat.</param>
/// <param name="Token">Hodnota z naší žádosti.</param>
public sealed record PasteboardData(bool IsPromisesOnly, uint Token, int UncompressedLength, byte[] Compressed);

public abstract record ServerEvent
{
    private ServerEvent() { }

    public sealed record UpdateBegan(int RectangleCount) : ServerEvent;
    public sealed record Rectangle(RectangleHeader Header, RectangleBody Body) : ServerEvent;
    public sealed record UpdateEnded : ServerEvent;
    public sealed record Bell : ServerEvent;
    public sealed record Status(MiscStatus Value) : ServerEvent;
    public sealed record Pasteboard(PasteboardData Data) : ServerEvent;
    /// <summary>Zpráva, kterou aplikace nepoužívá (tažení, soubory, stará textová schránka…), přeskočená podle své délky.</summary>
    public sealed record Skipped(byte Type, int Length) : ServerEvent;
}

/// <summary>
/// Dělá z proudu bajtů události, po jednom obdélníku nebo zprávě. Délky z drátu mají strop dřív, než se na ně čeká nebo
/// kvůli nim alokuje, takže nesmyslná délka ukončí relaci a nevyčerpá paměť.
/// </summary>
public sealed class ServerMessageParser
{
    /// <summary>Nezabalený 5K obraz s rezervou.</summary>
    private const int MaximumPixelPayload = 96 << 20;
    private const int MaximumCursorPayload = 1 << 20;
    public const int MaximumPasteboardPayload = 100 << 20;
    private const int MaximumCutText = 1 << 20;
    private const int MaximumSystemInfo = 16 << 20;
    private const int MaximumDropPath = 4096;
    /// <summary>Kus souboru má 64 KiB; zabalený může vyjít o něco větší.</summary>
    private const int MaximumFileTransfer = 65536 + 16384;

    private int? _rectanglesRemaining;

    /// <summary>Formát, o který klient naposledy požádal.</summary>
    public PixelFormat PixelFormat { get; set; } = PixelFormat.Bgrx;

    /// <summary>True mezi hlavičkou změny obrazu a jejím koncem.</summary>
    public bool IsInsideUpdate => _rectanglesRemaining is not null;

    /// <summary>Vydá další událost; false, když na ni ještě nedorazily všechny bajty.</summary>
    /// <exception cref="MalformedException">Proud nejde dál číst, spojení je potřeba ukončit.</exception>
    public bool TryNext(InboundBuffer buffer, [NotNullWhen(true)] out ServerEvent? next)
    {
        next = null;
        if (_rectanglesRemaining is not { } remaining)
        {
            if (!buffer.TryParse(ParseMessage, out var message)) return false;
            if (message is ServerEvent.UpdateBegan update) _rectanglesRemaining = update.RectangleCount;
            next = message;
        }
        else if (remaining == 0)
        {
            _rectanglesRemaining = null;
            next = new ServerEvent.UpdateEnded();
        }
        else
        {
            if (!buffer.TryParse(ParseRectangle, out var rectangle)) return false;
            _rectanglesRemaining = rectangle.Body is RectangleBody.LastRectangle ? 0 : remaining - 1;
            next = rectangle;
        }
        return true;
    }

    private static ServerEvent ParseMessage(ref WireReader reader)
    {
        var type = reader.U8();
        switch (type)
        {
            case ServerMessageType.FramebufferUpdate:
                reader.Skip(1);
                return new ServerEvent.UpdateBegan(reader.U16());
            case ServerMessageType.Bell:
                return new ServerEvent.Bell();
            case ServerMessageType.Status:
                reader.Skip(1);
                var body = reader.Sub(reader.U16());
                if (body.Remaining < 4) break;
                body.Skip(2); // verze
                return new ServerEvent.Status((MiscStatus)body.U16());
            case ServerMessageType.PasteboardData:
                return ParsePasteboard(ref reader);
            case ServerMessageType.CutText:
                reader.Skip(3);
                reader.Skip(reader.Length32(MaximumCutText, "textová schránka"));
                break;
            case ServerMessageType.Accessibility:
                // Jediná zpráva, kterou Mac píše v pořadí little-endian.
                reader.Skip(12);
                reader.Skip(BinaryPrimitives.ReverseEndianness(reader.U16()));
                break;
            case ServerMessageType.UserRequest:
                reader.Skip(1);
                // Pevná část je ve zprávě vždy, i když délka říká méně.
                reader.Skip(Math.Max((int)reader.U16(), 14));
                break;
            case ServerMessageType.SystemInfo:
                reader.Skip(1);
                reader.Skip(reader.Length32(MaximumSystemInfo, "informace o systému"));
                break;
            case ServerMessageType.DropDestination:
                reader.Skip(7);
                reader.Skip(reader.Length32(MaximumDropPath, "cíl tažení"));
                break;
            case ServerMessageType.DragPasteboard:
                reader.Skip(7);
                reader.Length32(MaximumPasteboardPayload, "rozbalené tažení");
                reader.Skip(reader.Length32(MaximumPasteboardPayload, "tažení"));
                break;
            case ServerMessageType.FileTransfer:
                reader.Skip(1);
                var length = reader.Length32(MaximumFileTransfer, "přenos souborů");
                if (length < 8) throw new MalformedException($"přenos souborů: {length} B");
                reader.Skip(length);
                break;
            default:
                // Nad záznamovou vrstvou proud nemá žádné rámce, neznámá zpráva se proto nedá přeskočit.
                throw new MalformedException($"neznámá zpráva serveru 0x{type:x2}");
        }
        return new ServerEvent.Skipped(type, reader.Offset);
    }

    private static ServerEvent.Pasteboard ParsePasteboard(ref WireReader reader)
    {
        reader.Skip(1);
        var flags = reader.U8();
        reader.Skip(1);
        var token = reader.U32();
        var uncompressed = reader.Length32(MaximumPasteboardPayload, "rozbalená schránka");
        var compressed = reader.Length32(MaximumPasteboardPayload, "schránka");
        return new(new((flags & 1) != 0, token, uncompressed, reader.Take(compressed)));
    }

    private ServerEvent.Rectangle ParseRectangle(ref WireReader reader)
    {
        var header = new RectangleHeader(reader.U16(), reader.U16(), reader.U16(), reader.U16(), (RfbEncoding)reader.I32());
        return new(header, ParseBody(ref reader, header));
    }

    private RectangleBody ParseBody(ref WireReader reader, RectangleHeader header)
    {
        switch (header.Encoding)
        {
            case RfbEncoding.Raw:
                var length = (long)header.Width * header.Height * PixelFormat.BytesPerPixel;
                if (length > MaximumPixelPayload) throw new MalformedException($"nezabalený obdélník: {length} B");
                return new RectangleBody.Raw(reader.Take((int)length));
            case RfbEncoding.Zlib:
                return new RectangleBody.Zlib(reader.Take(reader.Length32(MaximumPixelPayload, "obdélník zlib")));
            case RfbEncoding.AppleAdaptive:
                return new RectangleBody.Adaptive(reader.Take(reader.Length32(MaximumPixelPayload, "obdélník Adaptive")));
            case RfbEncoding.AppleRekey:
                return new RectangleBody.Rekey(reader.Take(36));
            case RfbEncoding.AppleCursorImage:
                return new RectangleBody.CursorShape(reader.U32(), reader.Take(reader.Length32(MaximumCursorPayload, "tvar kurzoru")));
            case RfbEncoding.AppleCursorPosition:
                return new RectangleBody.CursorPosition();
            case RfbEncoding.AppleDisplayLayout:
                return Framed(ref reader, static (ref WireReader field) => new RectangleBody.Layout(DisplayLayout.Parse(ref field)));
            case RfbEncoding.AppleKeyboardSource:
                return Framed(ref reader, static (ref WireReader field) =>
                {
                    field.Skip(2); // verze
                    var flags = field.U32();
                    return new RectangleBody.KeyboardSource(Encoding.UTF8.GetString(field.Span(field.U16())), (flags & 1) != 0);
                });
            case RfbEncoding.DesktopSize:
                return new RectangleBody.DesktopSize();
            case RfbEncoding.LastRect:
                return new RectangleBody.LastRectangle();
            case RfbEncoding.Zrle:
                reader.Skip(reader.Length32(MaximumPixelPayload, "obdélník ZRLE"));
                return new RectangleBody.Ignored();
            case RfbEncoding.AppleDisplayInfo:
                // Starší seznam displejů: deset bajtů hlavičky s počtem na konci, pak 0x1c na každý displej.
                reader.Skip(8);
                reader.Skip(reader.U16() * 0x1c);
                return new RectangleBody.Ignored();
            case RfbEncoding.AppleVendorKeysyms or RfbEncoding.AppleDeviceInfo or RfbEncoding.AppleUserInfo or RfbEncoding.AppleMediaStream:
                reader.Skip(reader.U16());
                return new RectangleBody.Ignored();
            default:
                throw new MalformedException($"kódování {(int)header.Encoding} (0x{(int)header.Encoding:x}), o které nikdo nežádal");
        }
    }

    /// <summary>Čte pole s 16bitovou délkou. Když mu nejde rozumět, proud za ním je v pořádku, a tak se jen přeskočí.</summary>
    private static RectangleBody Framed(ref WireReader reader, WireParser<RectangleBody> parse)
    {
        var field = reader.Sub(reader.U16());
        try
        {
            return parse(ref field);
        }
        catch (MalformedException error)
        {
            return new RectangleBody.Unusable(error.Message);
        }
    }
}
