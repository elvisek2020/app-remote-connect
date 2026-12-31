// Copyright © 2026 Turing Software, LLC
// SPDX-License-Identifier: Apache-2.0
// Převedeno do C# z Marionette v1.0.2 (RemoteDesktopCore/Geometry.swift), upraveno pro RemoteApps.

namespace Rfb.Core.Desktop;

public readonly record struct PixelSize(int Width, int Height)
{
    public bool IsEmpty => Width <= 0 || Height <= 0;
}

/// <summary>Bod ve vzdálených pixelech. Necelý, aby se při zmenšeném obrazu neztrácela přesnost.</summary>
public readonly record struct PixelPoint(double X, double Y);

public readonly record struct PixelRect(int X, int Y, int Width, int Height)
{
    public PixelRect(PixelSize size) : this(0, 0, size.Width, size.Height) { }

    public PixelSize Size => new(Width, Height);
    public int MaxX => X + Width;
    public int MaxY => Y + Height;
    public bool IsEmpty => Width <= 0 || Height <= 0;
    public long Area => IsEmpty ? 0 : (long)Width * Height;

    public bool Contains(PixelPoint point) => point.X >= X && point.X < MaxX && point.Y >= Y && point.Y < MaxY;
    public bool Contains(PixelRect other) => other.IsEmpty || (other.X >= X && other.Y >= Y && other.MaxX <= MaxX && other.MaxY <= MaxY);

    public PixelRect Intersection(PixelRect other)
    {
        int left = Math.Max(X, other.X), top = Math.Max(Y, other.Y), right = Math.Min(MaxX, other.MaxX), bottom = Math.Min(MaxY, other.MaxY);
        return right > left && bottom > top ? new(left, top, right - left, bottom - top) : new(left, top, 0, 0);
    }

    public PixelRect Union(PixelRect other)
    {
        if (IsEmpty) return other;
        if (other.IsEmpty) return this;
        int left = Math.Min(X, other.X), top = Math.Min(Y, other.Y);
        return new(left, top, Math.Max(MaxX, other.MaxX) - left, Math.Max(MaxY, other.MaxY) - top);
    }
}

/// <summary>Co se v obrazu změnilo: krátký seznam obdélníků, při přerůstání nahrazený jejich obalem.</summary>
public sealed class DamageRegion
{
    public const int MaximumRectangles = 16;
    private readonly List<PixelRect> _rectangles = [];

    public DamageRegion() { }
    public DamageRegion(IEnumerable<PixelRect> rectangles) { foreach (var rectangle in rectangles) Add(rectangle); }

    public IReadOnlyList<PixelRect> Rectangles => _rectangles;
    public bool IsEmpty => _rectangles.Count == 0;
    public PixelRect Bounds => _rectangles.Aggregate(default(PixelRect), (all, next) => all.Union(next));

    public void Add(PixelRect rectangle)
    {
        if (rectangle.IsEmpty || _rectangles.Exists(known => known.Contains(rectangle))) return;
        _rectangles.RemoveAll(rectangle.Contains);
        _rectangles.Add(rectangle);
        if (_rectangles.Count <= MaximumRectangles) return;
        var bounds = Bounds;
        _rectangles.Clear();
        _rectangles.Add(bounds);
    }

    public void Add(DamageRegion other) { foreach (var rectangle in other._rectangles) Add(rectangle); }
    public void Clear() => _rectangles.Clear();
    public DamageRegion Clipped(PixelRect bounds) => new(_rectangles.Select(rectangle => rectangle.Intersection(bounds)));
}
