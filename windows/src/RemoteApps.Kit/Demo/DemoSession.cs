using System.Globalization;
using System.Runtime.InteropServices;
using System.Threading.Channels;
using Rfb.Core.Desktop;

namespace RemoteApps.Kit;

/// <summary>
/// Ukázka bez sítě: malovaná plocha se dvěma displeji, na které je vidět, co aplikace posílá. Text se píše do
/// okna, ⌘C ho zkopíruje do vzdálené schránky, ⌘V vloží.
/// </summary>
public sealed class DemoSession : IDesktopSession
{
    private const uint Ink = 0x1D1D1F, Paper = 0xFFFFFF, Muted = 0x6E6E73, Accent = 0x0A84FF, Bar = 0xE8E8ED;
    private static readonly RemoteDisplay Main = new(1, "Vestavěný displej", new(0, 0, 1920, 1200), 2, true);
    private static readonly RemoteDisplay External = new(2, "Externí displej", new(1920, 0, 1600, 900), 1, false);
    private static readonly PixelSize Desktop = new(3520, 1200);
    private static readonly PixelRect Window = new(160, 140, 1600, 640);
    private static readonly PixelRect Track = new(0, 1000, 1920, 160);
    private const int LineLength = 86, LineCount = 11;

    private readonly TimeProvider _time;
    /// <summary>Vstup i časovač řadí práci sem; události tak chodí postupně z jednoho místa.</summary>
    private readonly Channel<Action> _work = Channel.CreateUnbounded<Action>(new() { SingleReader = true });
    private readonly TaskCompletionSource<SessionEnd> _completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly DemoCanvas _canvas = new(Desktop);
    private readonly Lock _picture = new();
    private readonly HashSet<ushort> _held = [];
    private readonly ITimer _timer;
    private volatile DesktopLayout _layout = new(1, Desktop, [Main, External], [Main, External]);
    private volatile bool _isSuspended;
    private volatile ClipboardText? _clipboard;
    private int _isTickQueued;
    // Dál už jen z pracovní smyčky.
    private PixelRect _view = new(Desktop);
    private string _text = "";
    private string _status = "Piš, klikej a zkoušej zkratky.";
    private PointerButtons _buttons;
    private int _clicks;
    private int _frame;

    public DemoSession(TimeProvider? time = null)
    {
        _time = time ?? TimeProvider.System;
        PaintDesktop();
        _ = RunAsync();
        var interval = TimeSpan.FromMilliseconds(33);
        _timer = _time.CreateTimer(_ => QueueTick(), null, interval, interval);
    }

    /// <summary>Konektor pro profil <see cref="ProfileKind.Demo"/>.</summary>
    public static async Task<IDesktopSession> ConnectAsync(
        ConnectionProfile profile, CredentialProvider credentials, IProgress<ConnectionPhase> progress, CancellationToken cancellation)
    {
        foreach (var phase in new[] { ConnectionPhase.ReachingHost, ConnectionPhase.Authenticating, ConnectionPhase.PreparingDisplays })
        {
            progress.Report(phase);
            await Task.Delay(150, cancellation).ConfigureAwait(false);
        }
        return new DemoSession();
    }

    public SessionInfo Info { get; } = new("Ukázkový Mac", new("ukazka", 0), true, true, "Ukázka bez sítě");
    public DesktopLayout Layout => _layout;
    public CursorState Cursor { get; } = new(Arrow(), true);
    public Task<SessionEnd> Completion => _completion.Task;

    public event Action<DesktopLayout>? LayoutChanged;
    public event Action<DamageRegion>? PictureChanged;
    // Ukázka má kurzor pořád stejný a nic nehlásí.
    public event Action<CursorState>? CursorChanged { add { } remove { } }
    public event Action<SessionNotice>? Notice { add { } remove { } }
    public event Action? RemoteClipboardChanged;

    public void ReadPicture(PictureReader reader)
    {
        lock (_picture)
        {
            var stride = Desktop.Width * 4;
            reader(_canvas.Bytes[(_view.Y * stride + _view.X * 4)..], stride, _view.Size);
        }
    }

    public void SendPointer(PixelPoint position, PointerButtons buttons, int layoutGeneration) => Queue(() =>
    {
        if (layoutGeneration != _layout.Generation) return;
        int x = _view.X + (int)Math.Clamp(position.X, 0, _view.Width - 1), y = _view.Y + (int)Math.Clamp(position.Y, 0, _view.Height - 1);
        var pressed = buttons & ~_buttons;
        var isDragging = buttons != 0 && pressed == 0;
        _buttons = buttons;
        if (buttons == 0) return;
        var color = (buttons & PointerButtons.Right) != 0 ? 0xFF453Au : (buttons & PointerButtons.Middle) != 0 ? 0x30D158u : Accent;
        var radius = isDragging ? 4 : 14;
        // Napřed stav: překreslí okno i se značkou, která by v něm už byla.
        if (pressed != 0) ShowStatus($"Klik č. {++_clicks}: {pressed} na {x}, {y}");
        Paint(new(x - radius, y - radius, 2 * radius + 1, 2 * radius + 1), () => _canvas.Disc(x, y, radius, color));
    });

