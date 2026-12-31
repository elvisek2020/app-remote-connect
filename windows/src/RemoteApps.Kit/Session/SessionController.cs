using System.Net.Sockets;
using Rfb.Core.Desktop;

namespace RemoteApps.Kit;

/// <summary>Co relace potřebuje zvenčí.</summary>
/// <param name="Ui">Vlákno rozhraní. Chodí na něm všechny události a volají se z něj všechny metody.</param>
public sealed record SessionServices(SessionConnector Connector, ISecretStore Secrets, SynchronizationContext Ui)
{
    /// <summary>Null znamená, že se schránka nesdílí.</summary>
    public ILocalClipboard? Clipboard { get; init; }
    /// <summary>Co která klávesa píše. Bez něj fungují jen zkratky a klávesy, které nepíšou.</summary>
    public KeyTextSource? KeyText { get; init; }
    public TimeProvider Time { get; init; } = TimeProvider.System;
    /// <summary>Prodlevy před pokusy o obnovení spojení; jejich počet je počet pokusů.</summary>
    public IReadOnlyList<TimeSpan> ReconnectDelays { get; init; } = [.. new[] { 1, 2, 4, 8, 15, 15 }.Select(seconds => TimeSpan.FromSeconds(seconds))];
}

/// <summary>Jedno připojení od otázky na heslo po odpojení: stav pro obrazovku, vstup a obnovování spojení.</summary>
public sealed class SessionController : IAsyncDisposable
{
    private readonly SessionServices _services;
    private readonly SynchronizationContext _ui;
    /// <summary>Právě platný pokus o připojení. Výsledky ostatních se zahodí.</summary>
    private CancellationTokenSource? _attempt;
    private Attachment? _attached;
    private bool _isActive;
    private bool _isSuspended;
    private bool _hasChosenDisplay;
    private uint? _chosenDisplay;
    /// <summary>Klávesy zkratky z nabídky, které se ještě nepustily.</summary>
    private ushort[] _shortcut = [];

    public SessionController(ConnectionProfile profile, SessionServices services)
    {
        Profile = profile;
        _services = services;
        _ui = services.Ui;
        Login = new(profile, services.Secrets, _ui);
        Keyboard = new(services.KeyText);
    }

    public ConnectionProfile Profile { get; }
    public LoginBroker Login { get; }
    /// <summary>Kvůli nastavení <see cref="KeyboardMapper.Mapping"/>; události patří do <see cref="HandleKey"/>.</summary>
    public KeyboardMapper Keyboard { get; }

    public SessionState State { get; private set; } = new SessionState.Idle();
    /// <summary>Běžící relace, jinak null. Čte se z ní obraz (<see cref="IDesktopSession.ReadPicture"/>).</summary>
    public IDesktopSession? Session => _attached?.Session;
    public SessionInfo? Info => Session?.Info;
    /// <summary>Po odpojení zůstává poslední známé, aby na obrazovce zůstal poslední obraz.</summary>
    public DesktopLayout Layout { get; private set; } = DesktopLayout.Empty;
    public CursorState Cursor { get; private set; } = new(null, true);
    public bool IsRemoteScreenLocked { get; private set; }
    /// <summary>Displej, který se ukazuje; null znamená všechny.</summary>
    public uint? SelectedDisplay => _attached?.RequestedDisplay;

    public bool IsBusy => _attempt is not null || _attached is not null;
    private bool IsConnected => State is SessionState.Connected && _attached is not null;

    public event Action<SessionState>? StateChanged;
    /// <summary>Nové rozložení i po každém připojení. Celý obraz je potřeba překreslit.</summary>
    public event Action<DesktopLayout>? LayoutChanged;
    /// <summary>Změny obrazu, sloučené podle toho, jak rychle je rozhraní stíhá odebírat.</summary>
    public event Action<DamageRegion>? PictureChanged;
    public event Action<CursorState>? CursorChanged;
    /// <summary>Sdělení, které spojení nepřerušuje.</summary>
    public event Action<SessionNotice>? Notice;

    // Připojení

