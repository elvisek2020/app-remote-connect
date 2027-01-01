using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Shapes;
using RemoteApps.Kit;
using RemoteApps.Win.Platform;

namespace RemoteApps.Win.Views;

/// <summary>Ikona a barva složky nebo připojení.</summary>
public partial class LookPicker : UserControl
{
    private const string ByKind = "Podle druhu";

    private string? _icon, _color;

    public LookPicker()
    {
        InitializeComponent();
        // Tab má přijít na vybranou položku, ne na první.
        foreach (var list in new[] { Icons, Colors }) KeyboardNavigation.SetTabNavigation(list, KeyboardNavigationMode.Once);
    }

    /// <param name="icon">Jméno ze souboru; může být i z novější verze. Null je vzhled podle druhu.</param>
    /// <param name="kind">Druh připojení, u kterého jde vybrat „Podle druhu“. Složka ho nemá.</param>
    internal void Fill(string? icon, string? color, ProfileKind? kind = null)
    {
        (_icon, _color) = (icon, color);
        if (kind is { } known)
        {
            Icons.Items.Add(Item(null, ByKind, new TextBlock { Text = Glyphs.Of(known), FontSize = 18 }, icon is null));
            var ring = new Ellipse { Width = 22, Height = 22, StrokeThickness = 4 };
            ring.SetResourceReference(Shape.StrokeProperty, ProfileGlyph.StandardBrush);
            Colors.Items.Add(Item(null, ByKind, ring, color is null));
        }
        foreach (var choice in Folder.Icons) Icons.Items.Add(Item(choice.Name, choice.Title, new TextBlock { Text = FolderGlyph.Of(choice), FontSize = 18 }, choice.Name == icon));
        foreach (var choice in Folder.Colors)
        {
            var swatch = new Ellipse { Width = 22, Height = 22 };
            swatch.SetResourceReference(Shape.FillProperty, Theme.Key(choice));
            Colors.Items.Add(Item(choice.Name, choice.Title, swatch, choice.Name == color));
        }
        Unknown.Visibility = Icons.SelectedItem is null || Colors.SelectedItem is null ? Visibility.Visible : Visibility.Collapsed;
        ShowColor();
    }

    /// <summary>Vybrané jméno; null je „Podle druhu“. Jméno, které tahle verze nezná, zůstane, dokud uživatel nevybere jiné.</summary>
    internal string? Icon => Icons.SelectedItem is ListBoxItem item ? (string?)item.Tag : _icon;
    /// <inheritdoc cref="Icon"/>
    internal string? Color => Colors.SelectedItem is ListBoxItem item ? (string?)item.Tag : _color;

    private static ListBoxItem Item(string? name, string title, UIElement content, bool isSelected)
    {
        if (content is TextBlock text) text.SetResourceReference(TextBlock.FontFamilyProperty, "Icons");
        var item = new ListBoxItem { Tag = name, Content = content, ToolTip = title, IsSelected = isSelected };
        AutomationProperties.SetName(item, title);
        return item;
    }

    private void OnChanged(object sender, SelectionChangedEventArgs e) => ShowColor();

    /// <summary>Vybraná ikona rovnou ukazuje vybranou barvu.</summary>
    private void ShowColor()
    {
        var brush = Folder.Colors.FirstOrDefault(color => color.Name == Color) is { } known ? Theme.Key(known) : ProfileGlyph.StandardBrush;
        foreach (ListBoxItem item in Icons.Items)
        {
            var glyph = (TextBlock)item.Content;
            if (item.IsSelected) glyph.SetResourceReference(TextBlock.ForegroundProperty, brush); else glyph.ClearValue(TextBlock.ForegroundProperty);
        }
    }
}
