using System.Collections.Concurrent;
using Rfb.Core.Desktop;

namespace RemoteApps.Kit.Tests;

public sealed class DemoSessionTests : IAsyncDisposable
{
    private readonly ManualTime _time = new();
    private readonly DemoSession _session;
    private readonly ConcurrentQueue<DamageRegion> _damage = [];

    public DemoSessionTests()
    {
        _session = new(_time);
        _session.PictureChanged += _damage.Enqueue;
    }

    public ValueTask DisposeAsync() => _session.DisposeAsync();

    private static void Wait(Func<bool> condition) => Assert.True(SpinWait.SpinUntil(condition, 5000));

    private byte[] Snapshot()
    {
        byte[] copy = [];
        _session.ReadPicture((pixels, stride, size) =>
        {
            copy = new byte[size.Width * size.Height * 4];
            for (var y = 0; y < size.Height; y++) pixels.Slice(y * stride, size.Width * 4).CopyTo(copy.AsSpan(y * size.Width * 4));
        });
        return copy;
    }

    private void Press(ushort usage, string? characters = null)
    {
        _session.SendKey(new(usage, KeyPhase.Down, characters));
        _session.SendKey(new(usage, KeyPhase.Up, characters));
    }

    [Fact]
    public void ThePictureMovesOnlyInsideTheReportedDamage()
    {
        var before = Snapshot();
        Assert.Equal(_session.Layout.Size.Width * _session.Layout.Size.Height * 4, before.Length);
        _time.Advance(0.033);
        Wait(() => !_damage.IsEmpty);
        var after = Snapshot();
        Assert.True(_damage.TryDequeue(out var damage));
        var width = _session.Layout.Size.Width;
        var changed = Enumerable.Range(0, before.Length / 4).Where(i => !before.AsSpan(i * 4, 4).SequenceEqual(after.AsSpan(i * 4, 4))).ToList();
        Assert.NotEmpty(changed);
        Assert.All(changed.Where((_, index) => index % 97 == 0), i => Assert.True(damage.Bounds.Contains(new PixelPoint(i % width, i / width))));
    }

    [Fact]
    public async Task ShowsTypedTextAndCopiesIt()
    {
        var announced = 0;
        _session.RemoteClipboardChanged += () => Interlocked.Increment(ref announced);
        var before = Snapshot();
        Press(0x04, "a");
        Press(0x05, "b");
        Press(0x2A);
        Press(KeyUsage.Enter);
        _session.SendText("ř🐎");
        _session.SendKey(new(KeyUsage.LeftCommand, KeyPhase.Down, null));
        Press(0x06, "c");
        Wait(() => announced == 1);
        Assert.Equal("a\nř🐎", (await _session.FetchClipboardAsync())!.Text);
        Assert.NotEqual(before, Snapshot());
        _session.SendClipboard(new("x", true));
        Press(0x19, "v");
        Press(0x06, "c");
        Wait(() => announced == 2);
        Assert.Equal("a\nř🐎x", (await _session.FetchClipboardAsync())!.Text);
    }

    [Fact]
    public void OneDisplayIsItsOwnPicture()
    {
        var layouts = new ConcurrentQueue<DesktopLayout>();
        _session.LayoutChanged += layouts.Enqueue;
        var all = Snapshot();
        _session.SelectDisplay(2);
        Wait(() => layouts.Count == 1);
        var layout = _session.Layout;
        Assert.Equal((2, new PixelSize(1600, 900)), (layout.Generation, layout.Size));
        Assert.Equal(new(0, 0, 1600, 900), Assert.Single(layout.Displays).Frame);
        Assert.Equal(2, layout.AllDisplays.Count);
        Assert.Equal(all.AsSpan((3520 * 100 + 1920 + 70) * 4, 400), Snapshot().AsSpan((1600 * 100 + 70) * 4, 400));

        // Klik pro staré rozložení se zahodí, nový dopadne na správné místo.
        _session.SendPointer(new(10, 700), PointerButtons.Left, 1);
        _session.SendPointer(new(800, 700), PointerButtons.Left, 2);
        bool IsMarked(int x) => Snapshot().AsSpan((1600 * 700 + x) * 4, 4).SequenceEqual((byte[])[0xFF, 0x84, 0x0A, 0xFF]);
        Wait(() => IsMarked(800));
        Assert.False(IsMarked(10));
    }

    [Fact]
    public void SuspendingStopsThePicture()
    {
        _session.SetSuspended(true);
        _session.SetSuspended(false);
        Wait(() => _damage.Any(damage => damage.Bounds.Size == _session.Layout.Size));
        _session.SetSuspended(true);
        Thread.Sleep(30);
        _damage.Clear();
        _time.Advance(1);
        Thread.Sleep(30);
        Assert.Empty(_damage);
    }

    [Fact]
    public async Task EndsOnceAndStaysQuiet()
    {
        _session.SimulateEnd(new(EndKind.ConnectionLost));
        await _session.DisposeAsync();
        Assert.Equal(EndKind.ConnectionLost, (await _session.Completion).Kind);
        _session.SendText("x");
        _time.Advance(1);
        Assert.Equal(0, _time.TimerCount);
        Assert.NotEmpty(Snapshot());
    }
}
