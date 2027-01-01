using Rfb.Core.Desktop;

namespace RemoteApps.Kit;

/// <summary>Zapnuté zámky klávesnice.</summary>
public readonly record struct LockState(bool CapsLock, bool NumLock, bool ScrollLock);

/// <summary>Co relace potřebuje zvenčí.</summary>
/// <param name="Ui">Vlákno rozhraní. Chodí na něm všechny události a volají se z něj všechny metody.</param>
public sealed record SessionServices(SessionConnector Connector, ISecretStore Secrets, SynchronizationContext Ui)
{
    internal static readonly IReadOnlyList<TimeSpan> StandardDelays = [.. new[] { 1, 2, 4, 8, 15, 15 }.Select(seconds => TimeSpan.FromSeconds(seconds))];

    /// <summary>Přístupové údaje. Bez nich se každé připojení přihlašuje vlastním účtem.</summary>
    public LoginStore? Logins { get; init; }
    /// <inheritdoc cref="LoginBroker.IsTemporary"/>
    public bool IsTemporary { get; init; }
    /// <summary>Null znamená, že se schránka nesdílí.</summary>
    public ILocalClipboard? Clipboard { get; init; }
    /// <summary>Co která klávesa píše. Bez něj fungují jen zkratky a klávesy, které nepíšou. Vzdálené Windows ho nepotřebují.</summary>
    public KeyTextSource? KeyText { get; init; }
    /// <summary>Rozložení klávesnice (KLID) pro vzdálené Windows. Volá se ve vlákně rozhraní, kterému rozložení patří.</summary>
    public Func<uint>? KeyboardLayout { get; init; }
    /// <summary>Současný stav zámků podle `GetKeyState`. Volá se ve vlákně rozhraní.</summary>
    public Func<LockState>? Locks { get; init; }
    public TimeProvider Time { get; init; } = TimeProvider.System;
    /// <summary>Prodlevy před pokusy o obnovení spojení; jejich počet je počet pokusů.</summary>
    public IReadOnlyList<TimeSpan> ReconnectDelays { get; init; } = StandardDelays;
}

/// <summary>Jedno připojení k ploše od otázky na heslo po odpojení: stav pro obrazovku, vstup a obnovování spojení.</summary>
public sealed class SessionController : RemoteConnection<IDesktopSession>
{
    /// <summary>Jak dlouho se nesmí okno měnit, než se podle něj změní vzdálená plocha.</summary>
    internal static readonly TimeSpan ResizeDelay = TimeSpan.FromMilliseconds(400);

    private readonly SessionServices _services;
    private Attachment? _attached;
    private bool _isActive;
    private bool _isSuspended;
    private bool _hasChosenDisplay;
    private uint? _chosenDisplay;
    /// <summary>Plocha podle okna a plocha, o kterou jsme vzdálený systém naposledy požádali.</summary>
    private DisplayRequest? _display, _requestedDisplay;
    private int _displayChanges;
    private long _connectedAt;
    /// <summary>V tomhle spojení už se žádalo o jinou velikost plochy.</summary>
    private bool _hasResized;
    /// <summary>Klávesy zkratky z nabídky, které se ještě nepustily.</summary>
    private ushort[] _shortcut = [];

    /// <exception cref="ArgumentException">Terminál patří do <see cref="TerminalController"/>, odkaz do prohlížeče.</exception>
    public SessionController(ConnectionProfile profile, SessionServices services)
        : base(profile, new(profile, services.Secrets, services.Ui, logins: services.Logins, isTemporary: services.IsTemporary), services.Ui, services.Time, services.ReconnectDelays)
    {
        if (profile.Kind is not (ProfileKind.MacScreenSharing or ProfileKind.Windows)) throw new ArgumentException("Tohle připojení nemá plochu.", nameof(profile));
        _services = services;
        Keyboard = new(services.KeyText) { IsRemoteWindows = profile.Kind == ProfileKind.Windows };
    }

    /// <summary>Kvůli nastavení <see cref="KeyboardMapper.Mapping"/>; události patří do <see cref="HandleKey"/>.</summary>
    public KeyboardMapper Keyboard { get; }

