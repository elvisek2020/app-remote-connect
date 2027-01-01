using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using RemoteApps.Kit;
using Rfb.Core.Desktop;

namespace RemoteApps.Rdp;

/// <summary>Co odchází do knihovny při startu, kromě hesla.</summary>
/// <param name="TrustedCertificate">SHA-256 certifikátu, kterému se smí věřit, i když ho systém nezná.</param>
/// <param name="AcceptsAnyCertificate">Uživatel u připojení zapnul „Neověřovat server“. NLA a šifrování platí dál.</param>
internal sealed record RdpLogin(
    Endpoint Server, string? Domain, string Username, DisplayRequest Display, uint KeyboardLayout, bool SharesClipboard, byte[]? TrustedCertificate,
    bool AcceptsAnyCertificate, RdpPreferences Preferences);

/// <summary>
/// Relace s Windows. Volání z knihovny přicházejí z jejího vlákna a nikdy dvě najednou; dokud neoznámí konec, drží si
/// relaci přes <see cref="GCHandle{T}"/>. Handle knihovny se používá jen pod <see cref="_gate"/>.
/// </summary>
internal sealed class RdpSession : IDesktopSession, IResizableDesktop, ILockKeys, IFolderSharing
{
    private static readonly TimeSpan ClipboardLimit = TimeSpan.FromSeconds(5);
    /// <summary>Knihovna se loučí nejvýš 1,5 s. Déle ji může zdržet jen ověřování certifikátu ve Windows.</summary>
    private static readonly TimeSpan CloseLimit = TimeSpan.FromSeconds(3);

    /// <summary>Toto vlákno právě obsluhuje událost relace, takže na její konec čekat nesmí.</summary>
    [ThreadStatic] private static bool t_isRaising;

    private readonly RdpLogin _login;
    private readonly Action? _onLoggedIn;
    private readonly Canvas _canvas = new();
    private readonly TaskCompletionSource<(RdpEnd Reason, string Detail)?> _started = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource<SessionEnd> _completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource _closed = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>Události smí chodit jen postupně, i ta po obnovení schovaného okna.</summary>
    private readonly Lock _events = new();
    private readonly Lock _gate = new();
    // Pod _gate:
    private readonly InputTranslator _translator = new();
    /// <summary>Žádosti v pořadí odeslání. I po vypršení zůstávají, aby opozdilou odpověď nedostala další.</summary>
    private readonly Queue<TaskCompletionSource<string?>> _clipboardRequests = [];
    private RdpHandle? _handle;
    private int _clipboardChange;
    private bool _hasRemoteText;
    private double _scale;
    private RdpStatistics _statistics;

    private volatile DesktopLayout _layout = DesktopLayout.Empty;
    private volatile CursorState _cursor = new(null, true);
    private volatile bool _isSuspended, _isEnded, _usesKerberos;

    /// <param name="onLoggedIn">Přihlášení prošlo, čeká se na první obraz. Volá se z vlákna knihovny.</param>
    public RdpSession(RdpLogin login, Action? onLoggedIn = null)
    {
        _login = login;
        _onLoggedIn = onLoggedIn;
        _translator.Scale = _scale = login.Display.ScalePercent / 100.0;
    }

    public SessionInfo Info => new(_login.Server.Host, _login.Server, IsEncrypted: true,
        // Certifikát ověřil systém, nebo uživatel, případně se uživatel ověření vzdal, a NLA je na něj navázané.
        IsServerAuthenticated: true, _usesKerberos ? "TLS, Kerberos" : "TLS, NTLM");
    public DesktopLayout Layout => _layout;
    public CursorState Cursor => _cursor;
    public Task<SessionEnd> Completion => _completion.Task;
    public PictureStatistics Statistics
    {
        get
        {
            var now = Measure();
            return new((long)now.ReceivedBytes, (long)now.Frames, now.Encoding switch { 1 => "běžný obraz", 2 => "grafický kanál", 3 => "H.264", _ => null });
        }
    }
    public FolderSharing SharedFolder => Measure().Folder switch { 1 => FolderSharing.Shared, 2 => FolderSharing.Failed, _ => FolderSharing.None };

