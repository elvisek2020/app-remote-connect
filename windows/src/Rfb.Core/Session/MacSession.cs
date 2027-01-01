// Copyright © 2026 Turing Software, LLC
// SPDX-License-Identifier: Apache-2.0
// Převedeno do C# z Marionette v1.0.2 (AppleScreenSharing/ARDEngine.swift, ARDSessionCore.swift), upraveno pro RemoteApps.

using System.Collections.Concurrent;
using Rfb.Core.Crypto;
using Rfb.Core.Desktop;
using Rfb.Core.Pixels;
using Rfb.Core.Protocol;
using Rfb.Core.Wire;

namespace Rfb.Core.Session;

/// <summary>
/// Relace Sdílení obrazovky s Macem v režimu Standard. Jedna smyčka čte zprávy, skládá obraz a hlásí události; posílání
/// má vlastní frontu. Pomalá obsluha události proto zdrží čtení, ne vstup.
/// </summary>
public sealed partial class MacSession : IDesktopSession
{
    private readonly MacConnection _connection;
    private readonly InputPipeline _input;
    private readonly MacSessionOptions _options;
    private readonly SessionTuning _tuning;
    private readonly bool _isObserveOnly;
    private readonly PixelSize _initialSize;
    private readonly ITimer _healthTimer;

    private readonly TaskCompletionSource<SessionEnd> _completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
    /// <summary>Null po prvním obrazu, jinak důvod, proč žádný nepřijde.</summary>
    private readonly TaskCompletionSource<ConnectionFailedException?> _ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource _closed = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private int _isEnding;
    private volatile bool _isEnded;

    /// <summary>Drží ho zápis do obrazu a <see cref="ReadPicture"/>. Žádná událost se pod ním nevolá.</summary>
    private readonly Lock _picture = new();
    private Framebuffer? _framebuffer;

    /// <summary>Drží pohromadě stav a zprávu, která z něj vychází, když ji může poslat čtecí smyčka i aplikace.</summary>
    private readonly Lock _requests = new();
    private DisplayLayout? _macLayout;
    private uint? _requestedDisplay;
    private bool _isSuspended;

    // Jen pro čtecí smyčku.
    private readonly CursorCache _cursors = new();
    private DamageRegion _damage = new();
    private bool _hasServerLayout;
    private bool _isFullQuality;
    private bool _isLocked;
    private bool _isControlDenied;
    private string? _closeReason;
    private volatile DesktopLayout _layout = DesktopLayout.Empty;
    private long _frames;
    private volatile string? _encoding;

    /// <summary>Sdělení čekají, dokud je nemá kdo převzít: zamčenou obrazovku Mac ohlásí dřív, než relaci aplikace dostane.</summary>
    private readonly ConcurrentQueue<SessionNotice> _notices = [];
    private const int MaximumNotices = 100;
    private volatile bool _hasClipboardNews;

    private readonly Lock _clipboard = new();
    private readonly Dictionary<uint, TaskCompletionSource<PasteboardData>> _fetches = [];
    private uint _nextToken = 1;
    private Task _clipboardSends = Task.CompletedTask;

    private MacSession(MacConnection connection, InputCipher? cipher, ServerInit serverInit, Endpoint server, MacSessionOptions options, SessionTuning tuning)
    {
        _connection = connection;
        _options = options;
        _tuning = tuning;
        _input = new(connection.Outbound, cipher, tuning);
        _isFullQuality = tuning.StartsInFullQuality;
        _initialSize = new(serverInit.FramebufferWidth, serverInit.FramebufferHeight);
        _isObserveOnly = serverInit.Flags?.HasFlag(ServerFlags.ObserveOnly) == true;
        Info = new(serverInit.Name, server, IsEncrypted: true, IsServerAuthenticated: true, "SRP, záznamy AES-128");

        if (_isObserveOnly) DenyControl(true);
        _connection.SetPixelFormat(PixelFormat.Bgrx);
        _connection.Send(ClientMessage.SetEncodings(_isFullQuality ? EncodingLists.StandardFull : EncodingLists.StandardAdaptive));
        // Říká se i to, že chceme všechny displeje, jako Screen Sharing.app.
        _connection.Send(ClientMessage.SetDisplay(null));
        _healthTimer = tuning.Time.CreateTimer(_ => CheckHealth(), null, TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(1));
        _ = Task.Run(RunAsync);
    }

