// Copyright © 2026 Turing Software, LLC
// SPDX-License-Identifier: Apache-2.0
// Převedeno do C# z Marionette v1.0.2 (RemoteDesktopInteractionTests/ViewportModelTests.swift), upraveno pro RemoteApps.

using Rfb.Core.Desktop;

namespace RemoteApps.Kit.Tests;

public class ViewportTests
{
    private static readonly PixelSize Content = new(800, 600);

    private static Viewport Make(double width, double height, double deviceScale = 2) =>
        new() { ViewSize = new(width, height), ContentSize = Content, DeviceScale = deviceScale };

    private static void Near(double expected, double actual) => Assert.Equal(expected, actual, 1e-6);

    [Fact]
    public void FitFillsTheLimitingAxisAndCentresTheOther()
    {
        var exact = Make(400, 300);
        Assert.Equal(ZoomMode.Fit, exact.Mode);
        Assert.Equal(0.5, exact.Scale);
        Assert.Equal(new(0, 0, 400, 300), exact.ContentFrame);
        Assert.False(exact.IsPannable);
        Assert.Equal(new(0, 50, 400, 300), Make(400, 400).ContentFrame);
        Assert.Equal(new(300, 0, 400, 300), Make(1000, 300).ContentFrame);
    }

    [Fact]
    public void ActualSizeMapsOneRemotePixelToOneDevicePixel()
    {
        var model = Make(400, 300, 3);
        model.SetMode(ZoomMode.ActualSize);
        Near(1.0 / 3, model.Scale);
        Near(1, model.Magnification);
        Near(200, model.ContentFrame.X + model.ContentFrame.Width / 2);

        var dense = Make(400, 300, 1);
        dense.SetMode(ZoomMode.ActualSize);
        Assert.Equal(1, dense.Scale);
        Assert.True(dense.IsPannable);
        Assert.Equal(new(400, 300), dense.ToPicture(new(200, 150)));
    }

    [Fact]
    public void ActualSizeIsDrawnOnWholeDevicePixels()
    {
        var model = new Viewport { ViewSize = new(1000.4, 700.3), ContentSize = new(801, 601), DeviceScale = 1.5 };
        model.SetMode(ZoomMode.ActualSize);
        foreach (var edge in new[] { model.DrawFrame.X, model.DrawFrame.Y, model.DrawFrame.MaxX, model.DrawFrame.MaxY })
            Near(Math.Round(edge * 1.5), edge * 1.5);
        Assert.True(Math.Abs(model.DrawFrame.X - model.ContentFrame.X) <= 0.5 / 1.5 + 1e-9);
        model.SetMode(ZoomMode.Fit);
        Assert.Equal(model.ContentFrame, model.DrawFrame);
    }

    [Fact]
    public void ADesktopThatFollowsTheWindowIsNeverEnlarged()
    {
        // Lichá šířka okna, plocha smí mít jen sudou.
        var model = new Viewport { Enlarges = false, DeviceScale = 1.5, ViewSize = new(1281 / 1.5, 800 / 1.5), ContentSize = new(1280, 800) };
        Assert.Equal(ZoomMode.Fit, model.Mode);
        Near(1, model.Magnification);
        Near(Math.Round(model.DrawFrame.X * 1.5), model.DrawFrame.X * 1.5);
        Assert.Equal(new(0, 0), model.ToPicture(new(model.DrawFrame.X, model.DrawFrame.Y)));

        // Zvětšené okno plochu do jejího přizpůsobení jen vystředí, zmenšené ji zmenší celou.
        model.ViewSize = new(1600 / 1.5, 1000 / 1.5);
        Near(1, model.Magnification);
        Near(160 / 1.5, model.DrawFrame.X);
        model.ViewSize = new(640 / 1.5, 800 / 1.5);
        Near(0.5, model.Magnification);
        model.ViewSize = new(1600 / 1.5, 1000 / 1.5);
        model.Enlarges = true;
        Near(1.25, model.Magnification);
    }

