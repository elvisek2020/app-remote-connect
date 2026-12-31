// Copyright © 2026 Turing Software, LLC
// SPDX-License-Identifier: Apache-2.0
// Převedeno do C# z Marionette v1.0.2 (ARDProtocol/Handshake.swift), upraveno pro RemoteApps.

using System.Globalization;
using System.Text;
using Rfb.Core.Wire;

namespace Rfb.Core.Protocol;

/// <summary>Dvanáct bajtů, kterými začíná každá strana.</summary>
public readonly record struct ProtocolVersion(int Major, int Minor)
{
    /// <summary>Revize Applu. Mac mluví svými rozšířeními jen s tím, kdo odpoví právě touto.</summary>
    public static readonly ProtocolVersion Apple = new(3, 889);

    public const int EncodedLength = 12;

    public override string ToString() => string.Create(CultureInfo.InvariantCulture, $"{Major:000}.{Minor:000}");
    public byte[] Encode() => Encoding.ASCII.GetBytes($"RFB {this}\n");

    public static ProtocolVersion Parse(ref WireReader reader)
    {
        var line = reader.Span(EncodedLength);
        if (!line.StartsWith("RFB "u8) || line[7] != (byte)'.' || line[11] != (byte)'\n') throw new MalformedException("tohle není řádek s verzí RFB");
        return new(Digits(line[4..7]), Digits(line[8..11]));
    }

    private static int Digits(ReadOnlySpan<byte> text)
    {
        var value = 0;
        foreach (var digit in text)
        {
            if (!char.IsAsciiDigit((char)digit)) throw new MalformedException("nečitelná verze RFB");
            value = value * 10 + (digit - '0');
        }
        return value;
    }
}

/// <summary>Způsoby přihlášení, které Mac nabízí. Tahle aplikace umí jen <see cref="Srp"/>.</summary>
public enum SecurityType : byte
{
    None = 1,
    VncPassword = 2,
    DiffieHellman = 30,
    AskToObserve = 31,
    AskToControl = 32,
    Rsa = 33,
    PreSharedKey = 34,
    Kerberos = 35,
    /// <summary>SRP-6a.</summary>
    Srp = 36,
}

/// <summary>Seznam způsobů přihlášení, nebo odmítnutí.</summary>
/// <param name="RefusalReason">Null, když server neodmítl.</param>
public sealed record SecurityOffer(IReadOnlyList<SecurityType> Types, string? RefusalReason = null)
{
    public static SecurityOffer Parse(ref WireReader reader)
    {
        int count = reader.U8();
        if (count == 0) return new([], Encoding.UTF8.GetString(reader.Span(reader.Length32(4096, "důvod odmítnutí"))));
        return new([.. reader.Take(count).Select(type => (SecurityType)type)]);
    }
}

public readonly record struct PixelFormat(
    byte BitsPerPixel, byte Depth, bool IsBigEndian, bool IsTrueColour,
    ushort RedMax, ushort GreenMax, ushort BlueMax, byte RedShift, byte GreenShift, byte BlueShift)
{
    public const int EncodedLength = 16;

    /// <summary>32 bitů, modrá v nejnižším bajtu: na drátě B, G, R, X. Formát, ve kterém Mac kreslí i Direct3D zobrazuje,
    /// takže se pixely jen kopírují.</summary>
    public static readonly PixelFormat Bgrx = new(32, 24, false, true, 255, 255, 255, 16, 8, 0);

    public int BytesPerPixel => BitsPerPixel / 8;

    public static PixelFormat Parse(ref WireReader reader)
    {
        var format = new PixelFormat(
            reader.U8(), reader.U8(), reader.U8() != 0, reader.U8() != 0,
            reader.U16(), reader.U16(), reader.U16(), reader.U8(), reader.U8(), reader.U8());
        reader.Skip(3);
        return format.BitsPerPixel is 8 or 16 or 32 ? format : throw new MalformedException($"{format.BitsPerPixel} bitů na pixel");
    }

    public void Write(WireWriter writer) => writer
        .U8(BitsPerPixel).U8(Depth).U8(IsBigEndian ? (byte)1 : (byte)0).U8(IsTrueColour ? (byte)1 : (byte)0)
        .U16(RedMax).U16(GreenMax).U16(BlueMax).U8(RedShift).U8(GreenShift).U8(BlueShift).Zeros(3);
}

[Flags]
public enum ClientInitFlags : byte
{
    /// <summary>Ostatní připojené nechat být.</summary>
    Shared = 0x01,
    /// <summary>Chceme rozšířený ServerInit od Applu.</summary>
    Extended = 0x80,
}

/// <summary>Příznaky z rozšířeného ServerInit. Bity od pátého výš jsou počet virtuálních displejů.</summary>
[Flags]
public enum ServerFlags : uint
{
    None = 0,
    /// <summary>Ovládání je zakázané, jde se jen dívat.</summary>
    ObserveOnly = 0x01,
    /// <summary>Účet má právo ovládat.</summary>
    MayControl = 0x02,
    /// <summary>Za ServerInit přijde výběr relace. Bez vyžádání by se to stát nemělo a tahle aplikace ho neumí.</summary>
    SessionSelectFollows = 0x04,
    /// <summary>Mac nemá povolené snímat svou obrazovku.</summary>
    CaptureNotPermitted = 0x08,
    Extended = 0x10,
}

/// <summary>Co o sobě Mac řekne po přijetí přihlášení.</summary>
/// <param name="Flags">Null, když server odpověděl obyčejným RFB.</param>
/// <param name="AcceptedMessages">Jeden bit na každý typ zprávy, který Mac přijímá; v obyčejném RFB null.</param>
public sealed record ServerInit(
    ushort FramebufferWidth, ushort FramebufferHeight, PixelFormat PixelFormat, string Name, ServerFlags? Flags, MessageBitmap? AcceptedMessages)
{
    private const int MaximumNameLength = 4096;
    private const int ExtendedHeaderLength = 22;

    public bool Accepts(byte messageType) => AcceptedMessages?.Contains(messageType) == true;

    public static ServerInit Parse(ref WireReader reader, bool extended)
    {
        var width = reader.U16();
        var height = reader.U16();
        var format = PixelFormat.Parse(ref reader);
        var length = reader.Length32(MaximumNameLength, "jméno v ServerInit");
        var field = reader.Sub(length);
        ServerFlags? flags = null;
        MessageBitmap? accepted = null;
        // V rozšířené podobě je v „jméně“ nulové slovo, příznaky a bitová mapa, teprve pak jméno.
        if (extended && length >= ExtendedHeaderLength)
        {
            var probe = field;
            if (probe.U16() == 0)
            {
                flags = (ServerFlags)probe.U32();
                accepted = new(probe.Take(16));
                field = probe;
            }
        }
        return new(width, height, format, Encoding.UTF8.GetString(field.Span(field.Remaining)), flags, accepted);
    }
}

/// <summary>Množina typů zpráv: na každý jeden bit, v bajtu od nejvyššího.</summary>
public sealed class MessageBitmap(byte[] bytes)
{
    public bool Contains(byte type) => type / 8 < bytes.Length && (bytes[type / 8] & (0x80 >> (type % 8))) != 0;
}
