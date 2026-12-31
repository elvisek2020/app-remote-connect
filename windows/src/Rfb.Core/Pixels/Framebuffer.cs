// Copyright © 2026 Turing Software, LLC
// SPDX-License-Identifier: Apache-2.0
// Převedeno do C# z Marionette v1.0.2 (AppleScreenSharing/Framebuffer.swift), upraveno pro RemoteApps.

using System.Runtime.InteropServices;
using Rfb.Core.Desktop;
using Rfb.Core.Wire;

namespace Rfb.Core.Pixels;

/// <summary>Obraz Macu skládaný z obdélníků, čtyři bajty na pixel v pořadí B, G, R, X. Není pro souběžné použití.</summary>
public sealed class Framebuffer : IDisposable
{
    /// <summary>Víc bajtů obrazu nedržíme; velikost píše protistrana a pole zpráv dovolují 65 535 × 65 535.</summary>
    public const int ByteBudget = AdaptiveTileDecoder.MaximumPixels * 4;

    private uint[] _pixels;
    private readonly InflateStream _zlib = new();
    /// <summary>Adaptivní dlaždice se kódují proti obrazu, který tu už je, proto dekodér kreslí rovnou do něj.</summary>
    private readonly AdaptiveTileDecoder _adaptive = new();
    /// <summary>Záznamy dlaždic zaberou asi třetinu velikosti pixelů, vznikají proto až s prvním adaptivním obdélníkem.</summary>
    private bool _isAdaptiveSized;

    public Framebuffer(PixelSize size)
    {
        _pixels = Allocate(size);
        Size = size;
    }

    public PixelSize Size { get; private set; }
    public int Stride => Size.Width * 4;
    public ReadOnlySpan<byte> Pixels => MemoryMarshal.AsBytes(_pixels.AsSpan());

    public static bool Fits(PixelSize size) => size is { Width: >= 0, Height: >= 0 } && (long)size.Width * size.Height <= ByteBudget / 4;

    private static uint[] Allocate(PixelSize size) =>
        Fits(size) ? new uint[size.Width * size.Height] : throw new MalformedException($"obraz {size.Width} × {size.Height} je příliš velký");

    /// <summary>Nahradí obraz černým v nové velikosti. Proud zlib patří spojení, ne obrazu, takže si historii nechá.</summary>
    public void Resize(PixelSize size)
    {
        if (size == Size) return;
        _pixels = Allocate(size);
        Size = size;
        if (_isAdaptiveSized) _adaptive.Resize(size.Width, size.Height);
    }

    /// <summary>Zapíše nekomprimované pixely.</summary>
    public void WriteRaw(ReadOnlySpan<byte> pixels, PixelRect rect)
    {
        EnsureInside(rect);
        if (pixels.Length != rect.Area * 4) throw new MalformedException($"obdélník má {pixels.Length} B místo {rect.Area * 4} B");
        if (rect.IsEmpty) return;
        var target = Target(rect);
        var rowBytes = rect.Width * 4;
        for (var row = 0; row < rect.Height; row++) pixels.Slice(row * rowBytes, rowBytes).CopyTo(target[(row * Stride)..]);
    }

    /// <summary>Zapíše další kus proudu zlib.</summary>
    /// <remarks>Obdélník, který se nevejde, se odmítne ještě před rozbalením. Další kusy na tenhle navazují, takže proud dál
    /// nepokračuje, ale nesmyslný obdélník stejně ukončí relaci. Po chybě v obrazu zůstane, co se stihlo rozbalit.</remarks>
    public void WriteZlib(ReadOnlySpan<byte> chunk, PixelRect rect)
    {
        EnsureInside(rect);
        if (rect.IsEmpty) _zlib.InflateInto(chunk, []);
        else _zlib.InflateRows(chunk, Target(rect), rect.Width * 4, rect.Height, Stride);
    }

    /// <summary>Zapíše obdélník adaptivních dlaždic (kódování 0x3f3). Vrací, zda kreslil; tabulky v prázdném obdélníku nekreslí.</summary>
    /// <remarks>Po chybě v obrazu zůstane, co se stihlo nakreslit, a představa Macu o dlaždicích už nesedí:
    /// relace má přejít na plnou kvalitu.</remarks>
    public bool WriteAdaptive(ReadOnlySpan<byte> body, PixelRect rect)
    {
        if (!_isAdaptiveSized)
        {
            _adaptive.Resize(Size.Width, Size.Height);
            _isAdaptiveSized = true;
        }
        return _adaptive.Decode(body, rect.X, rect.Y, rect.Width, rect.Height, _pixels);
    }

    /// <summary>Předá aktuální pixely; souběh se zápisem hlídá volající.</summary>
    public void Read(PictureReader reader) => reader(Pixels, Stride, Size);

    public void Dispose() => _zlib.Dispose();

    private Span<byte> Target(PixelRect rect) => MemoryMarshal.AsBytes(_pixels.AsSpan())[(rect.Y * Stride + rect.X * 4)..];

    private void EnsureInside(PixelRect rect)
    {
        // Porovnává se odčítáním: součet z drátu by mohl přetéct.
        if (rect.X < 0 || rect.Y < 0 || rect.Width < 0 || rect.Height < 0 || rect.Width > Size.Width - rect.X || rect.Height > Size.Height - rect.Y)
            throw new MalformedException($"obdélník {rect.Width} × {rect.Height} na {rect.X}, {rect.Y} leží mimo obraz {Size.Width} × {Size.Height}");
    }
}
