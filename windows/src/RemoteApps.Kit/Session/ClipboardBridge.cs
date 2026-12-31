using System.Text;
using Rfb.Core.Desktop;

namespace RemoteApps.Kit;

/// <summary>Schránka Windows. Volá se jen z vlákna rozhraní a nevyhazuje výjimky.</summary>
public interface ILocalClipboard
{
    /// <summary>Číslo, které se změní s každou změnou obsahu (`GetClipboardSequenceNumber`).</summary>
    uint ChangeCount { get; }

    /// <summary>False, když schránku právě drží jiný program; zkusí se to znovu. Text je null, když schránka text
    /// nemá. Obsah označený jako tajný vrací s <see cref="ClipboardText.IsConfidential"/>.</summary>
    bool TryRead(out ClipboardText? text);

    /// <summary>Zapíše prostý text. Tajný nesmí do historie schránky ani do cloudu.</summary>
    bool TryWrite(ClipboardText text);
}

/// <summary>
/// Drží textovou schránku obou počítačů stejnou, dokud má okno relace fokus. Co bylo ve schránce před
/// připojením, se neposílá: přenáší se až to, co uživatel zkopíruje potom. Obsah označený jako tajný (správce hesel)
/// zůstává na počítači, kde vznikl, stejně jako v aplikaci pro Apple.
/// </summary>
internal sealed class ClipboardBridge
{
    /// <summary>V UTF-8 a s konci řádků LF. Delší text se nepřenáší.</summary>
    public const int MaximumBytes = 4 * 1024 * 1024;
    private static readonly TimeSpan Interval = TimeSpan.FromMilliseconds(400);

    private readonly ILocalClipboard _local;
    private readonly IDesktopSession _session;
    private readonly SynchronizationContext _ui;
    private readonly TimeProvider _time;
    private readonly CancellationTokenSource _stop = new();
    private ITimer? _timer;
    private bool _isActive;
    private bool _isRemotePending;
    /// <summary>Oznámení z vlákna jádra už čeká ve frontě rozhraní.</summary>
    private int _isChangePosted;
    private bool _isFetching;
    /// <summary>Změna místní schránky, kterou už jsme zpracovali.</summary>
    private uint _seen;
    /// <summary>Poslední text přenesený kterýmkoli směrem, tedy to, co má ve schránce Mac.</summary>
    private string? _shared;
    /// <summary>Číslo změny, při kterém byl <see cref="_shared"/> i v místní schránce.</summary>
    private uint? _sharedCount;

    public ClipboardBridge(ILocalClipboard local, IDesktopSession session, SynchronizationContext ui, TimeProvider time)
    {
        _local = local;
        _session = session;
        _ui = ui;
        _time = time;
        _seen = local.ChangeCount;
        session.RemoteClipboardChanged += OnRemoteChanged;
    }

    public void SetActive(bool active)
    {
        if (_isActive == active || _stop.IsCancellationRequested) return;
        _isActive = active;
        _timer?.Dispose();
        _timer = null;
        if (!active) return;
        // Co se zkopírovalo tady, je novější než to, co čekalo na druhé straně.
        var hasChangedHere = _local.ChangeCount != _seen;
        if (SendLocal()) _isRemotePending = false;
        else if (hasChangedHere && _isRemotePending)
        {
            // Platí to i pro obrázek nebo soubory: starší text z Macu je nesmí přepsat.
            _isRemotePending = false;
            _shared = null;
        }
        TakeRemote();
        _timer = _time.CreateTimer(_ => _ui.Post(_ => Tick(), null), null, Interval, Interval);
    }

    public void Stop()
    {
        SetActive(false);
        _session.RemoteClipboardChanged -= OnRemoteChanged;
        _ = _stop.CancelAsync();
        _shared = null;
    }

    private void Tick()
    {
        if (_isActive && !SendLocal()) TakeRemote();
    }

    private bool SendLocal()
    {
        var count = _local.ChangeCount;
        if (count == _seen || !_local.TryRead(out var text)) return false;
        _seen = count;
        if (text is null or { IsConfidential: true } || ToMac(text.Text) is not { } plain) return false;
        // Mac tenhle text má: zapsali jsme ho sami, nebo ho jiný program jen uložil znovu. Druhé odeslání by
        // na Macu přepsalo formátovanou předlohu.
        if (plain == _shared && !_isRemotePending && !_isFetching)
        {
            _sharedCount = count;
            return false;
        }
        _session.SendClipboard(text with { Text = plain });
        (_shared, _sharedCount) = (plain, count);
        return true;
    }

    private void OnRemoteChanged()
    {
        if (Interlocked.Exchange(ref _isChangePosted, 1) == 1) return;
        _ui.Post(_ =>
        {
            Volatile.Write(ref _isChangePosted, 0);
            if (_stop.IsCancellationRequested) return;
            _isRemotePending = true;
            TakeRemote();
        }, null);
    }

    private void TakeRemote()
    {
        if (!_isActive || !_isRemotePending || _isFetching) return;
        _isRemotePending = false;
        _isFetching = true;
        _ = FetchAsync(_local.ChangeCount);
    }

    private async Task FetchAsync(uint countBefore)
    {
        ClipboardText? text = null;
        try { text = await _session.FetchClipboardAsync(_stop.Token).ConfigureAwait(false); }
        catch (Exception) { /* Schránka je pohodlí; kvůli ní se relace nepřeruší. */ }
        _ui.Post(_ => Deliver(text, countBefore), null);
    }

    private void Deliver(ClipboardText? text, uint countBefore)
    {
        _isFetching = false;
        if (_stop.IsCancellationRequested) return;
        if (_isRemotePending || !_isActive)
        {
            // Mezitím se obsah změnil znovu, nebo okno ztratilo fokus: stáhne se až příště.
            _isRemotePending = true;
            TakeRemote();
            return;
        }
        if (text is null or { IsConfidential: true } || ToMac(text.Text) is not { } plain)
        {
            _shared = null;
            return;
        }
        // Náš vlastní text se vrátil zpátky. Přepsání by tady zahodilo jeho formátování.
        if (plain == _shared && _sharedCount == countBefore && _local.ChangeCount == countBefore) return;
        (_shared, _sharedCount) = (plain, null);
        // Mezitím mohl uživatel něco zkopírovat tady, a to má přednost.
        if (_local.ChangeCount != countBefore) return;
        if (!_local.TryWrite(text with { Text = plain.Replace("\n", "\r\n") }))
        {
            _isRemotePending = true;
            return;
        }
        _seen = _local.ChangeCount;
        _sharedCount = _seen;
    }

    /// <summary>Konce řádků jako na Macu, nebo null pro prázdný a příliš dlouhý text.</summary>
    private static string? ToMac(string text)
    {
        var plain = text.Replace("\r\n", "\n").Replace('\r', '\n');
        return plain.Length > 0 && Encoding.UTF8.GetByteCount(plain) <= MaximumBytes ? plain : null;
    }
}
