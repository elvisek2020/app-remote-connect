using System.Diagnostics;
using Rfb.Core.Desktop;
using Rfb.Core.Session;

namespace Rfb.Core.Tests.Session;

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
    private TimeSpan _now = TimeSpan.FromHours(1);

    public int TimerCount { get { lock (_timers) return _timers.Count; } }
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
        TimeSpan end;
        lock (_timers) end = _now + TimeSpan.FromSeconds(seconds);
        while (true)
        {
            ManualTimer? next;
            lock (_timers)
            {
                next = _timers.Where(timer => timer.Due <= end).MinBy(timer => timer.Due);
                if (next is null) { _now = end; return; }
                if (next.Due > _now) _now = next.Due.Value;
                next.Due = next.Period > TimeSpan.Zero ? _now + next.Period : null;
            }
            next.Fire();
        }
    }
}

/// <summary>Klient a zkušební Mac spojené pamětí. Každý pokus o přihlášení dostane nový Mac, jako nové spojení.</summary>
internal sealed class SessionRig : IAsyncDisposable
{
    public static readonly Endpoint Server = new("mac.test", 5900);

    public ScriptedMac.Setup Setup { get; init; } = new();
    public MacSessionOptions Options { get; init; } = new();
    /// <summary>Bez čekání po přihlášení a bez pošťuchování kurzoru; testy, kterých se to týká, si je zapnou.</summary>
    public SessionTuning Tuning { get; init; } = Quick;
    public Func<PipeHalf> Downstream { get; init; } = () => new();

    public static readonly SessionTuning Quick = new() { InputSettlingTime = TimeSpan.Zero, PointerNudgeDelays = [], StartsInFullQuality = true };

    public List<ScriptedMac> Macs { get; } = [];
    public ScriptedMac Mac => Macs[^1];
    public List<CredentialRequest> Asked { get; } = [];
    public List<ConnectionPhase> Phases { get; } = [];
    public MacSession? Session { get; private set; }

    private sealed class PhaseList(List<ConnectionPhase> phases) : IProgress<ConnectionPhase>
    {
        public void Report(ConnectionPhase value) => phases.Add(value);
    }

    public Task<Stream> OpenAsync(CancellationToken cancellation)
    {
        var (client, server) = PipeEnd.Pair(Downstream());
        Macs.Add(new(server, Setup));
        return Task.FromResult<Stream>(client);
    }

    public Task<MacSession> ConnectAsync(params string?[] passwords) => ConnectAsync(CancellationToken.None, passwords);

    /// <param name="passwords">Odpovědi na dotazy; null je zrušení. Bez nich správné heslo.</param>
    public async Task<MacSession> ConnectAsync(CancellationToken cancellation, params string?[] passwords)
    {
        var answers = new Queue<string?>(passwords.Length > 0 ? passwords : [Setup.Password]);
        var session = await MacSession.ConnectAsync(OpenAsync, Server, Options, (request, _) =>
        {
            Asked.Add(request);
            return ValueTask.FromResult(answers.TryDequeue(out var password) && password is not null ? new Credentials(Setup.Username, password) : null);
        }, new PhaseList(Phases), Tuning, cancellation);
        return Session = (MacSession)session;
    }

    public async Task<ConnectionFailedException> FailsAsync(FailureKind kind, params string?[] passwords)
    {
        var failure = await Assert.ThrowsAsync<ConnectionFailedException>(() => ConnectAsync(passwords).WaitAsync(Patience));
        Assert.Equal(kind, failure.Kind);
        return failure;
    }

    public static readonly TimeSpan Patience = TimeSpan.FromSeconds(20);

    public static async Task Until(string what, Func<bool> condition)
    {
        var watch = Stopwatch.StartNew();
        while (!condition())
        {
            Assert.True(watch.Elapsed < Patience, $"nedočkal jsem se: {what}");
            await Task.Delay(2);
        }
    }

    public async Task<SessionEnd> EndAsync() => await Session!.Completion.WaitAsync(Patience);

    /// <summary>Modrá, zelená a červená každého pixelu; čtvrtý bajt nic neznamená.</summary>
    public static bool Shows(MacSession session, PixelSize size, Func<int, int, byte[]> pixel)
    {
        var matches = false;
        session.ReadPicture((pixels, stride, actual) =>
        {
            if (actual != size) return;
            for (var y = 0; y < size.Height; y++)
                for (var x = 0; x < size.Width; x++)
                    if (!pixels.Slice(y * stride + x * 4, 3).SequenceEqual(pixel(x, y).AsSpan(0, 3))) return;
            matches = true;
        });
        return matches;
    }

    public async ValueTask DisposeAsync()
    {
        if (Session is not null) await Session.DisposeAsync().AsTask().WaitAsync(Patience);
        foreach (var mac in Macs) mac.Stream.Dispose();
        // Porušení protokolu klientem je chyba, i když ho test nehledal.
        foreach (var mac in Macs) await mac.Serving.WaitAsync(Patience);
    }
}