    /// <summary>Běžící relace, jinak null. Čte se z ní obraz (<see cref="IDesktopSession.ReadPicture"/>).</summary>
    public IDesktopSession? Session => _attached?.Session;
    public SessionInfo? Info => Session?.Info;
    /// <summary>Po odpojení zůstává poslední známé, aby na obrazovce zůstal poslední obraz.</summary>
    public DesktopLayout Layout { get; private set; } = DesktopLayout.Empty;
    public CursorState Cursor { get; private set; } = new(null, true);
    public bool IsRemoteScreenLocked { get; private set; }
    /// <summary>Displej, který se ukazuje; null znamená všechny.</summary>
    public uint? SelectedDisplay => _attached?.RequestedDisplay;

    private bool IsConnected => State is SessionState.Connected && _attached is not null;

    /// <summary>Nové rozložení i po každém připojení. Celý obraz je potřeba překreslit.</summary>
    public event Action<DesktopLayout>? LayoutChanged;
    /// <summary>Změny obrazu, sloučené podle toho, jak rychle je rozhraní stíhá odebírat.</summary>
    public event Action<DamageRegion>? PictureChanged;
    public event Action<CursorState>? CursorChanged;

    // Připojení

    private protected override bool HasSession => _attached is not null;

    private protected override Func<IProgress<ConnectionPhase>, CancellationToken, Task<IDesktopSession>> PrepareToOpen(ISessionPrompts prompts)
    {
        _requestedDisplay = _display;
        var request = new ConnectRequest(Resolved, prompts, _display, _services.KeyboardLayout?.Invoke() ?? 0);
        return (progress, cancellation) => _services.Connector(request, progress, cancellation);
    }

    /// <summary>Pojistka: jen šifrovaně a jen k počítači, který se prokázal.</summary>
    private protected override SessionState.Failed? Refusal(IDesktopSession session) =>
        !session.Info.IsEncrypted ? new(FailureKind.NotEncrypted)
        : !session.Info.IsServerAuthenticated ? new(FailureKind.IdentityUnverifiable)
        : null;

    private protected override void Adopt(IDesktopSession session)
    {
        // Odběr začne dřív, než se čte současný stav, aby mezi tím nic neuteklo.
        var attached = _attached = new(this, session);
        (_connectedAt, _hasResized) = (Time.GetTimestamp(), false);
        Layout = session.Layout;
        Cursor = session.Cursor;
        IsRemoteScreenLocked = false;
        var notice = Login.Commit();
        if (Profile.SharesClipboard && _services.Clipboard is { } clipboard)
        {
            attached.Clipboard = new(clipboard, session, Ui, Time);
            attached.Clipboard.SetActive(_isActive);
        }
        if (_isSuspended) session.SetSuspended(true);
        attached.ShowDisplay(WantedDisplay());
        // Okno se mohlo změnit, zatímco se připojovalo.
        FitDisplay();
        _ = WatchAsync(attached);
        SetState(new SessionState.Connected());
        if (_attached == attached && _isActive) SynchronizeLocks();
        if (_attached == attached) LayoutChanged?.Invoke(Layout);
        if (_attached == attached) CursorChanged?.Invoke(Cursor);
        if (_attached == attached && notice is not null) Tell(new(NoticeKind.Message, notice));
    }

    private async Task WatchAsync(Attachment attached)
    {
        SessionEnd end;
        try { end = await attached.Session.Completion.ConfigureAwait(false); }
        catch (Exception error) { end = new(EndKind.ProtocolViolation, error.GetType().Name); }
        Ui.Post(_ => SessionEnded(attached, end), null);
    }

    private void SessionEnded(Attachment attached, SessionEnd end)
    {
        if (_attached != attached) return;
        DetachSession();
        _ = DisposeQuietlyAsync(attached.Session);
        // Relace, která se vždycky hned rozbije, se nesmí obnovovat donekonečna. Server, který velikost plochy neumí změnit za běhu,
        // ale kvůli ní spojení končí bez udání důvodu a to není porucha.
        if (Time.GetElapsedTime(_connectedAt) > TerminalController.StableAfter || _hasResized && string.IsNullOrEmpty(end.Detail)) ForgetReconnects();
        if (end.Kind == EndKind.ConnectionLost && CanReconnect) Reconnect();
        else SetState(new SessionState.Ended(end));
    }

