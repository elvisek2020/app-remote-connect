using System.ComponentModel;
using System.Windows;
using RemoteApps.Kit;

namespace RemoteApps.Win.Views;

/// <summary>Položka ve složce na serveru.</summary>
public sealed record FileRow(RemoteItem Item)
{
    public string Title => Item.Title;
    public string Glyph => Glyphs.Of(Item.Kind);
    public string Size => Item.Kind == RemoteKind.File ? Texts.Bytes(Item.Entry.Size) : "";
    public string Modified => Item.Entry.Modified?.ToLocalTime().ToString("g") ?? "";

    /// <summary>Tohle přečte čtečka obrazovky.</summary>
    public override string ToString() => string.Join(", ", new[]
    {
        Title, Item.Kind switch { RemoteKind.Folder => "složka", RemoteKind.Link => "odkaz", RemoteKind.Other => "zvláštní soubor", _ => "soubor" }, Size, Modified,
    }.Where(part => part.Length > 0));
}

/// <summary>Přenášený soubor. Průběh si okno vyžádá samo přes <see cref="Update"/>.</summary>
public sealed class TransferRow(FileTransfer item) : INotifyPropertyChanged
{
    public FileTransfer Item => item;
    public string Title => item.Title;
    public string Glyph => item.IsUpload ? Glyphs.Upload : Glyphs.Download;
    /// <summary>Hotová část, 0 až 1.</summary>
    public double Part => item.Size > 0 ? Math.Min(1, (double)item.Transferred / item.Size) : 0;
    public Visibility ProgressVisibility => Visible(item.State == TransferState.Running);
    public string Problem => item.Problem ?? "";
    public Visibility ProblemVisibility => Visible(item.Problem is not null);
    public string Status => item.State switch
    {
        TransferState.Waiting => "Čeká",
        TransferState.Asking => "Čeká na odpověď",
        TransferState.Running when item.Size > 0 => $"{Texts.Bytes(item.Transferred)} z {Texts.Bytes(item.Size)}",
        TransferState.Running => Texts.Bytes(item.Transferred),
        TransferState.Done => "Hotovo",
        TransferState.Skipped => "Přeskočeno",
        TransferState.Cancelled => "Zrušeno",
        _ => "Nepovedlo se",
    };
    public string ActionGlyph => item.CanRetry ? Glyphs.Retry : Glyphs.Cancel;
    public string ActionTitle => item.CanRetry ? "Zkusit znovu" : "Zrušit přenos";
    public Visibility ActionVisibility => Visible(item.CanRetry || !item.IsFinished);

    public event PropertyChangedEventHandler? PropertyChanged;
    /// <summary>Všechno se mohlo změnit.</summary>
    public void Update() => PropertyChanged?.Invoke(this, new(null));

    private static Visibility Visible(bool isVisible) => isVisible ? Visibility.Visible : Visibility.Collapsed;

    /// <inheritdoc cref="FileRow.ToString"/>
    public override string ToString() => string.Join(", ", new[] { Title, item.IsUpload ? "nahrávání" : "stahování", Status, Problem }.Where(part => part.Length > 0));
}
