// Copyright © 2026 Turing Software, LLC
// SPDX-License-Identifier: Apache-2.0
// Převedeno do C# z Marionette v1.0.2 (ARDProtocol/CursorCache.swift), upraveno pro RemoteApps.

using Rfb.Core.Desktop;
using Rfb.Core.Pixels;

namespace Rfb.Core.Protocol;

/// <summary>Tvary kurzoru: každý přijde s pixely jen jednou a pak se vybírá číslem. Pod stejným číslem může Mac
/// později poslat jiný tvar.</summary>
public sealed class CursorCache
{
    private const int MaximumEdge = 256;
    private const int MaximumShapes = 256;
    /// <summary>Prázdný tvar se zabalí asi do kilobajtu; bez stropu by pár set kilobajtů od Macu zabralo 256 MB.</summary>
    private const int ByteBudget = 16 << 20;

    private readonly Dictionary<uint, CursorImage> _shapes = [];
    /// <summary>Nejdéle nepoužitý první.</summary>
    private readonly List<uint> _order = [];
    private int _storedBytes;

    /// <summary>Zpracuje obdélník s kurzorem: pozice v hlavičce je aktivní bod, velikost je velikost tvaru.</summary>
    /// <param name="deflated">Prázdné znamená výběr dříve uloženého tvaru.</param>
    /// <returns>Null, když tvar není uložený nebo ho nejde přečíst; kurzor si pak nechá, co má.</returns>
    public CursorImage? Apply(uint cacheId, RectangleHeader header, ReadOnlySpan<byte> deflated)
    {
        if (deflated.IsEmpty)
        {
            if (!_shapes.TryGetValue(cacheId, out var known)) return null;
            Touch(cacheId);
            return known;
        }
        if (header.Width is 0 or > MaximumEdge || header.Height is 0 or > MaximumEdge) return null;
        var pixels = header.Width * header.Height;
        byte[] raw;
        try
        {
            raw = InflateStream.InflateWhole(deflated, pixels * 5);
        }
        catch (CompressionException)
        {
            return null;
        }
        if (raw.Length != pixels * 5) return null;

        // Za pixely BGRX je zvlášť rovina průhlednosti; čtvrtý bajt pixelu průhlednost není.
        var output = new byte[pixels * 4];
        for (var index = 0; index < pixels; index++)
        {
            int alpha = raw[pixels * 4 + index];
            for (var channel = index * 4; channel < index * 4 + 3; channel++) output[channel] = (byte)((raw[channel] * alpha + 127) / 255);
            output[index * 4 + 3] = (byte)alpha;
        }
        var image = new CursorImage(header.Width, header.Height, header.X, header.Y, output);
        if (_shapes.TryGetValue(cacheId, out var replaced)) _storedBytes -= replaced.Pixels.Length;
        _shapes[cacheId] = image;
        _storedBytes += output.Length;
        Touch(cacheId);
        while ((_order.Count > MaximumShapes || _storedBytes > ByteBudget) && _order.Count > 1)
        {
            if (_shapes.Remove(_order[0], out var evicted)) _storedBytes -= evicted.Pixels.Length;
            _order.RemoveAt(0);
        }
        return image;
    }

    private void Touch(uint cacheId)
    {
        _order.Remove(cacheId);
        _order.Add(cacheId);
    }
}