    public void Connect()
    {
        if (IsBusy) return;
        if (Texts.Limitation(Profile) is { } limitation)
        {
            SetState(new SessionState.Failed(FailureKind.OtherProtocol, limitation));
            return;
        }
        Start(new SessionState.Connecting(null), TimeSpan.Zero, reconnect: 0);
    }

    /// <summary>Ukončí relaci i rozdělané připojování. Bezpečné kdykoli, i z obsluhy události; stav je
    /// <see cref="SessionState.Idle"/> hned, úloha čeká jen na úklid spojení.</summary>
    public Task CloseAsync()
    {
        // Obsluha zrušení v jádře nesmí běžet ani vyhodit chybu tady.
        _ = _attempt?.CancelAsync();
        _attempt = null;
        var session = Detach();
        Login.Reset();
        SetState(new SessionState.Idle());
        return session is null ? Task.CompletedTask : DisposeQuietlyAsync(session);
    }

    public ValueTask DisposeAsync() => new(CloseAsync());

    private void Start(SessionState state, TimeSpan delay, int reconnect)
    {
        var attempt = _attempt = new();
        var credentials = Login.BeginAttempt(automatic: reconnect > 0, () => _attempt == attempt);
        SetState(state);
        // Obsluha změny stavu mohla relaci zavřít.
        if (_attempt == attempt) _ = OpenAsync(attempt, credentials, delay, reconnect);
    }

    private async Task OpenAsync(CancellationTokenSource attempt, CredentialProvider credentials, TimeSpan delay, int reconnect)
    {
        IDesktopSession? session = null;
        SessionState.Failed? failure = null;
        try
        {
            if (delay > TimeSpan.Zero) await Task.Delay(delay, _services.Time, attempt.Token).ConfigureAwait(false);
            session = await Task.Run(() => _services.Connector(Profile, credentials, new Progress(this, attempt), attempt.Token), attempt.Token)
                .ConfigureAwait(false);
            failure = Refusal(session.Info);
        }
        catch (Exception error)
        {
            failure = Translate(error, attempt.IsCancellationRequested);
        }
        if (failure is not null && session is not null)
        {
            await DisposeQuietlyAsync(session).ConfigureAwait(false);
            session = null;
        }
        _ui.Post(_ => Finish(attempt, session, failure, reconnect), null);
    }

    private void Finish(CancellationTokenSource attempt, IDesktopSession? session, SessionState.Failed? failure, int reconnect)
    {
        if (_attempt != attempt)
        {
            if (session is not null) _ = DisposeQuietlyAsync(session);
            return;
        }
        _attempt = null;
        if (session is not null)
        {
            Adopt(session);
            return;
        }
        var reason = Login.AutomaticFailure ?? failure!;
        if (reason.Kind == FailureKind.AuthenticationFailed) Login.Reject();
        if (reconnect > 0 && IsWorthRetrying(reason.Kind) && reconnect < _services.ReconnectDelays.Count) Reconnect(reconnect + 1);
        else SetState(reason.Kind == FailureKind.Cancelled ? new SessionState.Idle() : reason);
    }

    /// <summary>Obnovuje jen spojení ztracené sítí. Po odmítnutém hesle nebo neověřeném Macu skončí a nechá
    /// rozhodnutí na uživateli.</summary>
    private void Reconnect(int number) =>
        Start(new SessionState.Reconnecting(number), _services.ReconnectDelays[number - 1], number);

    private static bool IsWorthRetrying(FailureKind failure) =>
        failure is FailureKind.Unreachable or FailureKind.TimedOut or FailureKind.Busy;

    /// <summary>Pojistka: k Macu jen šifrovaně a jen přihlášením, při kterém se Mac prokázal.</summary>
    private SessionState.Failed? Refusal(SessionInfo info) =>
        Profile.Kind == ProfileKind.Demo ? null
        : !info.IsEncrypted ? new(FailureKind.NotEncrypted)
        : !info.IsServerAuthenticated ? new(FailureKind.IdentityUnverifiable)
        : null;