    public void SendScroll(PixelPoint position, ScrollInput scroll, int layoutGeneration) => Queue(() =>
    {
        if (layoutGeneration == _layout.Generation)
            ShowStatus(string.Create(CultureInfo.InvariantCulture, $"Posun: {scroll.DeltaX + 0.0:0.##}, {scroll.DeltaY + 0.0:0.##} {(scroll.IsPrecise ? "px" : "zoubků")}"));
    });

    public void SendKey(KeyInput key) => Queue(() =>
    {
        if (key.Phase == KeyPhase.Up)
        {
            _held.Remove(key.Usage);
            return;
        }
        _held.Add(key.Usage);
        ShowStatus("Klávesy: " + string.Join(" + ", _held.OrderByDescending(IsModifier).Select(usage => KeyName(usage, usage == key.Usage ? key.Characters : null))));
        if (IsModifier(key.Usage)) return;
        if (_held.Overlaps([KeyUsage.LeftCommand, KeyUsage.RightCommand]))
        {
            if (key.Usage == 0x06 && _text.Length > 0)
            {
                _clipboard = new(_text, false);
                RemoteClipboardChanged?.Invoke();
            }
            else if (key.Usage == 0x19 && _clipboard is { } clipboard)
            {
                Type(clipboard.Text);
            }
            return;
        }
        if (_held.Overlaps([KeyUsage.LeftControl, KeyUsage.RightControl])) return;
        switch (key.Usage)
        {
            case KeyUsage.Enter or KeyUsage.KeypadEnter: Type("\n"); break;
            case KeyUsage.Tab: Type("    "); break;
            case 0x2A when _text.Length > 0:
                _text = new StringInfo(_text) is { LengthInTextElements: > 1 } text ? text.SubstringByTextElements(0, text.LengthInTextElements - 1) : "";
                PaintWindow();
                break;
            default: Type(key.Characters ?? ""); break;
        }
    });

    public void SendText(string text) => Queue(() => Type(text));

    public void ReleaseAll() => Queue(() =>
    {
        _held.Clear();
        _buttons = 0;
    });

    public void SelectDisplay(uint? display) => Queue(() =>
    {
        var all = _layout.AllDisplays;
        var shown = all.FirstOrDefault(candidate => candidate.Id == display);
        lock (_picture) _view = shown?.Frame ?? new(Desktop);
        _layout = new(_layout.Generation + 1, _view.Size, shown is null ? all : [shown with { Frame = new(_view.Size) }], all);
        LayoutChanged?.Invoke(_layout);
        PictureChanged?.Invoke(new([new(_view.Size)]));
    });

    public void SetSuspended(bool suspended) => Queue(() =>
    {
        _isSuspended = suspended;
        if (!suspended) PictureChanged?.Invoke(new([new(_view.Size)]));
    });

    public Task<ClipboardText?> FetchClipboardAsync(CancellationToken cancellation = default) => Task.FromResult(_clipboard);
    public void SendClipboard(ClipboardText text) => _clipboard = text;

    /// <summary>Předstíraný konec relace, třeba výpadek sítě pro vyzkoušení obnovení.</summary>
    public void SimulateEnd(SessionEnd end)
    {
        _timer.Dispose();
        _work.Writer.TryComplete();
        _completion.TrySetResult(end);
    }

    public ValueTask DisposeAsync()
    {
        SimulateEnd(new(EndKind.UserInitiated));
        return ValueTask.CompletedTask;
    }

    private void Queue(Action action) => _work.Writer.TryWrite(action);

    private async Task RunAsync()
    {
        await foreach (var action in _work.Reader.ReadAllAsync().ConfigureAwait(false))
        {
            if (!_completion.Task.IsCompleted) action();
        }
    }

    private void QueueTick()
    {
        // Když smyčka nestíhá, snímky se přeskakují, místo aby se hromadily.
        if (_isSuspended || Interlocked.Exchange(ref _isTickQueued, 1) == 1) return;
        Queue(() =>
        {
            Volatile.Write(ref _isTickQueued, 0);
            _frame++;
            Paint(Track, PaintTrack);
        });
    }

    private void Type(string text)
    {
        // Okno ukáže jen konec; delší text by jen zdržoval.
        _text += text.ReplaceLineEndings("\n");
        if (_text.Length > 4000) _text = _text[^4000..];
        if (text.Length > 0) PaintWindow();
    }

    private void ShowStatus(string status)
    {
        _status = status;
        PaintWindow();
    }

    // Malování

