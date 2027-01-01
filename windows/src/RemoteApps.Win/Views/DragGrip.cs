using System.Windows;
using System.Windows.Automation.Peers;
using System.Windows.Controls;
using System.Windows.Input;

namespace RemoteApps.Win.Views;

/// <summary>Úchyt na začátku řádku. Přetáhnout jde za celý řádek, úchyt jen ukazuje, že to jde.</summary>
public sealed class DragGrip : TextBlock
{
    public DragGrip()
    {
        Text = Glyphs.Grip;
        FontSize = 14;
        Width = 24;
        // Aby se dal trefit i kousek vedle.
        Padding = new(0, 6, 0, 6);
        Background = System.Windows.Media.Brushes.Transparent;
        VerticalAlignment = VerticalAlignment.Center;
        Cursor = Cursors.Hand;
        ToolTip = "Přetažením změníš pořadí";
        SetResourceReference(FontFamilyProperty, "Icons");
        SetResourceReference(ForegroundProperty, "TextFillColorTertiaryBrush");
    }

    /// <summary>Čtečka obrazovky ho přeskočí: pořadí má v místní nabídce a na Alt+šipkách.</summary>
    protected override AutomationPeer OnCreateAutomationPeer() => null!;
}
