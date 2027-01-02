using System.ComponentModel;
using System.Windows;

namespace RemoteApps.Win.Views;

/// <summary>Okno, ve kterém může být <see cref="ConnectionContent"/>.</summary>
/// <remarks>
/// Událost <see cref="Window.Closed"/> tu schválně nikdy nepřijde, místo ní je <see cref="OnGone"/>. WebView2 si okno, ve kterém začal,
/// pamatuje a s jeho <see cref="Window.Closed"/> zavře prohlížeč, i když už je terminál dávno přesunutý jinam.
/// </remarks>
public abstract class HostWindow : Window
{
    /// <summary>Zavřít se má bez otázky na rozdělanou práci.</summary>
    private bool _closesForSure;
    private bool _isAsking;

    /// <summary>Zavření by něco přerušilo.</summary>
    protected abstract bool AsksToClose { get; }

    /// <summary>Zeptá se, jestli se má okno zavřít.</summary>
    protected abstract bool ConfirmsClosing();

    /// <summary>Zavře okno, i když v něm něco běží; uživatel už s tím souhlasil jinde.</summary>
    public void CloseWithoutAsking()
    {
        _closesForSure = true;
        Close();
    }

    protected sealed override void OnClosing(CancelEventArgs e)
    {
        base.OnClosing(e);
        if (e.Cancel || _closesForSure || !AsksToClose) return;
        e.Cancel = true;
        if (_isAsking) return;
        _isAsking = true;
        // Otázka tu čekat nesmí. Okno, které se zavírá, WPF podruhé zavřít odmítne, takže by ze zamčené aplikace ani s odhlášením Windows nešlo skončit.
        Dispatcher.BeginInvoke(() =>
        {
            try { if (AsksToClose && ConfirmsClosing()) CloseWithoutAsking(); }
            finally { _isAsking = false; }
        });
    }

    protected sealed override void OnClosed(EventArgs e) => OnGone();

    /// <summary>Okno zaniklo.</summary>
    protected abstract void OnGone();
}