    /// <summary>Null, když relace ukázala první obraz, jinak proč skončila dřív.</summary>
    internal Task<(RdpEnd Reason, string Detail)?> Started => _started.Task;
    /// <summary>Vlákno knihovny skončilo a relaci už nedrží.</summary>
    internal Task Closed => _closed.Task;
    /// <summary>SHA-256 certifikátu, který systém neověřil.</summary>
    internal byte[]? PresentedCertificate { get; private set; }

    public event Action<DesktopLayout>? LayoutChanged;
    public event Action<DamageRegion>? PictureChanged;
    public event Action<CursorState>? CursorChanged;
    /// <summary>Windows přes RDP žádná sdělení neposílají.</summary>
    public event Action<SessionNotice>? Notice { add { } remove { } }
    public event Action? RemoteClipboardChanged;

    // Začátek a konec

    public unsafe void Start(string password)
    {
        var context = new GCHandle<RdpSession>(this);
        var folder = _login.Preferences.SharedFolder ?? "";
        // Připnutá paměť se nepřesouvá, takže po sobě kopii hesla opravdu smaže.
        var length = new[] { _login.Server.Host, _login.Username, _login.Domain ?? "", password, folder }.Sum(Encoding.UTF8.GetByteCount) + 5;
        var text = GC.AllocateArray<byte>(length, pinned: true);
        try
        {
            var end = (byte*)Unsafe.AsPointer(ref MemoryMarshal.GetArrayDataReference(text));
            var options = new RdpOptions
            {
                Host = Append(_login.Server.Host, ref end),
                Port = _login.Server.Port,
                Username = Append(_login.Username, ref end),
                Domain = Append(_login.Domain ?? "", ref end),
                Password = Append(password, ref end),
                Width = (ushort)_login.Display.Pixels.Width,
                Height = (ushort)_login.Display.Pixels.Height,
                ScalePercent = (uint)_login.Display.ScalePercent,
                KeyboardLayout = _login.KeyboardLayout,
                Clipboard = _login.SharesClipboard ? (byte)1 : (byte)0,
                Graphics = (uint)_login.Preferences.Graphics,
                SharedFolder = Append(folder, ref end),
            };
            // Vlákno knihovny může skončit dřív, než se handle uloží. Zámek ho zdrží.
            lock (_gate)
            {
                _handle = Native.Start(&options, Callbacks(GCHandle<RdpSession>.ToIntPtr(context)));
                if (!_handle.IsInvalid) return;
            }
            throw new InvalidOperationException("Knihovna RDP relaci nespustila.");
        }
        catch
        {
            // Bez relace žádné volání nepřijde.
            context.Dispose();
            _closed.TrySetResult();
            throw;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(text);
        }

        static byte* Append(string value, ref byte* end)
        {
            var start = end;
            var capacity = Encoding.UTF8.GetByteCount(value);
            end += Encoding.UTF8.GetBytes(value, new Span<byte>(start, capacity)) + 1;
            return start;
        }
    }

    /// <summary>Ukončí relaci; platí první důvod. Na nic nečeká, takže ji smí volat kdokoli, i obsluha události.</summary>
    private void Finish(SessionEnd end)
    {
        RdpHandle? handle;
        TaskCompletionSource<string?>[] requests;
        lock (_gate)
        {
            if (_isEnded) return;
            _isEnded = true;
            // Puštění kláves odejde ještě před rozloučením.
            Send(_translator.ReleaseAll());
            Measure();
            (handle, _handle) = (_handle, null);
            requests = [.. _clipboardRequests];
            _clipboardRequests.Clear();
        }
        handle?.Dispose();
        foreach (var request in requests) request.TrySetResult(null);
        _started.TrySetResult((RdpEnd.ClosedLocally, ""));
        _completion.TrySetResult(end);
    }

    /// <summary>Hotové je, až když se knihovna rozloučí se serverem. Z obsluhy události se na to nečeká.</summary>
    public ValueTask DisposeAsync()
    {
        Finish(new(EndKind.UserInitiated));
        return t_isRaising || _closed.Task.IsCompleted ? ValueTask.CompletedTask : new(Task.WhenAny(_closed.Task, Task.Delay(CloseLimit)));
    }

