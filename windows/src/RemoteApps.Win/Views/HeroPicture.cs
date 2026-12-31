using System.Reflection;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace RemoteApps.Win.Views;

/// <summary>Obrázek na prázdné hlavní stránce. Zmenší se podle okna a zůstane celý. Je to jen ozdoba, a protože to není
/// ovládací prvek, čtečka obrazovky o něm neví.</summary>
public sealed class HeroPicture : FrameworkElement
{
    internal const double Radius = 12;

    internal static BitmapSource Picture { get; } = Load();

    public HeroPicture() => RenderOptions.SetBitmapScalingMode(this, BitmapScalingMode.HighQuality);

    private static BitmapImage Load()
    {
        using var data = Assembly.GetExecutingAssembly().GetManifestResourceStream("hero.png");
        var picture = new BitmapImage();
        picture.BeginInit();
        picture.StreamSource = data;
        picture.CacheOption = BitmapCacheOption.OnLoad;
        picture.EndInit();
        picture.Freeze();
        return picture;
    }

    private static Size Fit(Size available)
    {
        var scale = Math.Min(available.Width / Picture.PixelWidth, available.Height / Picture.PixelHeight);
        scale = Math.Min(scale, 1);
        return new(Picture.PixelWidth * scale, Picture.PixelHeight * scale);
    }

    protected override Size MeasureOverride(Size availableSize) => Fit(availableSize);
    protected override Size ArrangeOverride(Size finalSize) => Fit(finalSize);

    protected override void OnRender(DrawingContext drawingContext) =>
        drawingContext.DrawRoundedRectangle(new ImageBrush(Picture) { Stretch = Stretch.UniformToFill }, null, new(RenderSize), Radius, Radius);
}

/// <summary>Pruh nad seznamem, stejný jako v aplikaci pro Apple. Na šířku se ukáže jen střed obrázku a zbytek doplní
/// přechod v barvách jeho krajů, aby se okna neuřízla.</summary>
public sealed class HeroBanner : FrameworkElement
{
    private static readonly Brush Edges = Across((0x081778, 0), (0x0A1F85, 0.35), (0x1C4FDB, 0.65), (0x2159ED, 1));
    private static readonly Brush Fade = Across((null, 0), (0, 0.12), (0, 0.88), (null, 1));

    public HeroBanner() => RenderOptions.SetBitmapScalingMode(this, BitmapScalingMode.HighQuality);

    /// <summary>Vodorovný přechod; null je průhledná.</summary>
    private static LinearGradientBrush Across(params (int? Rgb, double Offset)[] stops)
    {
        var brush = new LinearGradientBrush { StartPoint = new(0, 0), EndPoint = new(1, 0) };
        foreach (var (rgb, offset) in stops)
            brush.GradientStops.Add(new(rgb is { } color ? Color.FromRgb((byte)(color >> 16), (byte)(color >> 8), (byte)color) : Colors.Transparent, offset));
        brush.Freeze();
        return brush;
    }

    protected override void OnRender(DrawingContext drawingContext)
    {
        var (width, height) = (RenderSize.Width, RenderSize.Height);
        drawingContext.DrawRoundedRectangle(Edges, null, new(RenderSize), HeroPicture.Radius, HeroPicture.Radius);
        var shown = Math.Min(width, height * 3);
        drawingContext.PushOpacityMask(Fade);
        drawingContext.DrawRectangle(new ImageBrush(HeroPicture.Picture) { Stretch = Stretch.UniformToFill }, null, new((width - shown) / 2, 0, shown, height));
        drawingContext.Pop();
    }
}