    public SessionInfo Info { get; }
    public DesktopLayout Layout => _layout;
    public CursorState Cursor => _input.Cursor;
    public PictureStatistics Statistics => new(_connection.Received, Volatile.Read(ref _frames), _encoding);
    public Task<SessionEnd> Completion => _completion.Task;

    /// <summary>Chyba v našem kódu, která relaci ukončila; pro testy a fuzzing.</summary>
    internal Exception? UnexpectedError { get; private set; }
    internal InputPipeline Input => _input;

    public event Action<DesktopLayout>? LayoutChanged;
    public event Action<DamageRegion>? PictureChanged;
    public event Action<CursorState>? CursorChanged;
    public event Action<SessionNotice>? Notice;
    public event Action? RemoteClipboardChanged;

    // Čtecí smyčka

    private async Task RunAsync()
    {
        try
        {
            var grace = Task.Delay(_tuning.LayoutGrace, _tuning.Time);
            while (!_isEnded)
            {
                var reading = _connection.NextEventAsync();
                if (_macLayout is null && !reading.IsCompleted)
                {
                    // Server, který rozložení neposílá, se požádá o obraz v velikosti, jakou ohlásil na začátku.
                    var next = reading.AsTask();
                    if (await Task.WhenAny(next, grace).ConfigureAwait(false) != next) AssumeLayout();
                    reading = new(next);
                }
                if (await reading.ConfigureAwait(false) is not { } message)
                {
                    Finish(new(EndKind.RemoteClosed, _closeReason));
                    break;
                }
                if (_isEnded) break;
                Handle(message);
                DeliverPending();
            }
        }
        catch (Exception error)
        {
            if (!_isEnded && SessionErrors.IsUnexpected(error)) UnexpectedError = error;
            var end = SessionErrors.ToEnd(error);
            Finish(end.Kind == EndKind.RemoteClosed ? end with { Detail = _closeReason } : end);
        }
        await _connection.DiscardAsync().ConfigureAwait(false);
        lock (_picture) _framebuffer?.Dispose();
    }

    private void Handle(ServerEvent message)
    {
        switch (message)
        {
            case ServerEvent.Rectangle(var header, var body): Handle(header, body); break;
            case ServerEvent.UpdateEnded: PublishDamage(); break;
            case ServerEvent.Status(var status): Handle(status); break;
            case ServerEvent.Bell: Tell(new(NoticeKind.Bell)); break;
            case ServerEvent.Pasteboard(var data): CompleteFetch(data); break;
        }
    }

    private void Handle(MiscStatus status)
    {
        switch (status)
        {
            case MiscStatus.PasteboardChanged:
                _hasClipboardNews = _options.WantsClipboard;
                break;
            case MiscStatus.PointerHidden or MiscStatus.PointerShown:
                TellCursor(_input.SetCursorVisible(status == MiscStatus.PointerShown));
                break;
            case MiscStatus.SessionEndedByUser:
                // Spojení se zavře hned potom; tohle řekne proč.
                _closeReason = "Sdílení obrazovky ukončil uživatel na Macu.";
                break;
            case MiscStatus.ControlAllowed or MiscStatus.ObserveOnly:
                DenyControl(status == MiscStatus.ObserveOnly || _isObserveOnly);
                break;
        }
    }

    private void DenyControl(bool isDenied)
    {
        if (_isControlDenied == isDenied) return;
        _isControlDenied = isDenied;
        Tell(new(isDenied ? NoticeKind.ControlDenied : NoticeKind.ControlAllowed));
    }

    private void Handle(RectangleHeader header, RectangleBody body)
    {
        var area = new PixelRect(header.X, header.Y, header.Width, header.Height);
        switch (body)
        {
            case RectangleBody.Layout(var layout):
                _hasServerLayout = true;
                Apply(layout);
                break;
            case RectangleBody.DesktopSize:
                // Mac k tomu pošle i rozložení, a to řekne víc.
                if (!_hasServerLayout && !area.Size.IsEmpty) Apply(DisplayLayout.Single(header.Width, header.Height));
                break;
            case RectangleBody.Zlib(var chunk):
                Write(area, picture => picture.WriteZlib(chunk, area));
                _encoding = "Zlib";
                break;
            case RectangleBody.Raw(var pixels):
                Write(area, picture => picture.WriteRaw(pixels, area));
                _encoding = "bez komprese";
                break;
            case RectangleBody.Adaptive(var tiles): WriteAdaptive(area, tiles); break;
            case RectangleBody.CursorShape(var id, var deflated):
                if (_cursors.Apply(id, header, deflated) is { } image) TellCursor(_input.SetCursorImage(image));
                break;
            case RectangleBody.CursorPosition:
                if (_input.MovedByMac(header.X, header.Y) is { } moved) TellCursor(moved);
                break;
            case RectangleBody.KeyboardSource(var source, var isSecure):
                if (_input.KeyboardChanged(source, isSecure)) Tell(new(isSecure ? NoticeKind.SecureInputOn : NoticeKind.SecureInputOff));
                break;
        }
    }

