// Copyright © 2026 Turing Software, LLC
// SPDX-License-Identifier: Apache-2.0
// Převedeno do C# z Marionette v1.0.2 (RemoteDesktopInteraction/ViewportModel.swift a ViewGeometry.swift), upraveno pro RemoteApps.

using Rfb.Core.Desktop;

namespace RemoteApps.Kit;

/// <summary>Místo v okně, v bodech WPF (1/96 palce), počátek vlevo nahoře.</summary>
public readonly record struct ViewPoint(double X, double Y);

public readonly record struct ViewVector(double X, double Y);

public readonly record struct ViewSize(double Width, double Height)
{
    public bool IsEmpty => !(double.IsFinite(Width) && double.IsFinite(Height) && Width > 0 && Height > 0);
}

public readonly record struct ViewRect(double X, double Y, double Width, double Height)
{
    public double MaxX => X + Width;
    public double MaxY => Y + Height;
}

public enum ZoomMode
{
    /// <summary>Celý obraz v okně; přizpůsobí se každé změně velikosti okna nebo displeje.</summary>
    Fit,
    /// <summary>Jeden vzdálený pixel na jeden pixel monitoru.</summary>
    ActualSize,
    /// <summary>Co si uživatel nastavil.</summary>
    Free,
}

/// <summary>
/// Kde v okně leží vzdálený obraz a jak se převádějí souřadnice. Menší obraz je uprostřed, větší jde posouvat,
/// dokud se jeho okraj nedotkne okraje okna.
/// </summary>
public sealed class Viewport
{
    /// <summary>Půl setiny bodu: pod viditelností, nad šumem výpočtu.</summary>
    private const double Tolerance = 0.005;

    private ViewSize _viewSize;
    private PixelSize _contentSize;
    private double _deviceScale = 1;
    private bool _enlarges = true;

    /// <summary>Velikost okna v bodech.</summary>
    public ViewSize ViewSize
    {
        get => _viewSize;
        set => Update(value, _contentSize, _deviceScale);
    }

    /// <summary>Velikost obrazu (<see cref="DesktopLayout.Size"/>).</summary>
    public PixelSize ContentSize
    {
        get => _contentSize;
        set => Update(_viewSize, value, _deviceScale);
    }

    /// <summary>Pixelů monitoru na bod (`DpiScale.DpiScaleX`, při 150 % je to 1,5).</summary>
    public double DeviceScale
    {
        get => _deviceScale;
        set => Update(_viewSize, _contentSize, value);
    }

    /// <summary>False: přizpůsobení obraz jen zmenšuje. Pro plochu, která se sama řídí oknem: než se mu přizpůsobí, zůstane
    /// ostrá a uprostřed.</summary>
    public bool Enlarges
    {
        get => _enlarges;
        set
        {
            _enlarges = value;
            SetMode(Mode);
        }
    }

    public ZoomMode Mode { get; private set; }
    /// <summary>Bodů okna na vzdálený pixel. Vždy konečné a kladné.</summary>
    public double Scale { get; private set; } = 1;
    /// <summary>Kde v okně leží pixel (0, 0).</summary>
    public ViewPoint Origin { get; private set; }

    private double Width => Math.Max(_contentSize.Width, 0);
    private double Height => Math.Max(_contentSize.Height, 0);
    private ViewSize Available => _viewSize.IsEmpty ? default : _viewSize;

    /// <summary>Kam do okna patří celý obraz.</summary>
    public ViewRect ContentFrame => new(Origin.X, Origin.Y, Width * Scale, Height * Scale);

    /// <summary><see cref="ContentFrame"/> pro kreslení: v měřítku 1:1 zarovnaný na pixely monitoru, aby se
    /// obraz nerozmazal.</summary>
    public ViewRect DrawFrame => Math.Abs(Magnification - 1) > 1e-9 ? ContentFrame : ContentFrame with
    {
        X = Math.Round(Origin.X / ActualSizeScale) * ActualSizeScale,
        Y = Math.Round(Origin.Y / ActualSizeScale) * ActualSizeScale,
    };

    public double FitScale => _contentSize.IsEmpty || _viewSize.IsEmpty ? 1
        : Usable(Math.Min(Math.Min(_viewSize.Width / Width, _viewSize.Height / Height), _enlarges ? double.PositiveInfinity : ActualSizeScale));
    private double FillScale => _contentSize.IsEmpty || _viewSize.IsEmpty ? 1 : Usable(Math.Max(_viewSize.Width / Width, _viewSize.Height / Height));
    public double ActualSizeScale => double.IsFinite(_deviceScale) && _deviceScale > 0 ? 1 / _deviceScale : 1;
    public double MinimumScale => Math.Min(FitScale, ActualSizeScale);
    /// <summary>Čtyři pixely monitoru na vzdálený pixel, ale nikdy míň než vyplnění okna nebo čtyřnásobek přizpůsobení.</summary>
    public double MaximumScale => Math.Max(FillScale, Math.Max(FitScale * 4, ActualSizeScale * 4));
    /// <summary>Pixelů monitoru na vzdálený pixel; 1 je přesně 1:1.</summary>
    public double Magnification => Scale / ActualSizeScale;

