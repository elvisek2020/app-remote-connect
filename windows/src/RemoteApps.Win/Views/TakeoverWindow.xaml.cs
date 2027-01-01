using System.Windows;
using RemoteApps.Kit;

namespace RemoteApps.Win.Views;

/// <summary>Návrh, který uživatel může vynechat nebo přejmenovat.</summary>
public sealed class TakeoverRow(LoginProposal proposal)
{
    public LoginProposal Proposal => proposal;
    public bool IsChosen { get; set; } = true;
    public string Name { get; set; } = proposal.Name;
    public string Detail { get; } = $"{proposal.Username} · {string.Join(" a ", new[]
    {
        proposal.HasPassword ? "heslo" : null,
        proposal.SshLogin switch { SshLoginMethod.DeviceKey => "klíč zařízení", SshLoginMethod.ImportedKey => "SSH klíč", _ => null },
    }.OfType<string>())}";
    public string Users { get; } = LoginTexts.List(new(proposal.Profiles, [], []));
    public string Existing => $"Připojí se k údajům {proposal.Name}";
    public Visibility NewVisibility => proposal.Existing is null ? Visibility.Visible : Visibility.Collapsed;
    public Visibility ExistingVisibility => proposal.Existing is null ? Visibility.Collapsed : Visibility.Visible;

    /// <summary>Jestli jde název použít.</summary>
    internal bool IsValid => proposal.Existing is not null || new SharedLogin { Name = Name, Username = proposal.Username }.Trimmed().IsComplete;
}

/// <summary>Přehled účtů, které jsou uložené u připojení, a jejich převzetí mezi přístupové údaje.</summary>
public partial class TakeoverWindow : Dialog
{
    private readonly List<TakeoverRow> _rows;

    public TakeoverWindow(IReadOnlyList<LoginProposal> proposals)
    {
        InitializeComponent();
        _rows = [.. proposals.Select(proposal => new TakeoverRow(proposal))];
        List.ItemsSource = _rows;
        Loaded += (_, _) => TakeButton.Focus();
    }

    private void OnTake(object sender, RoutedEventArgs e)
    {
        var chosen = _rows.Where(row => row.IsChosen).ToList();
        var wrong = chosen.Find(row => !row.IsValid);
        Problem.Text = chosen.Count == 0 ? "Nic není vybrané." : wrong is null ? "" : $"Název u účtu {wrong.Proposal.Username} musí mít 1 až 60 znaků.";
        Show(Problem, Problem.Text.Length > 0);
        if (Problem.Text.Length > 0)
        {
            ConnectionWindow.Announce(Problem);
            return;
        }
        TakeoverResult? result = null;
        if (!App.Attempt(this, () => result = App.Current.Library.Take(chosen.Select(row => row.Proposal with { Name = row.Name })))) return;
        if (result!.Failures.Count == 0)
        {
            DialogResult = true;
            return;
        }
        Explanation.Text = "Něco se nepodařilo převzít. Taková připojení zůstala, jak byla.";
        Problem.Text = string.Join('\n', result.Failures);
        Show(Problem, true);
        Show(Scroller, false);
        Show(TakeButton, false);
        CancelButton.Content = "Zavřít";
        CancelButton.IsDefault = true;
        CancelButton.Focus();
        ConnectionWindow.Announce(Explanation);
    }
}
