using System.Windows;
using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Automation.Provider;
using System.Windows.Controls;

namespace RemoteApps.Win.Views;

/// <summary>Strom složek a připojení. Je to plochý seznam řádků, aby se s tisíci připojení kreslily jen ty, které jsou vidět;
/// čtečka obrazovky ho přesto zná jako strom, který jde sbalovat.</summary>
public sealed class TreeList : ListBox
{
    /// <summary>O kolik je vnořená úroveň odsazená.</summary>
    public static readonly DependencyProperty StepProperty = DependencyProperty.RegisterAttached(
        "Step", typeof(double), typeof(TreeList), new FrameworkPropertyMetadata(14.0, FrameworkPropertyMetadataOptions.Inherits | FrameworkPropertyMetadataOptions.AffectsMeasure));

    // Odvozený typ by jinak zůstal bez vzhledu motivu.
    public TreeList() => SetResourceReference(StyleProperty, typeof(ListBox));

    /// <summary>Čtečka obrazovky chce řádek sbalit, nebo rozbalit.</summary>
    internal event Action<HeaderRow, bool>? ExpansionRequested;

    internal double Step => (double)GetValue(StepProperty);

    protected override void OnRenderSizeChanged(SizeChangedInfo sizeInfo)
    {
        base.OnRenderSizeChanged(sizeInfo);
        // I v nejužším panelu musí z názvu na nejhlubší úrovni něco zbýt.
        SetValue(StepProperty, Math.Round(Math.Clamp(ActualWidth / 18, 8, 16)));
    }

    protected override void PrepareContainerForItemOverride(DependencyObject element, object item)
    {
        base.PrepareContainerForItemOverride(element, item);
        // Na prázdné složce není co vybrat a šipky ji mají přeskočit.
        ((UIElement)element).IsEnabled = item is not EmptyRow;
    }

    protected override AutomationPeer OnCreateAutomationPeer() => new TreePeer(this);

    private sealed class TreePeer(TreeList owner) : ListBoxAutomationPeer(owner)
    {
        protected override AutomationControlType GetAutomationControlTypeCore() => AutomationControlType.Tree;
        protected override ItemAutomationPeer CreateItemAutomationPeer(object item) => new RowPeer(item, this);
    }

    private sealed class RowPeer(object item, TreePeer tree) : ListBoxItemAutomationPeer(item, tree), IExpandCollapseProvider
    {
        protected override AutomationControlType GetAutomationControlTypeCore() => AutomationControlType.TreeItem;
        protected override string GetClassNameCore() => "TreeViewItem";
        public override object? GetPattern(PatternInterface patternInterface) => patternInterface == PatternInterface.ExpandCollapse ? this : base.GetPattern(patternInterface);

        public ExpandCollapseState ExpandCollapseState => Item switch
        {
            HeaderRow { IsExpanded: true } => ExpandCollapseState.Expanded,
            HeaderRow => ExpandCollapseState.Collapsed,
            _ => ExpandCollapseState.LeafNode,
        };

        public void Expand() => Ask(true);
        public void Collapse() => Ask(false);

        private void Ask(bool isExpanded)
        {
            if (Item is HeaderRow row) ((TreeList)tree.Owner).ExpansionRequested?.Invoke(row, isExpanded);
        }
    }
}

/// <summary>Prázdné místo před vnořeným řádkem, široké podle úrovně.</summary>
public sealed class TreeIndent : FrameworkElement
{
    public static readonly DependencyProperty LevelProperty =
        DependencyProperty.Register(nameof(Level), typeof(int), typeof(TreeIndent), new FrameworkPropertyMetadata(0, FrameworkPropertyMetadataOptions.AffectsMeasure));

    public int Level
    {
        get => (int)GetValue(LevelProperty);
        set => SetValue(LevelProperty, value);
    }

    protected override Size MeasureOverride(Size availableSize) => new(Level * (double)GetValue(TreeList.StepProperty), 0);
}