    private protected override IDesktopSession? DetachSession()
    {
        if (_attached is not { } attached) return null;
        ReleaseInput();
        _attached = null;
        attached.Detach();
        return attached.Session;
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

    /// <summary>Velikost obrazu v okně. Vzdálené Windows se jí přizpůsobí, až se okno přestane měnit; Mac ne.
    /// Volat i před <see cref="RemoteConnection{TSession}.Connect"/>, aby plocha rovnou vznikla správně velká.</summary>
    public void SetDisplay(DisplayRequest display)
    {
        // Minimalizované nebo teprve vznikající okno plochu nemění.
        if (Math.Min(display.Pixels.Width, display.Pixels.Height) < 50) return;
        var fitting = new DisplayRequest(
            new(Math.Clamp(display.Pixels.Width, 200, 8192) & ~1, Math.Clamp(display.Pixels.Height, 200, 8192)), Math.Clamp(display.ScalePercent, 100, 500));
        if (_display == fitting) return;
        _display = fitting;
        FitDisplay();
    }

    private void FitDisplay()
    {
        var change = ++_displayChanges;
        if (_display != _requestedDisplay && _attached is { Session: IResizableDesktop } attached) _ = ResizeLaterAsync(attached, change);
    }

    private async Task ResizeLaterAsync(Attachment attached, int change)
    {
        await Task.Delay(ResizeDelay, Time).ConfigureAwait(false);
        Ui.Post(_ =>
        {
            if (_attached != attached || change != _displayChanges || _display is not { } display) return;
            _requestedDisplay = display;
            _hasResized = true;
            ((IResizableDesktop)attached.Session).Resize(display);
        }, null);
    }

    // Vstup. Mimo připojenou relaci se zahodí.

    /// <summary>Událost z klávesnicového háčku. Bez fokusu a mimo připojenou relaci patří klávesy Windows.</summary>
    public KeyboardResult HandleKey(WindowsKeyEvent key)
    {
        if (!_isActive || !IsConnected) return KeyboardResult.NotOurs;
        var result = Keyboard.Handle(key);
        Send(result.Keys);
        if (result.Text is { } text) Session?.SendText(text);
        // Až po návratu z háčku; do té doby Windows o klávese nevědí.
        if (result.ChangesLocks) Ui.Post(_ => { if (_isActive) SynchronizeLocks(); }, null);
        return result;
    }

    private void SynchronizeLocks()
    {
        if (IsConnected && Session is ILockKeys remote && _services.Locks?.Invoke() is { } locks)
            remote.SynchronizeLocks(locks.CapsLock, locks.NumLock, locks.ScrollLock);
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
        // Zkratku puštěnou hned po stisku některé programy přehlédnou.
        await Task.Delay(TimeSpan.FromMilliseconds(75), Time).ConfigureAwait(false);
        Ui.Post(_ => { if (_shortcut == usages) ReleaseShortcut(); }, null);
    }

    private void ReleaseShortcut()
    {
        foreach (var usage in _shortcut.Reverse()) Session?.SendKey(new(usage, KeyPhase.Up, null));
        _shortcut = [];
    }

    /// <summary>Pustí vše, co drží vzdálený počítač za stisknuté.</summary>
    public void ReleaseInput()
    {
        if (Keyboard.IsRemoteWindows)
        {
            // Uvolnění samotného Alt nebo klávesy Windows by otevřelo nabídku. Relace to pozná jen tehdy, když pouští všechno sama.
            _shortcut = [];
            Keyboard.ReleaseAll();
            Session?.ReleaseAll();
            return;
        }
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
        else if (IsConnected)
        {
            // Zámky první: Windows při jejich nastavení pustí modifikátory.
            SynchronizeLocks();
            Send(Keyboard.Activate(heldKeys ?? []));
        }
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
        private void Post(Action action) => _owner.Ui.Post(_ => { if (_owner._attached == this) action(); }, null);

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
                    _owner.Tell(next);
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