    private void Paint(PixelRect area, Action paint)
    {
        lock (_picture) paint();
        var visible = area.Intersection(_view);
        if (_isSuspended || visible.IsEmpty) return;
        PictureChanged?.Invoke(new([visible with { X = visible.X - _view.X, Y = visible.Y - _view.Y }]));
    }

    private void PaintDesktop()
    {
        const int step = 8;
        for (var y = 0; y < Desktop.Height; y += step)
        {
            _canvas.Fill(new(0, y, Main.Frame.Width, step), Backdrop(y));
            _canvas.Fill(new(External.Frame.X, y, External.Frame.Width, y < External.Frame.Height ? step : 0), 0x203040u + (uint)(y / 32));
        }
        _canvas.Fill(new(0, 0, Main.Frame.Width, 48), Bar);
        _canvas.Text("Ukázkový Mac   Soubor   Úpravy   Zobrazení", 24, 0, 4, Ink);
        _canvas.Text(External.Name, External.Frame.X + 60, 60, 8, Paper);
        _canvas.Text("Tady se nic nehýbe, zkus kreslit myší.", External.Frame.X + 60, 180, 4, 0xB0B8C0);
        PaintWindowContent();
        PaintTrack();
    }

    private void PaintWindow() => Paint(Window, PaintWindowContent);

    private void PaintWindowContent()
    {
        _canvas.Fill(Window, Paper);
        _canvas.Fill(Window with { Height = 52 }, Bar);
        foreach (var (index, color) in new[] { 0xFF5F57u, 0xFEBC2Eu, 0x28C840u }.Index()) _canvas.Disc(Window.X + 30 + index * 34, Window.Y + 26, 10, color);
        _canvas.Text("Psací stroj", Window.X + 150, Window.Y + 4, 4, Ink);
        var lines = (_text + "_").Split('\n').SelectMany(line => line.Length == 0 ? [""] : line.Chunk(LineLength).Select(chunk => new string(chunk))).TakeLast(LineCount);
        foreach (var (index, line) in lines.Index()) _canvas.Text(line, Window.X + 24, Window.Y + 64 + index * 42, 3, Ink);
        _canvas.Fill(new(Window.X, Window.MaxY - 60, Window.Width, 60), 0xF5F5F7);
        _canvas.Text(_status.Length > LineLength ? _status[..LineLength] : _status, Window.X + 24, Window.MaxY - 52, 3, Muted);
    }

    private void PaintTrack()
    {
        for (var y = Track.Y; y < Track.MaxY; y += 8) _canvas.Fill(new(Track.X, y, Track.Width, 8), Backdrop(y));
        const int radius = 40;
        var range = Track.Width - 2 * radius;
        var position = _frame * 12 % (2 * range);
        var bounce = (int)(Math.Abs(Math.Sin(_frame * 0.12)) * (Track.Height - 2 * radius - 2));
        _canvas.Disc(radius + (position < range ? position : 2 * range - position), Track.MaxY - radius - 1 - bounce, radius, 0xFF9F0A);
    }

    private static uint Backdrop(int y) => 0x2E6FD0u + (uint)(y / 24) * 0x010100u;

    private static bool IsModifier(ushort usage) => usage is >= KeyUsage.LeftControl and <= KeyUsage.RightCommand;

    private static string KeyName(ushort usage, string? characters) => usage switch
    {
        KeyUsage.LeftControl or KeyUsage.RightControl => "Ctrl",
        KeyUsage.LeftShift or KeyUsage.RightShift => "Shift",
        KeyUsage.LeftOption => "Option",
        KeyUsage.RightOption => "Option vpravo",
        KeyUsage.LeftCommand or KeyUsage.RightCommand => "Cmd",
        KeyUsage.Enter => "Enter",
        KeyUsage.Tab => "Tab",
        0x29 => "Esc",
        0x2A => "Backspace",
        0x2C => "Mezerník",
        >= 0x3A and <= 0x45 => $"F{usage - 0x39}",
        0x4F => "Vpravo",
        0x50 => "Vlevo",
        0x51 => "Dolů",
        0x52 => "Nahoru",
        >= 0x04 and <= 0x1D when characters is null => ((char)('A' + usage - 4)).ToString(),
        _ => characters ?? $"0x{usage:X2}",
    };

    /// <summary>Jednoduchá šipka s bílým okrajem.</summary>
    private static CursorImage Arrow()
    {
        const int width = 20, height = 28;
        var pixels = new byte[width * height * 4];
        var colors = MemoryMarshal.Cast<byte, uint>(pixels.AsSpan());
        for (var y = 0; y < height; y++)
        {
            var edge = y < 20 ? y * 0.95 : 19 - (y - 20) * 2.5;
            for (var x = 0; x <= edge && x < width; x++) colors[y * width + x] = x < 2 || x > edge - 2.2 || y > 25 ? 0xFFFFFFFF : 0xFF000000;
        }
        return new(width, height, 0, 0, pixels);
    }
}