    /// <summary>Stav se mění dřív, než se ví, jestli ho někdo odebírá: aplikace si ho po převzetí relace přečte.</summary>
    private void TellCursor(CursorState cursor) => CursorChanged?.Invoke(cursor);

    private void Tell(SessionNotice notice)
    {
        _notices.Enqueue(notice);
        // Kdyby je nikdo neodebíral, mohl by Mac zvonkem zaplnit paměť.
        if (_notices.Count > MaximumNotices) _notices.TryDequeue(out _);
    }

    /// <summary>Předá, co čeká na odběratele. Volá se po každé zprávě, takže nejpozději s dalším tepem Macu.</summary>
    private void DeliverPending()
    {
        while (!_isEnded && Notice is { } tell && _notices.TryDequeue(out var notice)) tell(notice);
        if (_isEnded || !_hasClipboardNews || RemoteClipboardChanged is not { } announce) return;
        _hasClipboardNews = false;
        announce();
    }

    // Obraz

    public void ReadPicture(PictureReader reader)
    {
        lock (_picture)
        {
            if (_framebuffer is { } picture) picture.Read(reader);
            else reader([], 0, default);
        }
    }

    private void Write(PixelRect area, Action<Framebuffer> write)
    {
        // Pixely dřív než rozložení: server, který ho neposílá.
        if (_framebuffer is null) AssumeLayout();
        lock (_picture) write(_framebuffer ?? throw new MalformedException("obraz přišel dřív než jeho velikost"));
        _damage.Add(area);
    }

    /// <summary>
    /// Po dlaždici, která nejde dekódovat, už naše dlaždice s těmi na Macu nikdy nesednou. Relace proto přejde na plnou
    /// kvalitu, která na ničem předchozím nezávisí, a řekne si znovu o celý obraz.
    /// </summary>
    private void WriteAdaptive(PixelRect area, byte[] tiles)
    {
        // Co Mac stihl odeslat před přepnutím, překryje nový celý obraz.
        if (_isFullQuality) return;
        var hasDrawn = false;
        try
        {
            Write(default, picture => hasDrawn = picture.WriteAdaptive(tiles, area));
        }
        catch (AdaptiveTilesException)
        {
            hasDrawn = true;
            _isFullQuality = true;
            _connection.Send(ClientMessage.SetEncodings(EncodingLists.StandardFull));
            var size = _framebuffer!.Size;
            _connection.Send(ClientMessage.FramebufferUpdateRequest(false, 0, 0, Clamped(size.Width), Clamped(size.Height)));
        }
        if (!hasDrawn) return;
        _encoding = "Adaptive";
        _damage.Add(area.Intersection(new(_framebuffer!.Size)));
    }

    private void PublishDamage()
    {
        if (_damage.IsEmpty) return;
        var damage = _damage;
        _damage = new();
        // Po návratu se žádá o celý obraz, takže zatajená změna nechybí.
        if (IsSuspended) return;
        Volatile.Write(ref _frames, _frames + 1);
        PictureChanged?.Invoke(damage);
        _ready.TrySetResult(null);
    }

    private bool IsSuspended { get { lock (_requests) return _isSuspended; } }

    private static ushort Clamped(int side) => (ushort)Math.Min(side, ushort.MaxValue);

    /// <summary>
    /// Zapne automatické posílání změn celého obrazu tak často, jak Mac snímá, nebo ho u schovaného okna vypne. Stejným
    /// tempem chodí i tvary kurzoru. Žádost o obraz jde těsně před tím, jako u Applu.
    /// </summary>
    private void ArmUpdates(bool wholePicture)
    {
        if (_macLayout is not { } layout) return;
        ushort width = Clamped(layout.Framebuffer.Width), height = Clamped(layout.Framebuffer.Height);
        if (!_isSuspended) _connection.Send(ClientMessage.FramebufferUpdateRequest(!wholePicture, 0, 0, width, height));
        _connection.Send(ClientMessage.AutoFramebufferUpdate(_isSuspended ? null : TimeSpan.Zero, width, height));
    }

