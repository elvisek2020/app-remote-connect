using System.Collections.Concurrent;
using System.Text;
using System.Threading.Channels;
using Rfb.Core.Desktop;

namespace RemoteApps.Kit.Tests;

/// <summary>Vlákno rozhraní: práce čeká, dokud ji test nenechá proběhnout.</summary>
internal sealed class TestUi : SynchronizationContext
{
    private readonly BlockingCollection<Action> _queue = [];
    private readonly int _thread = Environment.CurrentManagedThreadId;

    public override void Post(SendOrPostCallback callback, object? state) => _queue.Add(() => callback(state));
    public override void Send(SendOrPostCallback callback, object? state) => throw new InvalidOperationException("Send by mohl zablokovat jádro.");

    public void Until(string what, Func<bool> condition)
    {
        Assert.Equal(_thread, Environment.CurrentManagedThreadId);
        var deadline = Environment.TickCount64 + 5000;
        while (!condition())
        {
            if (_queue.TryTake(out var action, 5)) action();
            Assert.True(Environment.TickCount64 < deadline, $"nedočkal jsem se: {what}");
        }
    }

    /// <summary>Pokračování po `await` mají chodit sem jako ve skutečném okně. Xunit si po testu vrátí svoje.</summary>
    public TestUi Install()
    {
        SetSynchronizationContext(this);
        return this;
    }

    /// <summary>Zablokuje vlákno rozhraní, jako to dělá aplikace při ukončení. False znamená uváznutí.</summary>
    public static bool Block(Task task) => task.Wait(5000);

    /// <summary>Nechá doběhnout, co by se ještě mohlo stát, a ověří tak, že se nestalo nic navíc.</summary>
    public void Settle(int milliseconds = 40)
    {
        var deadline = Environment.TickCount64 + milliseconds;
        while (Environment.TickCount64 < deadline) if (_queue.TryTake(out var action, 5)) action();
    }
}

/// <summary>Čas, který se posune, jen když to test řekne.</summary>
internal sealed class ManualTime : TimeProvider
{
    private sealed class ManualTimer(ManualTime owner, TimerCallback callback, object? state) : ITimer
    {
        public TimeSpan? Due;
        public TimeSpan Period;

        public bool Change(TimeSpan dueTime, TimeSpan period)
        {
            lock (owner._timers)
            {
                Due = dueTime == Timeout.InfiniteTimeSpan ? null : owner._now + dueTime;
                Period = period;
            }
            return true;
        }

        public void Fire() => callback(state);
        public void Dispose() { lock (owner._timers) owner._timers.Remove(this); }
        public ValueTask DisposeAsync() { Dispose(); return ValueTask.CompletedTask; }
    }

    private readonly List<ManualTimer> _timers = [];
    private TimeSpan _now;

    public int TimerCount { get { lock (_timers) return _timers.Count(timer => timer.Due is not null); } }

    public override long TimestampFrequency => TimeSpan.TicksPerSecond;
    public override long GetTimestamp() { lock (_timers) return _now.Ticks; }

    public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
    {
        var timer = new ManualTimer(this, callback, state);
        lock (_timers) _timers.Add(timer);
        timer.Change(dueTime, period);
        return timer;
    }

    public void Advance(double seconds)
    {
        var end = _now + TimeSpan.FromSeconds(seconds);
        while (true)
        {
            ManualTimer? next;
            lock (_timers)
            {
                next = _timers.Where(timer => timer.Due <= end).MinBy(timer => timer.Due);
                if (next is null) { _now = end; return; }
                _now = next.Due!.Value;
                next.Due = next.Period > TimeSpan.Zero ? _now + next.Period : null;
            }
            next.Fire();
        }
    }
}

internal class FakeSession(SessionInfo? info = null) : IDesktopSession
{
    public static readonly RemoteDisplay First = new(11, "Vlevo", new(0, 0, 100, 50), 1, false);
    public static readonly RemoteDisplay Second = new(22, "Hlavní", new(100, 0, 200, 100), 2, true);

    public readonly TaskCompletionSource<SessionEnd> End = new(TaskCreationOptions.RunContinuationsAsynchronously);
    /// <summary>Všechno, co aplikace poslala, v pořadí.</summary>
    public readonly ConcurrentQueue<object> Input = [];
    public readonly List<uint?> Selections = [];
    public readonly List<ClipboardText> SentClipboard = [];
    public Func<CancellationToken, Task<ClipboardText?>> Fetch = _ => Task.FromResult<ClipboardText?>(null);
    public Func<Task> OnDispose = () => Task.CompletedTask;
    public volatile bool IsDisposed;
    public bool IsSuspended;
    public int FetchCount;

    public SessionInfo Info { get; } = info ?? new("Mac", new("mac.local", 5900), true, true, "SRP");
    public DesktopLayout Layout { get; set; } = new(1, new(100, 50), [First], [First]);
    public CursorState Cursor { get; set; } = new(null, true);
    public PictureStatistics Statistics { get; set; }
    public Task<SessionEnd> Completion => End.Task;