    private static SessionState.Failed Translate(Exception error, bool isCancelled) => error switch
    {
        ConnectionFailedException failed => new(failed.Kind, string.IsNullOrEmpty(failed.Detail) ? null : failed.Detail),
        OperationCanceledException => new(isCancelled ? FailureKind.Cancelled : FailureKind.TimedOut),
        SocketException or IOException => new(FailureKind.Unreachable, error.Message),
        // Neznámá výjimka by v textu mohla nést cokoli, proto jen její druh.
        _ => new(FailureKind.ProtocolViolation, error.GetType().Name),
    };

    private void Adopt(IDesktopSession session)
    {
        // Odběr začne dřív, než se čte současný stav, aby mezi tím nic neuteklo.
        var attached = _attached = new(this, session);
        Layout = session.Layout;
        Cursor = session.Cursor;
        IsRemoteScreenLocked = false;
        var notice = Login.Commit();
        if (Profile.SharesClipboard && _services.Clipboard is { } clipboard)
        {
            attached.Clipboard = new(clipboard, session, _ui, _services.Time);
            attached.Clipboard.SetActive(_isActive);
        }
        if (_isSuspended) session.SetSuspended(true);
        attached.ShowDisplay(WantedDisplay());
        _ = WatchAsync(attached);
        SetState(new SessionState.Connected());
        if (_attached == attached) LayoutChanged?.Invoke(Layout);
        if (_attached == attached) CursorChanged?.Invoke(Cursor);
        if (_attached == attached && notice is not null) Notice?.Invoke(new(NoticeKind.Message, notice));
    }

    private async Task WatchAsync(Attachment attached)
    {
        SessionEnd end;
        try { end = await attached.Session.Completion.ConfigureAwait(false); }
        catch (Exception error) { end = new(EndKind.ProtocolViolation, error.GetType().Name); }
        _ui.Post(_ => SessionEnded(attached, end), null);
    }

    private void SessionEnded(Attachment attached, SessionEnd end)
    {
        if (_attached != attached) return;
        Detach();
        _ = DisposeQuietlyAsync(attached.Session);
        if (end.Kind == EndKind.ConnectionLost && _services.ReconnectDelays.Count > 0) Reconnect(1);
        else SetState(new SessionState.Ended(end));
    }

    private IDesktopSession? Detach()
    {
        if (_attached is not { } attached) return null;
        ReleaseInput();
        _attached = null;
        attached.Detach();
        return attached.Session;
    }

    /// <summary>Úklid běží mimo vlákno rozhraní, takže na něj smí rozhraní i synchronně počkat.</summary>
    private static Task DisposeQuietlyAsync(IDesktopSession session) => Task.Run(async () =>
    {
        try { await session.DisposeAsync().ConfigureAwait(false); }
        catch (Exception) { /* Relace už skončila, chyba při úklidu nic nemění. */ }
    });

    private void SetState(SessionState state)
    {
        if (State == state) return;
        State = state;
        StateChanged?.Invoke(state);
    }

    // Displeje

    /// <summary>Přepne displej; null ukáže všechny. Volba platí i po obnovení spojení.</summary>
    public void SelectDisplay(uint? display)
    {
        (_hasChosenDisplay, _chosenDisplay) = (true, display);
        ReleaseInput();
        _attached?.ShowDisplay(WantedDisplay());
    }

    /// <summary>Dokud si uživatel nevybere, ukazuje se jeden displej, ten hlavní.</summary>
    private uint? WantedDisplay()
    {
        var displays = Layout.AllDisplays;
        if (displays.Count < 2 || (_hasChosenDisplay && _chosenDisplay is null)) return null;
        if (_hasChosenDisplay && displays.Any(display => display.Id == _chosenDisplay)) return _chosenDisplay;
        return (displays.FirstOrDefault(display => display.IsMain) ?? displays[0]).Id;
    }

    // Vstup. Mimo připojenou relaci se zahodí.