    /// <summary>Roh plochy patří Docku a aktivním rohům, takže na něj ukazatel musí dojet v každém měřítku.</summary>
    [Theory]
    [InlineData(5120, 2880, 1920, 1080, 1)]
    [InlineData(3024, 1964, 1280, 752, 1)]
    [InlineData(5120, 2880, 1280, 720, 1.5)]
    public void ThePointerReachesTheLastPoint(int width, int height, double viewWidth, double viewHeight, double deviceScale)
    {
        var viewport = new Viewport { ViewSize = new(viewWidth, viewHeight), ContentSize = new(width, height), DeviceScale = deviceScale };
        var frame = viewport.ContentFrame;
        var last = viewport.ToPointer(new(frame.X + frame.Width - 1 / deviceScale, frame.Y + frame.Height - 1 / deviceScale));
        Assert.Equal(((width - 1) / 2, (height - 1) / 2), ((int)last.X / 2, (int)last.Y / 2));
    }

    [Theory]
    [InlineData(1281, 1)]
    [InlineData(1280, 1)]
    [InlineData(1281, 1.25)]
    [InlineData(1283, 1.5)]
    public void AtActualSizeThePointerHitsThePixelItIsOver(double viewWidth, double deviceScale)
    {
        var viewport = new Viewport { ViewSize = new(viewWidth, 801), ContentSize = new(700, 500), DeviceScale = deviceScale };
        viewport.SetMode(ZoomMode.ActualSize);
        for (var pixel = 0; pixel < 700; pixel++)
        {
            var monitor = new ViewPoint(viewport.DrawFrame.X + pixel / deviceScale, viewport.DrawFrame.Y + 10 / deviceScale);
            Assert.Equal((pixel, 10), ((int)viewport.ToPointer(monitor).X, (int)viewport.ToPointer(monitor).Y));
        }
    }

    [Fact]
    public void ScaleLimits()
    {
        var model = Make(400, 300);
        Assert.Equal((0.5, 0.5, 2.0), (model.ActualSizeScale, model.MinimumScale, model.MaximumScale));
        model.Zoom(0.01, new(200, 150));
        Assert.Equal(0.5, model.Scale);
        model.Zoom(1000, new(200, 150));
        Assert.Equal(2, model.Scale);
        var small = Make(1600, 1200);
        Assert.Equal((2.0, 0.5, 8.0), (small.FitScale, small.MinimumScale, small.MaximumScale));
    }

    [Fact]
    public void ChangingInputsReappliesTheMode()
    {
        var model = Make(400, 300);
        model.ViewSize = new(200, 300);
        Assert.Equal(new(0, 75, 200, 150), model.ContentFrame);
        model.ContentSize = new(400, 600);
        Assert.Equal(new(0, 0, 200, 300), model.ContentFrame);
        model.SetMode(ZoomMode.ActualSize);
        model.DeviceScale = 4;
        Assert.Equal(0.25, model.Scale);
    }

    [Fact]
    public void MapsBothWaysAndNeverOutsideThePicture()
    {
        var model = Make(400, 400);
        Assert.Equal(new(0, 0), model.ToPicture(new(0, 50)));
        Assert.Equal(new(200, 200), model.ToPicture(new(100, 150)));
        Assert.Equal(new(400, 350), model.ToView(new(800, 600)));
        Assert.Equal(new(0, 0), model.ToPicture(new(-20, 10)));
        Assert.Equal(new(799, 599), model.ToPicture(new(900, 399)));
        Assert.Equal(new(-40, -80), model.ToPictureUnclamped(new(-20, 10)));
        Assert.Equal(new(0, 0), model.ToPicture(new(double.NaN, double.NaN)));
    }

    [Fact]
    public void RoundTripsInEveryMode()
    {
        var random = new Random(42);
        foreach (var mode in Enum.GetValues<ZoomMode>())
        {
            var model = Make(393, 852, 1.75);
            model.SetMode(mode);
            if (mode == ZoomMode.Free)
            {
                model.Zoom(1.7, new(120, 400));
                model.Pan(new(-33, 12));
            }
            for (var i = 0; i < 200; i++)
            {
                var pixel = new PixelPoint(random.NextDouble() * 799, random.NextDouble() * 599);
                var again = model.ToPicture(model.ToView(pixel));
                Assert.Equal(pixel.X, again.X, 1e-9);
                Assert.Equal(pixel.Y, again.Y, 1e-9);
            }
        }
    }

