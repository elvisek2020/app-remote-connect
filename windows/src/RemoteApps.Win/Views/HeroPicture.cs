using System.Reflection;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace RemoteApps.Win.Views;

/// <summary>Obrázek na prázdné hlavní stránce. Zmenší se podle okna a zůstane celý. Je to jen ozdoba, a protože to není
/// ovládací prvek, čtečka obrazovky o něm neví.</summary>
public sealed class HeroPicture : FrameworkElement
{
    private const double Radius = 12;

    private static BitmapSource Picture { get; } = Load();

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
