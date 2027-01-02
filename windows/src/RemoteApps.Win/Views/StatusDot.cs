using System.Windows;
using System.Windows.Media;
using RemoteApps.Kit;

namespace RemoteApps.Win.Views;

/// <summary>Stav otevřeného připojení u řádku ve stromu a v záložce. Stavy se liší i tvarem, ne jen barvou.</summary>
public sealed class StatusDot : FrameworkElement
{
    /// <summary>Null, když otevřené není; pak nezabírá místo.</summary>
    public static readonly DependencyProperty StatusProperty = DependencyProperty.Register(
        nameof(Status), typeof(TabStatus?), typeof(StatusDot),
        new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsMeasure | FrameworkPropertyMetadataOptions.AffectsRender, (dot, _) => ((StatusDot)dot).Color()));

    private static readonly DependencyProperty FillProperty =
        DependencyProperty.Register("Fill", typeof(Brush), typeof(StatusDot), new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender));
    private static readonly DependencyProperty MarkProperty =
        DependencyProperty.Register("Mark", typeof(Brush), typeof(StatusDot), new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender));

    private const double Side = 12;

    public StatusDot()
    {
        IsHitTestVisible = false;
        SetResourceReference(MarkProperty, "TextOnAccentFillColorPrimaryBrush");
    }

    public TabStatus? Status
    {
        get => (TabStatus?)GetValue(StatusProperty);
        set => SetValue(StatusProperty, value);
    }

    private void Color() => SetResourceReference(FillProperty, Status switch
    {
        TabStatus.Connected => "SystemFillColorSuccessBrush",
        TabStatus.Connecting or TabStatus.Reconnecting => "SystemFillColorCautionBrush",
        TabStatus.Failed => "SystemFillColorCriticalBrush",
        TabStatus.Asking => "AccentFillColorDefaultBrush",
        _ => "TextFillColorTertiaryBrush",
    });

    protected override Size MeasureOverride(Size availableSize) => Status is null ? default : new(Side, Side);

    protected override void OnRender(DrawingContext drawing)
    {
        if (Status is not { } status || GetValue(FillProperty) is not Brush fill) return;
        var middle = new Point(ActualWidth / 2, ActualHeight / 2);
        switch (status)
        {
            case TabStatus.Connected: drawing.DrawEllipse(fill, null, middle, 3.5, 3.5); break;
            case TabStatus.Reconnecting:
                // Trojúhelník: spojení spadlo.
                var (left, top, right) = (middle + new Vector(-5, 4), middle + new Vector(0, -5), middle + new Vector(5, 4));
                var shape = new StreamGeometry();
                using (var path = shape.Open())
                {
                    path.BeginFigure(left, true, true);
                    path.LineTo(top, true, false);
                    path.LineTo(right, true, false);
                }
                drawing.DrawGeometry(fill, null, shape);
                break;
            case TabStatus.Failed:
                var pen = new Pen(fill, 2);
                drawing.DrawLine(pen, middle + new Vector(-3.5, -3.5), middle + new Vector(3.5, 3.5));
                drawing.DrawLine(pen, middle + new Vector(-3.5, 3.5), middle + new Vector(3.5, -3.5));
                break;
            case TabStatus.Asking:
                // Vykřičník: čeká na uživatele.
                var mark = (Brush?)GetValue(MarkProperty);
                drawing.DrawEllipse(fill, null, middle, 6, 6);
                drawing.DrawLine(new(mark, 1.8), middle + new Vector(0, -3.5), middle + new Vector(0, 0.8));
                drawing.DrawEllipse(mark, null, middle + new Vector(0, 3), 1, 1);
                break;
            default: drawing.DrawEllipse(null, new(fill, 1.5), middle, 3.2, 3.2); break;
        }
    }
}
