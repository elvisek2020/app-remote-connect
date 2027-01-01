using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;

namespace RemoteApps.Win.Views;

/// <summary>Otazník s vysvětlením, které by jinak prodlužovalo okno. Ukáže se po najetí i po stisku.</summary>
public sealed class HelpButton : Button
{
    private readonly TextBlock _text = new() { TextWrapping = TextWrapping.Wrap, MaxWidth = 340 };
    private readonly ToolTip _tip;

    public HelpButton()
    {
        SetResourceReference(StyleProperty, typeof(Button));
        Content = "?";
        Width = Height = 28;
        MinWidth = MinHeight = 0;
        Padding = default;
        Margin = new(8, 0, 0, 0);
        VerticalAlignment = VerticalAlignment.Center;
        HorizontalContentAlignment = HorizontalAlignment.Center;
        VerticalContentAlignment = VerticalAlignment.Center;
        ToolTip = _tip = new() { Content = _text, PlacementTarget = this, Placement = PlacementMode.Bottom };
        ToolTipService.SetShowDuration(this, int.MaxValue);
        AutomationProperties.SetName(this, "Nápověda");
    }

    public string Text
    {
        get => _text.Text;
        set
        {
            _text.Text = value;
            AutomationProperties.SetHelpText(this, value);
        }
    }

    protected override void OnClick()
    {
        base.OnClick();
        _tip.IsOpen = true;
    }

    protected override void OnMouseLeave(MouseEventArgs e)
    {
        base.OnMouseLeave(e);
        _tip.IsOpen = false;
    }

    protected override void OnLostKeyboardFocus(KeyboardFocusChangedEventArgs e)
    {
        base.OnLostKeyboardFocus(e);
        _tip.IsOpen = false;
    }
}