    /// <summary>Obnovovat má smysl jen spojení ztracené sítí.</summary>
    internal static SessionEnd EndOf(RdpEnd reason, string detail) => new(reason switch
    {
        RdpEnd.ClosedLocally => EndKind.UserInitiated,
        RdpEnd.ClosedByServer => EndKind.RemoteClosed,
        RdpEnd.ConnectionLost or RdpEnd.Unreachable or RdpEnd.TimedOut => EndKind.ConnectionLost,
        _ when RedirectionTarget(reason, detail) is not null => EndKind.Redirected,
        _ => EndKind.ProtocolViolation,
    }, RedirectionTarget(reason, detail) ?? (detail.Length == 0 ? null : detail));

    /// <summary>Kam server klienta posílá, nebo null, když jde o něco jiného. Vlastní číslo pro to knihovna nemá; text je
    /// v rdp/core/src/outcome.rs a že sedí, hlídá test.</summary>
    internal static string? RedirectionTarget(RdpEnd reason, string detail)
    {
        const string start = "Server připojení předává jinému počítači (";
        if (reason != RdpEnd.Failed || !detail.StartsWith(start, StringComparison.Ordinal)) return null;
        var end = detail.IndexOf("). ", StringComparison.Ordinal);
        return end < 0 ? detail : $"Cíl: {detail[start.Length..end]}";
    }

    // Obraz

    public void ReadPicture(PictureReader reader) => _canvas.Read(reader);

    /// <summary>Po konci relace vrací, co platilo naposledy.</summary>
    private RdpStatistics Measure()
    {
        lock (_gate)
        {
            if (_handle is { IsInvalid: false } handle) Native.Statistics(handle, out _statistics);
            return _statistics;
        }
    }

    /// <summary>Plocha Windows je jeden displej, i když jich vzdálený počítač má víc.</summary>
    public void SelectDisplay(uint? display) { }

    public void Resize(DisplayRequest display)
    {
        var next = display.Normalized();
        lock (_gate)
        {
            if (_handle is null) return;
            _translator.Scale = _scale = next.ScalePercent / 100.0;
            Native.Resize(_handle, (ushort)next.Pixels.Width, (ushort)next.Pixels.Height, (uint)next.ScalePercent);
        }
    }

    /// <summary>Server o schovaném okně neví a obraz posílá dál; jen se neohlašuje. Po návratu se ohlásí celý.</summary>
    public void SetSuspended(bool suspended)
    {
        if (_isSuspended == suspended) return;
        _isSuspended = suspended;
        if (!suspended) Task.Run(() => Raise(() => PictureChanged?.Invoke(new([new(_layout.Size)]))));
    }

    // Vstup

    public void SendPointer(PixelPoint position, PointerButtons buttons, int layoutGeneration) =>
        Translate(translator => translator.Pointer(Clamped(position), buttons), layoutGeneration);

    public void SendScroll(PixelPoint position, ScrollInput scroll, int layoutGeneration) =>
        Translate(translator => translator.Scroll(Clamped(position), scroll), layoutGeneration);

    public void SendKey(KeyInput key) => Translate(translator => translator.Key(key));
    public void SendText(string text) => Translate(_ => InputTranslator.Text(text));
    public void ReleaseAll() => Translate(translator => translator.ReleaseAll());

    public void SynchronizeLocks(bool capsLock, bool numLock, bool scrollLock) => Translate(translator =>
    {
        Native.SynchronizeLocks(_handle!, scrollLock, numLock, capsLock);
        return translator.PressHeldAgain();
    });

    private PixelPoint Clamped(PixelPoint position) =>
        new(Math.Clamp(position.X, 0, Math.Max(0, _layout.Size.Width - 1)), Math.Clamp(position.Y, 0, Math.Max(0, _layout.Size.Height - 1)));

    private void Translate(Func<InputTranslator, IReadOnlyList<RdpInput>> translate, int? layoutGeneration = null)
    {
        lock (_gate)
        {
            if (_handle is null || (layoutGeneration is { } generation && generation != _layout.Generation)) return;
            Send(translate(_translator));
        }
    }

    private void Send(IReadOnlyList<RdpInput> steps)
    {
        if (_handle is not { IsInvalid: false } handle) return;
        foreach (var step in steps)
        {
            switch (step)
            {
                case RdpInput.Key key: Native.Key(handle, key.Code.Code, key.Code.IsExtended, key.IsDown); break;
                case RdpInput.Pause: Native.Pause(handle); break;
                case RdpInput.Unicode character: Native.Unicode(handle, character.Unit, character.IsDown); break;
                case RdpInput.Mouse mouse: Native.Mouse(handle, mouse.Flags, mouse.Wheel, mouse.X, mouse.Y); break;
                default: throw new UnreachableException();
            }
        }
    }