    [Fact]
    public void ZoomKeepsThePixelUnderTheAnchor()
    {
        var model = Make(400, 300);
        var anchor = new ViewPoint(100, 80);
        var before = model.ToPicture(anchor);
        foreach (var factor in new[] { 2, 1.3, 1.1, 0.8 })
        {
            model.Zoom(factor, anchor);
            Assert.Equal(ZoomMode.Free, model.Mode);
            Near(before.X, model.ToPicture(anchor).X);
            Near(before.Y, model.ToPicture(anchor).Y);
        }
    }

    [Fact]
    public void ZoomingOutNeverExposesMoreThanClampingAllows()
    {
        var model = Make(400, 300);
        model.Zoom(2, new(400, 300));
        Assert.Equal((400, 300), (model.ContentFrame.MaxX, model.ContentFrame.MaxY));
        model.Zoom(0.5, default);
        Assert.Equal(new(0, 0, 400, 300), model.ContentFrame);
    }

    [Fact]
    public void PanReportsWhatWasApplied()
    {
        Assert.Equal(default, Make(400, 300).Pan(new(50, 50)));
        var zoomed = Make(400, 300);
        zoomed.SetScale(1, new(200, 150));
        Assert.Equal(new(-200, -150), zoomed.Origin);
        Assert.Equal(new(30, -20), zoomed.Pan(new(30, -20)));
        Assert.Equal(new(170, 0), zoomed.Pan(new(500, 0)));
        Assert.Equal(default, zoomed.Pan(new(double.NaN, 0)));
    }

    [Fact]
    public void ScrollbarsMatchTheOrigin()
    {
        var model = Make(400, 300);
        Assert.Equal((default, default), (model.ScrollOffset, model.ScrollRange));
        model.SetScale(1, new(200, 150));
        Assert.Equal((new(200, 150), new(400, 300)), (model.ScrollOffset, model.ScrollRange));
        model.ScrollTo(new(10, 9999));
        Assert.Equal(new(10, 300), model.ScrollOffset);
        model.ViewSize = new(2000, 300);
        Assert.Equal(0, model.ScrollRange.X);
        Assert.Equal(0, model.ScrollOffset.X);
    }

    [Fact]
    public void VisiblePixelsCoverTheWindowAndNothingElse()
    {
        var model = Make(400, 400);
        Assert.Equal(new(0, 0, 800, 600), model.VisiblePixels);
        model.SetScale(1.5, default);
        model.Pan(new(-100, -100));
        var visible = model.VisiblePixels;
        Assert.Equal(new(66, 66, 268, 268), visible);
        Assert.True(new PixelRect(Content).Contains(visible));
        Assert.True(new Viewport().VisiblePixels.IsEmpty);
    }

    [Fact]
    public void SetScaleIgnoresNonsense()
    {
        var model = Make(400, 300);
        foreach (var scale in new[] { double.NaN, 0, -3, double.PositiveInfinity })
        {
            model.SetScale(scale, default);
            model.Zoom(scale, default);
        }
        Assert.Equal((ZoomMode.Fit, 0.5), (model.Mode, model.Scale));
    }

    [Fact]
    public void SettleSnapsNearFitOnly()
    {
        var near = Make(400, 300);
        near.SetScale(0.512, new(10, 10));
        near.Settle();
        Assert.Equal((ZoomMode.Fit, 0.5), (near.Mode, near.Scale));
        var far = Make(400, 300);
        far.SetScale(0.6, new(10, 10));
        far.Settle();
        Assert.Equal((ZoomMode.Free, 0.6), (far.Mode, far.Scale));
    }

    [Fact]
    public void RevealPansAsLittleAsNeeded()
    {
        var model = Make(400, 300);
        model.SetScale(1, default);
        Assert.Equal(default, model.Reveal(new(200, 150)));
        model.Reveal(new(700, 500));
        Assert.Equal(new(376, 276), model.ToView(new(700, 500)));
        model.Reveal(new(690, 490));
        Assert.Equal(new(-324, -224), model.Origin);
        model.Reveal(new(10, 5));
        Assert.Equal(new(0, 0), model.Origin);
        model.Reveal(new(400, 300), 10_000);
        Assert.Equal(new(200, 150), model.ToView(new(400, 300)));
    }