    public event Action<DesktopLayout>? LayoutChanged;
    public event Action<DamageRegion>? PictureChanged;
    public event Action<CursorState>? CursorChanged;
    public event Action<SessionNotice>? Notice;
    public event Action? RemoteClipboardChanged;

    public bool HasListeners => LayoutChanged is not null || PictureChanged is not null || CursorChanged is not null || Notice is not null || RemoteClipboardChanged is not null;

    public void ChangeLayout(DesktopLayout layout) { Layout = layout; LayoutChanged?.Invoke(layout); }
    public void Damage(PixelRect area) => PictureChanged?.Invoke(new([area]));
    public void MoveCursor(CursorState cursor) => CursorChanged?.Invoke(cursor);
    public void Tell(SessionNotice notice) => Notice?.Invoke(notice);
    public void Copy(string text, bool isConfidential = false)
    {
        Fetch = _ => Task.FromResult<ClipboardText?>(new(text, isConfidential));
        RemoteClipboardChanged?.Invoke();
    }
    public void Announce() => RemoteClipboardChanged?.Invoke();

    public void ReadPicture(PictureReader reader) => reader([], 0, default);
    public void SendPointer(PixelPoint position, PointerButtons buttons, int layoutGeneration) => Input.Enqueue((position, buttons, layoutGeneration));
    public void SendScroll(PixelPoint position, ScrollInput scroll, int layoutGeneration) => Input.Enqueue((position, scroll, layoutGeneration));
    public void SendKey(KeyInput key) => Input.Enqueue(key);
    public void SendText(string text) => Input.Enqueue(text);
    public void ReleaseAll() => Input.Enqueue("<pustit vše>");
    public void SelectDisplay(uint? display) => Selections.Add(display);
    public void SetSuspended(bool suspended) => IsSuspended = suspended;
    public Task<ClipboardText?> FetchClipboardAsync(CancellationToken cancellation = default) { FetchCount++; return Fetch(cancellation); }
    public void SendClipboard(ClipboardText text) => SentClipboard.Add(text);
    public async ValueTask DisposeAsync() { await OnDispose(); IsDisposed = true; End.TrySetResult(new(EndKind.UserInitiated)); }
}

/// <summary>Vzdálené Windows: plocha podle okna a zámky klávesnice.</summary>
internal sealed class FakeWindows() : FakeSession(new("PC", new("pc", 3389), true, true, "NLA")), IResizableDesktop, ILockKeys
{
    public readonly List<DisplayRequest> Sizes = [];
    public void Resize(DisplayRequest display) => Sizes.Add(display);
    public void SynchronizeLocks(bool capsLock, bool numLock, bool scrollLock) => Input.Enqueue(new LockState(capsLock, numLock, scrollLock));
}

/// <summary>Shell, kterému výstup i konec diktuje test.</summary>
internal sealed class FakeTerminal : ITerminalSession
{
    private readonly Channel<byte[]> _output = Channel.CreateUnbounded<byte[]>();
    private byte[] _rest = [];

    /// <summary>Text a změny velikosti v pořadí, v jakém je aplikace poslala.</summary>
    public readonly ConcurrentQueue<object> Input = [];
    public volatile bool IsDisposed;
    public int ReadBytes;
    public string? UnlockedPassphrase { get; init; }
    public string? Notice { get; init; }
    public bool IsInTmux { get; init; }

    public void Print(string text) => Print(Encoding.UTF8.GetBytes(text));
    public void Print(byte[] data) => _output.Writer.TryWrite(data);
    public void End(Exception? error = null) => _output.Writer.TryComplete(error);

    public async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellation = default)
    {
        while (_rest.Length == 0)
        {
            if (!await _output.Reader.WaitToReadAsync(cancellation)) return 0;
            _output.Reader.TryRead(out _rest!);
        }
        var count = Math.Min(buffer.Length, _rest.Length);
        _rest.AsMemory(0, count).CopyTo(buffer);
        _rest = _rest[count..];
        Interlocked.Add(ref ReadBytes, count);
        return count;
    }

    public void Send(ReadOnlyMemory<byte> data) => Input.Enqueue(Encoding.UTF8.GetString(data.Span));
    public void Resize(TerminalSize size) => Input.Enqueue(size);
    public ValueTask DisposeAsync() { IsDisposed = true; return ValueTask.CompletedTask; }
}

internal sealed class FakeClipboard : ILocalClipboard
{
    public uint ChangeCount { get; private set; } = 7;
    public ClipboardText? Content { get; private set; }
    public bool IsBusy;

    public void Copy(string? text, bool isConfidential = false) { Content = text is null ? null : new(text, isConfidential); ChangeCount++; }
    public bool TryRead(out ClipboardText? text) { text = IsBusy ? null : Content; return !IsBusy; }
    public bool TryWrite(ClipboardText text)
    {
        if (IsBusy) return false;
        Content = text;
        ChangeCount += 2;
        return true;
    }
}