    // Schránka

    /// <summary>Text, který Windows naposledy nabídly. Null, když žádný není, nepřišel včas, nebo se mezitím zkopírovalo
    /// něco jiného, třeba heslo.</summary>
    public async Task<ClipboardText?> FetchClipboardAsync(CancellationToken cancellation = default)
    {
        var answer = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        int change;
        lock (_gate)
        {
            if (_handle is null || !_hasRemoteText) return null;
            change = _clipboardChange;
            _clipboardRequests.Enqueue(answer);
            Native.RequestClipboard(_handle);
        }
        string? text;
        try { text = await answer.Task.WaitAsync(ClipboardLimit, cancellation).ConfigureAwait(false); }
        catch (TimeoutException) { return null; }
        lock (_gate) return text is not null && change == _clipboardChange ? new(text, IsConfidential: false) : null;
    }

    /// <summary>Windows si text stáhnou, až ho bude chtít některý program. Označit ho jako tajný knihovna neumí, takový
    /// proto zůstane tady.</summary>
    public void SendClipboard(ClipboardText text)
    {
        if (!_login.SharesClipboard || text is { IsConfidential: true } or { Text: "" }) return;
        var bytes = Encoding.UTF8.GetBytes(text.Text);
        lock (_gate)
            if (_handle is not null) Native.OfferClipboard(_handle, bytes, (nuint)bytes.Length);
    }

    // Volání z vlákna knihovny. Výjimka do ní nesmí projít, ukončila by celou aplikaci.

    private void Raise(Action notify)
    {
        lock (_events)
        {
            if (_isEnded) return;
            t_isRaising = true;
            try { notify(); }
            finally { t_isRaising = false; }
        }
    }

    private void Fail(Exception error)
    {
        _started.TrySetResult((RdpEnd.Failed, error.GetType().Name));
        Finish(new(EndKind.ProtocolViolation, error.GetType().Name));
    }

    private void Present()
    {
        if (_canvas.Present() is not var (size, damage)) return;
        double scale;
        lock (_gate) scale = _scale;
        if (_layout.Size != size || _layout.Displays[0].Scale != scale)
        {
            RemoteDisplay[] displays = [new(1, _login.Server.Host, new(size), scale, IsMain: true)];
            _layout = new(_layout.Generation + 1, size, displays, displays);
            Raise(() => LayoutChanged?.Invoke(_layout));
        }
        if (!_isSuspended) Raise(() => PictureChanged?.Invoke(damage));
        _started.TrySetResult(null);
    }

    private void SetCursor(CursorState cursor)
    {
        _cursor = cursor;
        Raise(() => CursorChanged?.Invoke(cursor));
    }

    /// <summary>RGBA bez vynásobené průhlednosti na BGRA s vynásobenou.</summary>
    internal static CursorImage? CursorOf(ReadOnlySpan<byte> rgba, int width, int height, int x, int y)
    {
        if (width == 0 || height == 0 || rgba.Length < width * height * 4) return null;
        var bgra = new byte[width * height * 4];
        for (var i = 0; i < bgra.Length; i += 4)
        {
            int alpha = rgba[i + 3];
            bgra[i] = (byte)(rgba[i + 2] * alpha / 255);
            bgra[i + 1] = (byte)(rgba[i + 1] * alpha / 255);
            bgra[i + 2] = (byte)(rgba[i] * alpha / 255);
            bgra[i + 3] = (byte)alpha;
        }
        return new(width, height, Math.Min(x, width - 1), Math.Min(y, height - 1), bgra);
    }

    private void ReceiveClipboardOffer(bool hasText)
    {
        lock (_gate)
        {
            _clipboardChange++;
            _hasRemoteText = hasText;
        }
        // Nabídka bez textu jen zneplatní předchozí. Důvod, třeba správce hesel, se dál nepředává.
        if (hasText) Raise(() => RemoteClipboardChanged?.Invoke());
    }

    /// <summary>Odpověď patří nejstarší žádosti.</summary>
    private void ReceiveClipboard(string? text)
    {
        TaskCompletionSource<string?>? request;
        lock (_gate) _clipboardRequests.TryDequeue(out request);
        request?.TrySetResult(text);
    }

