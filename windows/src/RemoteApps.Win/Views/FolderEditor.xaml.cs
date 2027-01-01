using System.Windows;
using System.Windows.Controls;
using RemoteApps.Kit;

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
        Look.Fill(folder.Icon, folder.Color);
        // Nabídnou se jen složky, kam se tahle i s podsložkami vejde.
        var tree = App.Current.Library.Tree;
        Parents.Fill(FolderChoices.Of(tree, "Nejvyšší úroveň", id => tree.CanMove(folder.Id, id)), isNew ? folder.Parent : tree.Find(folder.Id)?.Parent);
        _originalParent = Parents.Chosen;
        FolderName.Text = folder.Name;
        Validate();
        Loaded += (_, _) =>
        {
            FolderName.Focus();
            FolderName.SelectAll();
        };
    }

    internal Guid FolderId => _original.Id;

    private Folder Edited => (_original with
    {
        Name = FolderName.Text,
        // Umístění, kterému tenhle počítač nerozumí, se bez zásahu uživatele nemění.
        Parent = Parents.Chosen == _originalParent ? _original.Parent : Parents.Chosen?.Value as Guid?,
        Icon = Look.Icon!,
        Color = Look.Color!,
    }).Trimmed();

    private void OnNameChanged(object sender, TextChangedEventArgs e) => Validate();

    private void Validate()
    {
        var name = Edited.Name;
        SaveButton.IsEnabled = Folder.IsNameValid(name);
        NameProblem.Visibility = name.Length > 0 && !SaveButton.IsEnabled ? Visibility.Visible : Visibility.Collapsed;
    }

    private void OnSave(object sender, RoutedEventArgs e)
    {
        var folder = Edited;
        if (Folder.IsNameValid(folder.Name) && App.Attempt(this, () => App.Current.Library.Save(folder))) DialogResult = true;
    }
}