    [Fact]
    public void EdgePanOnlyWhereThereIsMoreToSee()
    {
        var model = Make(400, 300);
        Assert.Equal(default, model.EdgePanVelocity(new(399, 299)));
        model.SetScale(1, default);
        Assert.Equal(default, model.EdgePanVelocity(new(200, 150)));
        Assert.Equal(default, model.EdgePanVelocity(new(2, 2)));
        Assert.Equal(new(-900, 0), model.EdgePanVelocity(new(400, 150)));
        Near(-450, model.EdgePanVelocity(new(378, 150)).X);
        Assert.Equal(new(-100, -100), model.EdgePanVelocity(new(400, 300), 20, 100));
        model.Pan(new(-400, -300));
        Assert.Equal(default, model.EdgePanVelocity(new(400, 300)));
        Assert.Equal(new(900, 900), model.EdgePanVelocity(default));
    }

    [Fact]
    public void EdgePanStopsAtTheEdge()
    {
        var model = Make(400, 300);
        model.SetScale(1, default);
        Assert.True(model.EdgePan(new(400, 150), TimeSpan.FromMilliseconds(16)));
        Near(-14.4, model.Origin.X);
        model.EdgePan(new(400, 150), TimeSpan.FromSeconds(30));
        Near(-104.4, model.Origin.X);
        for (var i = 0; i < 10; i++) model.EdgePan(new(400, 150), TimeSpan.FromSeconds(1));
        Assert.Equal(-400, model.Origin.X);
        Assert.False(model.EdgePan(new(400, 150), TimeSpan.FromSeconds(1)));
    }

    [Fact]
    public void ResizingTheViewKeepsWhatWasInTheMiddle()
    {
        var model = Make(400, 300);
        model.SetScale(1, new(200, 150));
        model.Pan(new(-50, 30));
        var centre = model.ToPicture(new(200, 150));
        model.ViewSize = new(300, 400);
        Assert.Equal(1, model.Scale);
        Near(centre.X, model.ToPicture(new(150, 200)).X);
        Near(centre.Y, model.ToPicture(new(150, 200)).Y);
    }

    [Fact]
    public void ResizedRemoteDisplayKeepsZoomRelativeToFit()
    {
        var model = Make(400, 300);
        model.SetScale(1, new(200, 150));
        model.ContentSize = new(1600, 1200);
        Assert.Equal((ZoomMode.Free, 0.5), (model.Mode, model.Scale));
        Near(800, model.ToPicture(new(200, 150)).X);
    }

    [Fact]
    public void EmptyAndAbsurdInputsStayFinite()
    {
        var sizes = new ViewSize[] { default, new(400, 300), new(-5, double.NaN), new(double.PositiveInfinity, 10) };
        var contents = new PixelSize[] { default, Content, new(-1, 600), new(int.MaxValue, int.MaxValue) };
        var scales = new[] { 0, 1.25, double.PositiveInfinity, double.NaN, -1 };
        foreach (var size in sizes) foreach (var content in contents) foreach (var scale in scales) foreach (var mode in Enum.GetValues<ZoomMode>())
        {
            var model = new Viewport { ViewSize = size, ContentSize = content, DeviceScale = scale };
            model.SetMode(mode);
            model.Zoom(3, new(10, 10));
            model.Pan(new(1e9, -1e9));
            model.Reveal(new(5, 5));
            model.EdgePan(default, TimeSpan.FromSeconds(1));
            model.Settle();
            var pixel = model.ToPicture(new(7, 9));
            Assert.True(double.IsFinite(model.Scale) && model.Scale > 0 && double.IsFinite(model.Origin.X) && double.IsFinite(model.Origin.Y));
            Assert.True(pixel is { X: >= 0, Y: >= 0 } && double.IsFinite(pixel.X) && double.IsFinite(pixel.Y));
            Assert.True(new PixelRect(content).Contains(model.VisiblePixels));
        }
    }

    [Fact]
    public void RecoversWhenSizesArrive()
    {
        var model = new Viewport { ContentSize = Content };
        model.ViewSize = new(400, 300);
        Assert.Equal(new(0, 0, 400, 300), model.ContentFrame);
    }
}