    private static RdpSession Of(nint context) => GCHandle<RdpSession>.FromIntPtr(context).Target;
    private static unsafe string Text(byte* bytes, nuint length) => bytes is null ? "" : Encoding.UTF8.GetString(new ReadOnlySpan<byte>(bytes, checked((int)length)));

    private static unsafe RdpCallbacks Callbacks(nint context) => new()
    {
        Context = context,
        Certificate = &OnCertificate,
        Connected = &OnConnected,
        DesktopSize = &OnDesktopSize,
        Update = &OnUpdate,
        Present = &OnPresent,
        PointerImage = &OnPointerImage,
        PointerVisible = &OnPointerVisible,
        PointerPosition = &OnPointerPosition,
        ClipboardOffer = &OnClipboardOffer,
        ClipboardText = &OnClipboardText,
        Closed = &OnClosed,
    };

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static unsafe byte OnCertificate(nint context, byte* der, nuint length)
    {
        var session = Of(context);
        try
        {
            var digest = SHA256.HashData(new ReadOnlySpan<byte>(der, checked((int)length)));
            session.PresentedCertificate = digest;
            return session._login.AcceptsAnyCertificate || session._login.TrustedCertificate is { } trusted && trusted.AsSpan().SequenceEqual(digest) ? (byte)1 : (byte)0;
        }
        catch (Exception error)
        {
            session.Fail(error);
            return 0;
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void OnConnected(nint context, byte kerberos)
    {
        var session = Of(context);
        try
        {
            session._usesKerberos = kerberos != 0;
            session.Raise(() => session._onLoggedIn?.Invoke());
        }
        catch (Exception error) { session.Fail(error); }
    }

    /// <summary>Velikost se hlásí až s obrazem, který ji má.</summary>
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void OnDesktopSize(nint context, ushort width, ushort height) { }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static unsafe void OnUpdate(nint context, uint* pixels, ushort width, ushort height, ushort left, ushort top, ushort columns, ushort rows)
    {
        var session = Of(context);
        try
        {
            if (!session._isEnded) session._canvas.Update(new(pixels, checked(columns * rows)), new(width, height), new(left, top, columns, rows));
        }
        catch (Exception error) { session.Fail(error); }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static byte OnPresent(nint context)
    {
        var session = Of(context);
        try { if (!session._isEnded) session.Present(); }
        catch (Exception error) { session.Fail(error); }
        return 1;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static unsafe void OnPointerImage(nint context, byte* rgba, nuint length, ushort width, ushort height, ushort x, ushort y)
    {
        var session = Of(context);
        try
        {
            var image = CursorOf(rgba is null ? default : new(rgba, checked((int)length)), width, height, x, y);
            session.SetCursor(session._cursor with { Image = image, RemotePosition = null });
        }
        catch (Exception error) { session.Fail(error); }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void OnPointerVisible(nint context, byte visible)
    {
        var session = Of(context);
        try { if (session._cursor.IsVisible != (visible != 0)) session.SetCursor(session._cursor with { IsVisible = visible != 0, RemotePosition = null }); }
        catch (Exception error) { session.Fail(error); }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void OnPointerPosition(nint context, ushort x, ushort y)
    {
        var session = Of(context);
        try { session.SetCursor(session._cursor with { RemotePosition = new(x, y) }); }
        catch (Exception error) { session.Fail(error); }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void OnClipboardOffer(nint context, byte hasText)
    {
        var session = Of(context);
        try { session.ReceiveClipboardOffer(hasText != 0); }
        catch (Exception error) { session.Fail(error); }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static unsafe void OnClipboardText(nint context, byte* utf8, nuint length)
    {
        var session = Of(context);
        try { session.ReceiveClipboard(utf8 is null ? null : Text(utf8, length)); }
        catch (Exception error) { session.Fail(error); }
    }

    /// <summary>Poslední volání: pouští odkaz, který si vlákno knihovny drželo.</summary>
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static unsafe void OnClosed(nint context, int reason, byte* detail, nuint length)
    {
        var handle = GCHandle<RdpSession>.FromIntPtr(context);
        var session = handle.Target;
        try
        {
            handle.Dispose();
            var end = ((RdpEnd)reason, Text(detail, length));
            session._started.TrySetResult(end);
            session.Finish(EndOf(end.Item1, end.Item2));
        }
        catch (Exception error) { session.Fail(error); }
        finally { session._closed.TrySetResult(); }
    }
}
