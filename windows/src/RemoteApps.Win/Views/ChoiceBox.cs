using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using RemoteApps.Kit;

namespace RemoteApps.Win.Views;

/// <summary>Položka výběru.</summary>
/// <param name="Value">Co položka znamená; u akce na něm nezáleží.</param>
/// <param name="Title">Text v rozbaleném výběru.</param>
/// <param name="Label">Text ve sbaleném výběru, když má být delší, třeba i s nadřazenými složkami.</param>
/// <param name="Detail">Šedý dodatek v rozbaleném výběru.</param>
/// <param name="Level">Odsazení.</param>
/// <param name="Hint">Nápověda po najetí na sbalený výběr, do kterého se text nemusí vejít.</param>
/// <param name="IsAction">Nejde vybrat, něco udělá, třeba „Nové…“.</param>
internal sealed record Choice(object? Value, string Title, string? Label = null, string? Detail = null, int Level = 0, Folder? Folder = null, string? Hint = null, bool IsAction = false)
{
    /// <summary>Tohle je ve sbaleném výběru a přečte to čtečka obrazovky.</summary>
    public override string ToString() => Label ?? Title;
}

/// <summary>Výběr z hodnot typu <see cref="Choice"/>, ve kterém můžou být i akce.</summary>
public sealed class ChoiceBox : ComboBox
{
    private object? _chosen;
    /// <summary>Šipka nebo kolečko nad sbaleným výběrem položky jen prochází. Akci tak spustit nesmí.</summary>
    private bool _isBrowsing;

    public ChoiceBox()
    {
        // Odvozený typ by jinak zůstal bez vzhledu motivu.
        SetResourceReference(StyleProperty, typeof(ComboBox));
        // Šablonu použije jen sbalený výběr, řádky rozbaleného mají vlastní obsah. Bez ní by se dlouhý text uřízl bez teček.
        var label = new FrameworkElementFactory(typeof(TextBlock));
        label.SetBinding(TextBlock.TextProperty, new Binding());
        label.SetValue(TextBlock.TextTrimmingProperty, System.Windows.TextTrimming.CharacterEllipsis);
        ItemTemplate = new() { VisualTree = label };
        DropDownOpened += (_, _) => _isBrowsing = false;
    }

    /// <summary>Uživatel zvolil akci. Vybraná zůstala předchozí hodnota.</summary>
    public event Action? ActionRequested;

    internal Choice? Chosen => SelectedItem as Choice;

    internal void Fill(IEnumerable<Choice> choices, object? value)
    {
        var all = choices.ToList();
        ItemsSource = all;
        SelectedItem = all.Find(choice => !choice.IsAction && Equals(choice.Value, value)) ?? all[0];
    }

    protected override void OnPreviewKeyDown(KeyEventArgs e)
    {
        _isBrowsing = !IsDropDownOpen;
        base.OnPreviewKeyDown(e);
    }

    protected override void OnPreviewMouseWheel(MouseWheelEventArgs e)
    {
        _isBrowsing = !IsDropDownOpen;
        base.OnPreviewMouseWheel(e);
    }

    protected override void OnSelectionChanged(SelectionChangedEventArgs e)
    {
        if (SelectedItem is Choice { IsAction: true })
        {
            SelectedItem = _chosen;
            // Až po zavření výběru, jinak by si fokus vzal zpátky z nového okna.
            if (!_isBrowsing) Dispatcher.BeginInvoke(() => ActionRequested?.Invoke());
            return;
        }
        _chosen = SelectedItem;
        ToolTip = Chosen?.Hint;
        base.OnSelectionChanged(e);
    }

    protected override void PrepareContainerForItemOverride(DependencyObject element, object item)
    {
        base.PrepareContainerForItemOverride(element, item);
        if (element is not ComboBoxItem box || item is not Choice choice) return;
        var row = new DockPanel { Margin = new(choice.Level * 20, 0, 0, 0) };
        if (choice.Folder is not null) row.Children.Add(new FolderGlyph { Folder = choice.Folder, FontSize = 16, Width = 26 });
        if (choice.Detail is not null)
        {
            var detail = new TextBlock { Text = choice.Detail, Margin = new(12, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center, FontSize = 12, Opacity = 0.75 };
            DockPanel.SetDock(detail, Dock.Right);
            row.Children.Add(detail);
        }
        row.Children.Add(new TextBlock { Text = choice.Title, TextTrimming = System.Windows.TextTrimming.CharacterEllipsis, VerticalAlignment = VerticalAlignment.Center });
        box.ContentTemplate = null;
        box.HorizontalContentAlignment = HorizontalAlignment.Stretch;
        box.Content = row;
    }
}