    /// <summary>Událost z klávesnicového háčku. Bez fokusu a mimo připojenou relaci patří klávesy Windows.</summary>
    public KeyboardResult HandleKey(WindowsKeyEvent key)
    {
        if (!_isActive || !IsConnected) return KeyboardResult.NotOurs;
        var result = Keyboard.Handle(key);
        Send(result.Keys);
        if (result.Text is { } text) Session?.SendText(text);
        return result;
    }

    /// <param name="position">V pixelech obrazu podle současného <see cref="Layout"/>.</param>
    public void SendPointer(PixelPoint position, PointerButtons buttons)
    {
        if (IsConnected) Session?.SendPointer(position, buttons, Layout.Generation);
    }

    public void SendScroll(PixelPoint position, ScrollInput scroll)
    {
        if (IsConnected) Session?.SendScroll(position, scroll, Layout.Generation);
    }

    public void SendText(string text)
    {
        if (IsConnected && text.Length > 0) Session?.SendText(text);
    }

    /// <summary>Klávesová zkratka z nabídky, třeba pro kombinaci, kterou si nechávají Windows.</summary>
    /// <param name="usages">Kódy HID v pořadí stisku, pustí se obráceně.</param>
    public void SendShortcut(params ushort[] usages)
    {
        if (!IsConnected) return;
        ReleaseInput();
        _shortcut = usages;
        foreach (var usage in usages) Session?.SendKey(new(usage, KeyPhase.Down, null));
        _ = ReleaseLaterAsync(usages);
    }

    private async Task ReleaseLaterAsync(ushort[] usages)
    {
        // Zkratku puštěnou hned po stisku některé programy na Macu přehlédnou.
        await Task.Delay(TimeSpan.FromMilliseconds(75), _services.Time).ConfigureAwait(false);
        _ui.Post(_ => { if (_shortcut == usages) ReleaseShortcut(); }, null);
    }

    private void ReleaseShortcut()
    {
        foreach (var usage in _shortcut.Reverse()) Session?.SendKey(new(usage, KeyPhase.Up, null));
        _shortcut = [];
    }

    /// <summary>Pustí vše, co drží vzdálený počítač za stisknuté.</summary>
    public void ReleaseInput()
    {
        ReleaseShortcut();
        Send(Keyboard.ReleaseAll());
        Session?.ReleaseAll();
    }

    private void Send(IReadOnlyList<KeyInput> keys)
    {
        foreach (var key in keys) Session?.SendKey(key);
    }

    // Fokus a schované okno

    /// <summary>Okno relace získalo nebo ztratilo fokus. Volat i při zamčení Windows.</summary>
    /// <param name="heldKeys">Virtuální kódy kláves, které uživatel při získání fokusu už drží.</param>
    public void SetActive(bool active, IEnumerable<ushort>? heldKeys = null)
    {
        if (_isActive == active) return;
        _isActive = active;
        if (!active) ReleaseInput();
        else if (IsConnected) Send(Keyboard.Activate(heldKeys ?? []));
        _attached?.Clipboard?.SetActive(active);
    }

    /// <summary>Okno je schované: obraz se přestane posílat, spojení zůstane.</summary>
    public void SetSuspended(bool suspended)
    {
        if (_isSuspended == suspended) return;
        _isSuspended = suspended;
        if (suspended) ReleaseInput();
        Session?.SetSuspended(suspended);
    }

    /// <summary>Hlásí průběh jen do pokusu, kterému patří.</summary>
    private sealed class Progress(SessionController owner, CancellationTokenSource attempt) : IProgress<ConnectionPhase>
    {
        public void Report(ConnectionPhase value) => owner._ui.Post(_ =>
        {
            if (owner._attempt == attempt && owner.State is SessionState.Connecting) owner.SetState(new SessionState.Connecting(value));
        }, null);
    }

    /// <summary>Odběr událostí jedné relace: z vlákna jádra je převádí na vlákno rozhraní.</summary>
    private sealed class Attachment
    {
        private readonly SessionController _owner;
        private readonly Lock _gate = new();
        private DamageRegion _damage = new();
        private bool _isDamagePosted;
        private CursorState? _cursor;
        /// <summary>Sdělení na cestě do rozhraní; Mac jich smí poslat, kolik chce, ale čeká jich jen pár.</summary>
        private readonly List<SessionNotice> _notices = [];
        private const int MaximumNotices = 16;

