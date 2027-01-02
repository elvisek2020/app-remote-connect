using System.Windows;
using System.Windows.Controls;

namespace RemoteApps.Win.Views;

/// <summary>Lišta se dvěma skupinami tlačítek: první vlevo, druhá vpravo. Když se vedle sebe nevejdou, je druhá pod první, aby se
/// v úzkém okně vedle stromu žádné tlačítko neuřízlo.</summary>
public sealed class SplitToolbar : Panel
{
    private const double Gap = 12, RowGap = 4;
    private bool _isSplit;

    protected override Size MeasureOverride(Size availableSize)
    {
        var (left, right) = (InternalChildren[0], InternalChildren[1]);
        foreach (UIElement child in InternalChildren) child.Measure(new(double.PositiveInfinity, availableSize.Height));
        var width = left.DesiredSize.Width + right.DesiredSize.Width + Gap;
        _isSplit = width > availableSize.Width;
        if (!_isSplit) return new(width, Math.Max(left.DesiredSize.Height, right.DesiredSize.Height));
        foreach (UIElement child in InternalChildren) child.Measure(availableSize);
        return new(Math.Max(left.DesiredSize.Width, right.DesiredSize.Width), left.DesiredSize.Height + RowGap + right.DesiredSize.Height);
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        var (left, right) = (InternalChildren[0], InternalChildren[1]);
        var (first, second) = (left.DesiredSize, right.DesiredSize);
        var x = Math.Max(0, finalSize.Width - second.Width);
        // Vedle sebe jsou obě uprostřed výšky, nabídky jsou vyšší než tlačítka.
        left.Arrange(new(0, _isSplit ? 0 : (finalSize.Height - first.Height) / 2, Math.Min(first.Width, finalSize.Width), first.Height));
        right.Arrange(new(x, _isSplit ? first.Height + RowGap : (finalSize.Height - second.Height) / 2, Math.Min(second.Width, finalSize.Width), second.Height));
        return finalSize;
    }
}