    /// <summary>Obraz přesahuje okno, takže ho jde posouvat.</summary>
    public bool IsPannable => Width * Scale > Available.Width + Tolerance || Height * Scale > Available.Height + Tolerance;

    /// <summary>Vzdálený pixel pod místem v okně. Mimo obraz vrací nejbližší pixel na okraji, takže výsledek je
    /// vždy platná poloha ukazatele.</summary>
    public PixelPoint ToPicture(ViewPoint point)
    {
        var raw = ToPictureUnclamped(point);
        return new(Clamp(raw.X, Width), Clamp(raw.Y, Height));

        static double Clamp(double value, double extent) => double.IsNaN(value) ? 0 : Math.Clamp(value, 0, Math.Max(0, extent - 1));
    }

    /// <summary>Totéž pro ukazatel myši. Bere střed pixelu monitoru, ne jeho roh: ve zmenšeném obrazu by se jinak
    /// nedalo dojet na poslední řádek a sloupec, kde má Mac Dock a aktivní rohy.</summary>
    public PixelPoint ToPointer(ViewPoint point) => ToPicture(new(point.X + ActualSizeScale / 2, point.Y + ActualSizeScale / 2));

    /// <summary>Totéž bez omezení na obraz; hodí se poznat, že ukazatel je vedle něj.</summary>
    public PixelPoint ToPictureUnclamped(ViewPoint point) => new((point.X - DrawFrame.X) / Scale, (point.Y - DrawFrame.Y) / Scale);

    public ViewPoint ToView(PixelPoint point) => new(DrawFrame.X + point.X * Scale, DrawFrame.Y + point.Y * Scale);

    /// <summary>Které pixely obrazu jsou v okně vidět, i částečně.</summary>
    public PixelRect VisiblePixels
    {
        get
        {
            if (_contentSize.IsEmpty || _viewSize.IsEmpty) return default;
            var first = ToPictureUnclamped(default);
            var last = ToPictureUnclamped(new(_viewSize.Width, _viewSize.Height));
            int left = (int)Math.Clamp(Math.Floor(first.X), 0, Width), top = (int)Math.Clamp(Math.Floor(first.Y), 0, Height);
            int right = (int)Math.Clamp(Math.Ceiling(last.X), 0, Width), bottom = (int)Math.Clamp(Math.Ceiling(last.Y), 0, Height);
            return new(left, top, right - left, bottom - top);
        }
    }

    /// <summary>Posun pro posuvníky: kolik bodů obrazu je schovaných vlevo a nahoře.</summary>
    public ViewVector ScrollOffset => new(Math.Max(0, -Origin.X), Math.Max(0, -Origin.Y));

    /// <summary>Největší <see cref="ScrollOffset"/>; nula v ose, kde se obraz vejde.</summary>
    public ViewVector ScrollRange => new(Overflow(Width * Scale, Available.Width), Overflow(Height * Scale, Available.Height));

    public void ScrollTo(ViewVector offset) => Pan(new(-offset.X - Origin.X, -offset.Y - Origin.Y));

    public void SetMode(ZoomMode mode)
    {
        Mode = mode;
        switch (mode)
        {
            case ZoomMode.Fit: Scale = FitScale; break;
            case ZoomMode.ActualSize: Rescale(ActualSizeScale, new(Available.Width / 2, Available.Height / 2)); break;
            case ZoomMode.Free: Scale = ClampedScale(Scale); break;
        }
        Origin = ClampedOrigin(Origin);
    }

    /// <summary>Vynásobí zvětšení; pixel pod <paramref name="anchor"/> zůstane na místě, pokud to okraje obrazu dovolí.</summary>
    public void Zoom(double factor, ViewPoint anchor)
    {
        if (double.IsFinite(factor) && factor > 0) SetScale(Scale * factor, anchor);
    }

    public void SetScale(double scale, ViewPoint anchor)
    {
        if (!double.IsFinite(scale) || scale <= 0) return;
        Mode = ZoomMode.Free;
        Rescale(ClampedScale(scale), anchor);
        Origin = ClampedOrigin(Origin);
    }

    /// <summary>Konec přibližování: měřítko pár procent od přizpůsobení se na něj přichytí.</summary>
    public void Settle()
    {
        if (Mode == ZoomMode.Free && Math.Abs(Scale - FitScale) <= FitScale * 0.03) SetMode(ZoomMode.Fit);
    }

    /// <summary>Posune obraz a vrátí, o kolik to opravdu šlo.</summary>
    public ViewVector Pan(ViewVector delta)
    {
        if (!double.IsFinite(delta.X) || !double.IsFinite(delta.Y)) return default;
        var target = ClampedOrigin(new(Origin.X + delta.X, Origin.Y + delta.Y));
        var applied = new ViewVector(target.X - Origin.X, target.Y - Origin.Y);
        Origin = target;
        return applied;
    }

