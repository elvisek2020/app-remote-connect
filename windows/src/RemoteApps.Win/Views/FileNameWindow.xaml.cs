using System.Windows;
using System.Windows.Controls;
using RemoteApps.Kit;

namespace RemoteApps.Win.Views;

/// <summary>Název nové složky, nebo nový název souboru na serveru.</summary>
public partial class FileNameWindow : Dialog
{
    /// <param name="name">Současný název; prázdný u nové složky.</param>
    public FileNameWindow(string title, string action, string name)
    {
        InitializeComponent();
        (Title, SaveButton.Content, FileName.Text) = (title, action, name);
        Validate();
        Loaded += (_, _) =>
        {
            FileName.Focus();
            // Přípona se většinou nemění.
            FileName.Select(0, name.LastIndexOf('.') is > 0 and var dot ? dot : name.Length);
        };
    }

    /// <summary>Mezery na krajích jsou na serveru součást názvu, takže se neořezávají.</summary>
    internal string ChosenName => FileName.Text;

    private void OnNameChanged(object sender, TextChangedEventArgs e) => Validate();

    private void Validate()
    {
        SaveButton.IsEnabled = RemoteName.IsValid(ChosenName);
        Show(Problem, ChosenName.Length > 0 && !SaveButton.IsEnabled);
    }

    private void OnSave(object sender, RoutedEventArgs e) => DialogResult = true;
}