        public Attachment(SessionController owner, IDesktopSession session)
        {
            _owner = owner;
            Session = session;
            session.LayoutChanged += OnLayout;
            session.PictureChanged += OnPicture;
            session.CursorChanged += OnCursor;
            session.Notice += OnNotice;
        }

        public IDesktopSession Session { get; }
        public ClipboardBridge? Clipboard { get; set; }
        /// <summary>O co jsme relaci naposledy požádali. Nová relace ukazuje všechny displeje.</summary>
        public uint? RequestedDisplay { get; private set; }

        public void ShowDisplay(uint? display)
        {
            if (display == RequestedDisplay) return;
            RequestedDisplay = display;
            Session.SelectDisplay(display);
        }

        public void Detach()
        {
            Session.LayoutChanged -= OnLayout;
            Session.PictureChanged -= OnPicture;
            Session.CursorChanged -= OnCursor;
            Session.Notice -= OnNotice;
            Clipboard?.Stop();
        }

        /// <summary>Událost, která čekala ve frontě, může přijít až po odpojení.</summary>
        private void Post(Action action) => _owner._ui.Post(_ => { if (_owner._attached == this) action(); }, null);

        private void OnLayout(DesktopLayout layout) => Post(() =>
        {
            // Událost z doby před převzetím relace; novější rozložení už známe.
            if (layout.Generation < _owner.Layout.Generation) return;
            _owner.Layout = layout;
            ShowDisplay(_owner.WantedDisplay());
            _owner.LayoutChanged?.Invoke(layout);
        });

        private void OnPicture(DamageRegion damage)
        {
            lock (_gate)
            {
                _damage.Add(damage);
                if (_isDamagePosted) return;
                _isDamagePosted = true;
            }
            Post(() =>
            {
                DamageRegion merged;
                lock (_gate)
                {
                    (merged, _damage) = (_damage, new());
                    _isDamagePosted = false;
                }
                _owner.PictureChanged?.Invoke(merged);
            });
        }

        private void OnCursor(CursorState cursor)
        {
            lock (_gate)
            {
                var isPosted = _cursor is not null;
                _cursor = cursor;
                if (isPosted) return;
            }
            Post(() =>
            {
                CursorState latest;
                lock (_gate) (latest, _cursor) = (_cursor!, null);
                _owner.Cursor = latest;
                _owner.CursorChanged?.Invoke(latest);
            });
        }

        private void OnNotice(SessionNotice notice)
        {
            // Pípnutí aplikace nijak neukazuje.
            if (notice.Kind == NoticeKind.Bell) return;
            lock (_gate)
            {
                var isPosted = _notices.Count > 0;
                // Ze stavů platí jen poslední.
                if (Subject(notice.Kind) is var subject and not 0) _notices.RemoveAll(waiting => Subject(waiting.Kind) == subject);
                else if (_notices.Count >= MaximumNotices) _notices.RemoveAt(_notices.FindIndex(waiting => Subject(waiting.Kind) == 0));
                _notices.Add(notice);
                if (isPosted) return;
            }
            Post(() =>
            {
                List<SessionNotice> waiting;
                lock (_gate)
                {
                    waiting = [.. _notices];
                    _notices.Clear();
                }
                foreach (var next in waiting)
                {
                    if (next.Kind is NoticeKind.RemoteScreenLocked or NoticeKind.RemoteScreenUnlocked)
                        _owner.IsRemoteScreenLocked = next.Kind == NoticeKind.RemoteScreenLocked;
                    _owner.Notice?.Invoke(next);
                }
            });

            static int Subject(NoticeKind kind) => kind switch
            {
                NoticeKind.RemoteScreenLocked or NoticeKind.RemoteScreenUnlocked => 1,
                NoticeKind.ControlDenied or NoticeKind.ControlAllowed => 2,
                NoticeKind.SecureInputOn or NoticeKind.SecureInputOff => 3,
                _ => 0,
            };
        }
    }
}
