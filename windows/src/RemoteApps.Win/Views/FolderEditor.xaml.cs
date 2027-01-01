using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Shapes;
using RemoteApps.Kit;
using RemoteApps.Win.Platform;

namespace RemoteApps.Win.Views;

/// <summary>Název, umístění, ikona a barva složky.</summary>
public partial class FolderEditor : Dialog
{
    private readonly Folder _original;
    private readonly Choice? _originalParent;

    public FolderEditor(Folder folder, bool isNew)
    {
        _original = folder;
        InitializeComponent();
        Title = isNew ? "Nová složka" : "Upravit složku";
        foreach (var icon in Folder.Icons) Icons.Items.Add(Choice(icon, icon.Title, new TextBlock { Text = FolderGlyph.Of(icon), FontSize = 18 }, icon.Name == folder.Icon));
        foreach (var color in Folder.Colors)
        {
            var swatch = new Ellipse { Width = 22, Height = 22 };
            swatch.SetResourceReference(Shape.FillProperty, Theme.Key(color));
            Colors.Items.Add(Choice(color, color.Title, swatch, color.Name == folder.Color));
        }
        // Nabídnou se jen složky, kam se tahle i s podsložkami vejde.
        var tree = App.Current.Library.Tree;
        Parents.Fill(FolderChoices.Of(tree, "Nejvyšší úroveň", id => tree.CanMove(folder.Id, id)), isNew ? folder.Parent : tree.Find(folder.Id)?.Parent);
        _originalParent = Parents.Chosen;
        UnknownLook.Visibility = Icons.SelectedItem is null || Colors.SelectedItem is null ? Visibility.Visible : Visibility.Collapsed;
        FolderName.Text = folder.Name;
        ShowLook();
        Validate();
        Loaded += (_, _) =>
        {
            FolderName.Focus();
            FolderName.SelectAll();
        };
        // Tab má přijít na vybranou položku, ne na první.
        foreach (var list in new[] { Icons, Colors }) KeyboardNavigation.SetTabNavigation(list, KeyboardNavigationMode.Once);
    }

    internal Guid FolderId => _original.Id;

    private static ListBoxItem Choice(object value, string title, UIElement content, bool isSelected)
    {
        if (content is TextBlock text) text.SetResourceReference(TextBlock.FontFamilyProperty, "Icons");
        var item = new ListBoxItem { Tag = value, Content = content, ToolTip = title, IsSelected = isSelected };
        AutomationProperties.SetName(item, title);
        return item;
    }

    private Folder Edited => (_original with
    {
        Name = FolderName.Text,
        // Umístění, kterému tenhle počítač nerozumí, se bez zásahu uživatele nemění.
        Parent = Parents.Chosen == _originalParent ? _original.Parent : Parents.Chosen?.Value as Guid?,
        Icon = ((Icons.SelectedItem as ListBoxItem)?.Tag as FolderIcon)?.Name ?? _original.Icon,
        Color = ((Colors.SelectedItem as ListBoxItem)?.Tag as FolderColor)?.Name ?? _original.Color,
    }).Trimmed();

    private void OnNameChanged(object sender, TextChangedEventArgs e) => Validate();

    private void Validate()
    {
        var name = Edited.Name;
        SaveButton.IsEnabled = Folder.IsNameValid(name);
        NameProblem.Visibility = name.Length > 0 && !SaveButton.IsEnabled ? Visibility.Visible : Visibility.Collapsed;
    }

    private void OnLookChanged(object sender, SelectionChangedEventArgs e) => ShowLook();

    /// <summary>Vybraná ikona rovnou ukazuje vybranou barvu.</summary>
    private void ShowLook()
    {
        foreach (ListBoxItem item in Icons.Items)
        {
            var glyph = (TextBlock)item.Content;
            if (item.IsSelected) glyph.SetResourceReference(TextBlock.ForegroundProperty, Theme.Key(Edited.KnownColor)); else glyph.ClearValue(TextBlock.ForegroundProperty);
        }
    }

    private void OnSave(object sender, RoutedEventArgs e)
    {
        var folder = Edited;
        if (Folder.IsNameValid(folder.Name) && App.Attempt(this, () => App.Current.Library.Save(folder))) DialogResult = true;
    }
}