    public void SetSuspended(bool suspended)
    {
        lock (_requests)
        {
            if (_isEnded || _isSuspended == suspended) return;
            _isSuspended = suspended;
            _input.SetSuspended(suspended);
            ArmUpdates(wholePicture: !suspended);
        }
    }

    // Rozložení

    private void AssumeLayout()
    {
        if (_macLayout is null && !_initialSize.IsEmpty) Apply(DisplayLayout.Single(_initialSize.Width, _initialSize.Height));
    }

    private void Apply(DisplayLayout layout)
    {
        var previous = _macLayout;
        var isLocked = (layout.Flags & (DisplayLayoutFlags.LockScreen | DisplayLayoutFlags.LoginWindow)) != 0;
        if (isLocked != _isLocked)
        {
            _isLocked = isLocked;
            Tell(new(isLocked ? NoticeKind.RemoteScreenLocked : NoticeKind.RemoteScreenUnlocked));
        }
        if (!Framebuffer.Fits(layout.Framebuffer))
            throw new MalformedException($"obraz {layout.Framebuffer.Width} × {layout.Framebuffer.Height} je příliš velký");
        lock (_picture)
        {
            if (_framebuffer is { } picture) picture.Resize(layout.Framebuffer);
            else _framebuffer = new(layout.Framebuffer);
        }
        _damage = new();

        // Dřív než událost: aplikace na ni může hned odpovědět výběrem displeje, který předchozí rozložení neznalo.
        lock (_requests) _macLayout = layout;
        // Zamčení nebo přihlášení pošle nové rozložení i se stejnými displeji.
        if (previous is null || previous.Framebuffer != layout.Framebuffer || previous.CurrentScreen != layout.CurrentScreen
            || !previous.Screens.SequenceEqual(layout.Screens))
            Publish(layout);
        // Nové rozložení Macu posílání změn vypne.
        lock (_requests) ArmUpdates(wholePicture: true);
    }

    private void Publish(DisplayLayout layout)
    {
        // Hlavní displej (ten s nabídkou) první, aby byl „Displej 1“.
        var screens = layout.Screens.OrderByDescending(screen => screen.Flags.HasFlag(ScreenFlags.Main)).ToList();
        List<RemoteDisplay> all = [.. screens.Select((screen, index) => new RemoteDisplay(
            screen.Id, $"Displej {index + 1}", screen.Pixels, screen.Density * screen.ServerScale, screen.Flags.HasFlag(ScreenFlags.Main)))];
        var shown = all;
        List<DisplayPlacement> placements = [.. screens.Select(screen => new DisplayPlacement(screen.Pixels, screen.Density * screen.ServerScale, screen.ServerScale))];
        if (layout.CurrentScreen is { } current)
        {
            // S vybraným displejem je obraz právě on.
            var index = Math.Max(0, all.FindIndex(display => display.Id == current));
            shown = [all[index] with { Frame = new(layout.Framebuffer) }];
            placements = [placements[index] with { Frame = new(layout.Framebuffer) }];
        }
        var next = new DesktopLayout(_layout.Generation + 1, layout.Framebuffer, shown, all);
        _input.SetLayout(next.Generation, placements);
        _layout = next;
        LayoutChanged?.Invoke(next);
    }

    public void SelectDisplay(uint? display)
    {
        lock (_requests)
        {
            if (_isEnded || (display is { } id && _macLayout?.Screens.Any(screen => screen.Id == id) != true)) return;
            // Dokud Mac neodpoví, neplatí ještě ani předchozí volba.
            if (display == _requestedDisplay && display == _macLayout?.CurrentScreen) return;
            _requestedDisplay = display;
            _connection.Send(ClientMessage.SetDisplay(display));
        }
    }

    // Vstup

    public void SendPointer(PixelPoint position, PointerButtons buttons, int layoutGeneration) => _input.Pointer(position, buttons, layoutGeneration);
    public void SendScroll(PixelPoint position, ScrollInput scroll, int layoutGeneration) => _input.Scroll(position, scroll, layoutGeneration);
    public void SendKey(KeyInput key) => _input.Key(key);
    public void ReleaseAll() => _input.ReleaseAll();

    public void SendText(string text)
    {
        if (!_input.Text(text)) Tell(new(NoticeKind.Message, "Text je na psaní po klávesách příliš dlouhý. Vlož ho přes schránku."));
    }