    /// <summary>Posune obraz co nejméně, aby byl pixel vidět aspoň <paramref name="margin"/> bodů od okraje okna.</summary>
    public ViewVector Reveal(PixelPoint point, double margin = 24)
    {
        var position = ToView(point);
        return Pan(new(Axis(position.X, Available.Width, margin), Axis(position.Y, Available.Height, margin)));

        static double Axis(double position, double extent, double margin)
        {
            var inset = Math.Min(Math.Max(margin, 0), extent / 2);
            return position < inset ? inset - position : position > extent - inset ? extent - inset - position : 0;
        }
    }

    /// <summary>Jak rychle (body za sekundu) se má obraz posouvat, když je ukazatel u okraje okna. Nenulové jen
    /// směrem, kde je ještě co ukázat.</summary>
    public ViewVector EdgePanVelocity(ViewPoint pointer, double edgeWidth = 44, double maximumSpeed = 900)
    {
        if (edgeWidth <= 0 || maximumSpeed <= 0) return default;
        return new(Axis(pointer.X, Available.Width, Origin.X, Width * Scale), Axis(pointer.Y, Available.Height, Origin.Y, Height * Scale));

        double Axis(double position, double room, double origin, double extent)
        {
            if (!double.IsFinite(position) || extent <= room + Tolerance) return 0;
            var nearLower = Math.Clamp((edgeWidth - position) / edgeWidth, 0, 1);
            var nearUpper = Math.Clamp((position - (room - edgeWidth)) / edgeWidth, 0, 1);
            if (nearLower >= nearUpper) return nearLower > 0 && origin < -Tolerance ? maximumSpeed * nearLower : 0;
            return origin > room - extent + Tolerance ? -maximumSpeed * nearUpper : 0;
        }
    }

    /// <summary>Jeden krok posouvání za ukazatelem u okraje; volat s každým snímkem. True, když se obraz posunul
    /// a ukazatel tedy míří na jiný pixel.</summary>
    public bool EdgePan(ViewPoint pointer, TimeSpan elapsed)
    {
        // Po zaseknutém snímku se nesmí skočit přes půl obrazu.
        var seconds = Math.Clamp(elapsed.TotalSeconds, 0, 0.1);
        var velocity = EdgePanVelocity(pointer);
        return Pan(new(velocity.X * seconds, velocity.Y * seconds)) != default;
    }

    private static double Usable(double scale) => double.IsFinite(scale) && scale > 0 ? scale : 1;
    private static double Overflow(double extent, double room) => extent > room + Tolerance ? extent - room : 0;
    private double ClampedScale(double value) => Usable(Math.Min(Math.Max(value, MinimumScale), MaximumScale));

    private void Rescale(double scale, ViewPoint anchor)
    {
        var pixel = ToPictureUnclamped(anchor);
        Scale = scale;
        Origin = new(anchor.X - pixel.X * scale, anchor.Y - pixel.Y * scale);
    }

    private ViewPoint ClampedOrigin(ViewPoint proposed)
    {
        return new(Axis(proposed.X, Available.Width, Width * Scale), Axis(proposed.Y, Available.Height, Height * Scale));

        static double Axis(double value, double room, double extent) =>
            extent <= room + Tolerance ? (room - extent) / 2 : Math.Min(0, Math.Max(room - extent, value));
    }

    private void Update(ViewSize viewSize, PixelSize contentSize, double deviceScale)
    {
        if (viewSize.Equals(_viewSize) && contentSize == _contentSize && deviceScale.Equals(_deviceScale)) return;
        // Která část obrazu byla uprostřed okna; po změně velikosti tam zůstane.
        double oldWidth = Width * Scale, oldHeight = Height * Scale;
        var anchorX = oldWidth > 0 ? (Available.Width / 2 - Origin.X) / oldWidth : 0.5;
        var anchorY = oldHeight > 0 ? (Available.Height / 2 - Origin.Y) / oldHeight : 0.5;
        var recentres = !viewSize.Equals(_viewSize) || contentSize != _contentSize;
        var oldFit = FitScale;
        var keepsRelativeZoom = contentSize != _contentSize && !_contentSize.IsEmpty;

        (_viewSize, _contentSize, _deviceScale) = (viewSize, contentSize, deviceScale);
        Scale = Mode switch
        {
            ZoomMode.Fit => FitScale,
            ZoomMode.ActualSize => ActualSizeScale,
            // Displej s novým rozlišením drží zvětšení vůči přizpůsobení, ne v pixelech.
            _ => ClampedScale(keepsRelativeZoom ? Scale / oldFit * FitScale : Scale),
        };
        if (recentres) Origin = new(Available.Width / 2 - anchorX * Width * Scale, Available.Height / 2 - anchorY * Height * Scale);
        Origin = ClampedOrigin(Origin);
    }
}