    // Schránka

    /// <summary>Stáhne schránku Macu; null, když v ní není text.</summary>
    /// <exception cref="TimeoutException">Mac neodpověděl.</exception>
    /// <exception cref="IOException">Relace mezitím skončila.</exception>
    /// <exception cref="MalformedException">Obsah nejde přečíst; relace běží dál.</exception>
    public async Task<ClipboardText?> FetchClipboardAsync(CancellationToken cancellation = default)
    {
        cancellation.ThrowIfCancellationRequested();
        if (!_options.WantsClipboard) return null;
        var answer = new TaskCompletionSource<PasteboardData>(TaskCreationOptions.RunContinuationsAsynchronously);
        uint token;
        lock (_clipboard)
        {
            if (_isEnded) throw new IOException("Relace skončila.");
            _fetches[token = _nextToken++] = answer;
        }
        try
        {
            _connection.Send(ClientMessage.PasteboardFetch(token));
            // Odpověď čeká za vším, co už Mac posílá, a velký obraz může na pomalé lince trvat. Vzdá se to, až když nechodí
            // nic, nebo po šestinásobku limitu.
            var limit = _tuning.ClipboardFetchLimit;
            var started = _tuning.Time.GetTimestamp();
            while (true)
            {
                try
                {
                    var data = await answer.Task.WaitAsync(limit / 4, _tuning.Time, cancellation).ConfigureAwait(false);
                    return PasteboardArchive.Text(PasteboardArchive.Items(data));
                }
                catch (TimeoutException)
                {
                    var waited = _tuning.Time.GetElapsedTime(started);
                    if (waited >= limit * 6 || (waited >= limit && _connection.Silence >= limit)) throw new TimeoutException("Mac svou schránku neposlal.");
                }
            }
        }
        finally
        {
            lock (_clipboard) _fetches.Remove(token);
        }
    }

    private void CompleteFetch(PasteboardData data)
    {
        lock (_clipboard)
            if (_fetches.Remove(data.Token, out var fetch)) fetch.TrySetResult(data);
    }

    /// <summary>Balení velkého textu trvá desítky milisekund, proto běží stranou, ale v pořadí volání.</summary>
    public void SendClipboard(ClipboardText text)
    {
        if (!_options.WantsClipboard) return;
        lock (_clipboard)
        {
            if (_isEnded) return;
            _clipboardSends = _clipboardSends.ContinueWith(_ =>
            {
                try { _connection.Send(PasteboardArchive.Message(text)); }
                catch (PasteboardTooLargeException error) { Tell(new(NoticeKind.Message, error.Message)); }
            }, CancellationToken.None, TaskContinuationOptions.None, TaskScheduler.Default);
        }
    }

    // Konec

    /// <summary>Mac bez proudu nebo zmizelá síť nechají TCP čekat celé minuty a obraz by jen zamrzl.</summary>
    private void CheckHealth()
    {
        if (_connection.Silence >= _tuning.ControlSilenceLimit) Finish(new(EndKind.ConnectionLost, "Mac přestal odpovídat."));
    }

    /// <summary>Ukončí relaci; platí první důvod. Nečeká na nic, takže ji smí volat kdokoli, i obsluha události.</summary>
    private void Finish(SessionEnd end)
    {
        if (Interlocked.Exchange(ref _isEnding, 1) != 0) return;
        _isEnded = true;
        _healthTimer?.Dispose();
        // Puštění kláves odejde ještě před zavřením.
        _input.End();
        lock (_clipboard)
        {
            foreach (var fetch in _fetches.Values) fetch.TrySetException(new IOException("Relace skončila."));
            _fetches.Clear();
        }
        _ready.TrySetResult(SessionErrors.ToFailure(end));
        _ = CloseAsync();
        _completion.TrySetResult(end);
    }

    private async Task CloseAsync()
    {
        try { await _connection.CloseAsync(_tuning.CloseDrainLimit).ConfigureAwait(false); }
        finally { _closed.TrySetResult(); }
    }

    /// <summary>Hotové je, až když je spojení zavřené; na obsluhu události nečeká, takže jedna rozběhnutá může ještě
    /// doběhnout po něm. Jde volat odkudkoli a opakovaně.</summary>
    public ValueTask DisposeAsync()
    {
        Finish(new(EndKind.UserInitiated));
        return new(_closed.Task);
    }
}
