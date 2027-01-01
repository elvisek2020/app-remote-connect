using System.Net.Sockets;
using Rfb.Core.Desktop;

namespace RemoteApps.Kit;

/// <summary>Co mají společné relace s plochou a terminál. Volá se a události chodí jen ve vlákně rozhraní.</summary>
public interface IRemoteConnection : IAsyncDisposable
{
    ConnectionProfile Profile { get; }
    LoginBroker Login { get; }
    SessionState State { get; }
    bool IsBusy { get; }

    event Action<SessionState>? StateChanged;
    /// <summary>Sdělení, které spojení nepřerušuje.</summary>
    event Action<SessionNotice>? Notice;

    void Connect();

    /// <summary>Ukončí relaci i rozdělané připojování. Bezpečné kdykoli, i z obsluhy události; stav je
    /// <see cref="SessionState.Idle"/> hned, úloha čeká jen na úklid spojení.</summary>
    Task CloseAsync();
}

/// <summary>Připojování, otázky a obnovování spojení. Potomek ví, co s otevřenou relací.</summary>
public abstract class RemoteConnection<TSession> : IRemoteConnection where TSession : class, IAsyncDisposable
{
    private readonly IReadOnlyList<TimeSpan> _delays;
    /// <summary>Právě platný pokus o připojení. Výsledky ostatních se zahodí.</summary>
    private CancellationTokenSource? _attempt;
    /// <summary>Kolik pokusů o obnovení už padlo.</summary>
    private int _usedDelays;

    private protected RemoteConnection(ConnectionProfile profile, LoginBroker login, SynchronizationContext ui, TimeProvider time, IReadOnlyList<TimeSpan> delays)
    {
        Profile = Resolved = profile;
        Login = login;
        Ui = ui;
        Time = time;
        _delays = delays;
    }

    public ConnectionProfile Profile { get; }
    public LoginBroker Login { get; }
    public SessionState State { get; private set; } = new SessionState.Idle();
    public bool IsBusy => _attempt is not null || HasSession;

    public event Action<SessionState>? StateChanged;
    public event Action<SessionNotice>? Notice;

    private protected SynchronizationContext Ui { get; }
    private protected TimeProvider Time { get; }
    private protected abstract bool HasSession { get; }
    /// <summary>Připojení s účtem a klíčem, které pro něj opravdu platí. Obnovení spojení používá stejné jako první pokus.</summary>
    private protected ConnectionProfile Resolved { get; private set; }

    /// <summary>Volá se ve vlákně rozhraní; výsledek se spustí mimo něj.</summary>
    private protected abstract Func<IProgress<ConnectionPhase>, CancellationToken, Task<TSession>> PrepareToOpen(ISessionPrompts prompts);
    /// <summary>Proč otevřenou relaci nepřijmout, nebo null.</summary>
    private protected virtual SessionState.Failed? Refusal(TSession session) => null;
    private protected abstract void Adopt(TSession session);
    /// <summary>Odpojí se od relace a vrátí ji k úklidu.</summary>
    private protected abstract TSession? DetachSession();

    public void Connect()
    {
        if (IsBusy) return;
        if (Texts.Limitation(Profile) is { } limitation)
        {
            SetState(new SessionState.Failed(FailureKind.OtherProtocol, limitation));
            return;
        }
        Resolved = Login.Resolve();
        if (Resolved is { Kind: ProfileKind.Ssh, Username.Length: 0 })
        {
            SetState(new SessionState.Failed(FailureKind.AuthenticationFailed, "Připojení nemá jméno účtu. Doplň ho v úpravě připojení."));
            return;
        }
        _usedDelays = 0;
        Start(new SessionState.Connecting(null), TimeSpan.Zero, automatic: false);
    }

    public Task CloseAsync()
    {
        // Obsluha zrušení v jádře nesmí běžet ani vyhodit chybu tady.
        _ = _attempt?.CancelAsync();
        _attempt = null;
        var session = DetachSession();
        Login.Reset();
        SetState(new SessionState.Idle());
        return session is null ? Task.CompletedTask : DisposeQuietlyAsync(session);
    }

    public ValueTask DisposeAsync() => new(CloseAsync());

    private void Start(SessionState state, TimeSpan delay, bool automatic)
    {
        var attempt = _attempt = new();
        var prompts = Login.BeginAttempt(automatic, () => _attempt == attempt);
        SetState(state);
        // Obsluha změny stavu mohla relaci zavřít.
        if (_attempt == attempt) _ = OpenAsync(attempt, PrepareToOpen(prompts), delay, automatic);
    }

    private async Task OpenAsync(
        CancellationTokenSource attempt, Func<IProgress<ConnectionPhase>, CancellationToken, Task<TSession>> open, TimeSpan delay, bool automatic)
    {
        TSession? session = null;
        SessionState.Failed? failure = null;
        try
        {
            if (delay > TimeSpan.Zero) await Task.Delay(delay, Time, attempt.Token).ConfigureAwait(false);
            session = await Task.Run(() => open(new Progress(this, attempt), attempt.Token), attempt.Token).ConfigureAwait(false);
            failure = Refusal(session);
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
        Ui.Post(_ => Finish(attempt, session, failure, automatic), null);
    }

    private void Finish(CancellationTokenSource attempt, TSession? session, SessionState.Failed? failure, bool automatic)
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
        var reason = Login.IsCancelled ? new(FailureKind.Cancelled) : Login.AutomaticFailure ?? failure!;
        if (reason.Kind == FailureKind.AuthenticationFailed) Login.Reject();
        if (automatic && IsWorthRetrying(reason.Kind) && CanReconnect) Reconnect();
        else SetState(reason.Kind == FailureKind.Cancelled ? new SessionState.Idle() : reason);
    }

    private protected bool CanReconnect => _usedDelays < _delays.Count;

    /// <summary>Spojení drželo, takže se pokusy o obnovení počítají zase od začátku.</summary>
    private protected void ForgetReconnects() => _usedDelays = 0;

    /// <summary>Obnovuje jen spojení ztracené sítí. Po odmítnutém hesle nebo neověřeném serveru skončí a nechá
    /// rozhodnutí na uživateli.</summary>
    private protected void Reconnect()
    {
        var number = ++_usedDelays;
        Start(new SessionState.Reconnecting(number), _delays[number - 1], automatic: true);
    }

    private static bool IsWorthRetrying(FailureKind failure) =>
        failure is FailureKind.Unreachable or FailureKind.TimedOut or FailureKind.Busy;

    private static SessionState.Failed Translate(Exception error, bool isCancelled) => error switch
    {
        ConnectionFailedException failed => new(failed.Kind, string.IsNullOrEmpty(failed.Detail) ? null : failed.Detail),
        OperationCanceledException => new(isCancelled ? FailureKind.Cancelled : FailureKind.TimedOut),
        SocketException or IOException => new(FailureKind.Unreachable, error.Message),
        // Neznámá výjimka by v textu mohla nést cokoli, proto jen její druh.
        _ => new(FailureKind.ProtocolViolation, error.GetType().Name),
    };

    /// <summary>Úklid běží mimo vlákno rozhraní, takže na něj smí rozhraní i synchronně počkat.</summary>
    private protected static Task DisposeQuietlyAsync(TSession session) => Task.Run(async () =>
    {
        try { await session.DisposeAsync().ConfigureAwait(false); }
        catch (Exception) { /* Relace už skončila, chyba při úklidu nic nemění. */ }
    });

    private protected void SetState(SessionState state)
    {
        if (State == state) return;
        if (Login.IsTemporary && state is SessionState.Idle or SessionState.Failed or SessionState.Ended) Login.Reset();
        State = state;
        StateChanged?.Invoke(state);
    }

    private protected void Tell(SessionNotice notice) => Notice?.Invoke(notice);

    /// <summary>Hlásí průběh jen do pokusu, kterému patří.</summary>
    private sealed class Progress(RemoteConnection<TSession> owner, CancellationTokenSource attempt) : IProgress<ConnectionPhase>
    {
        public void Report(ConnectionPhase value) => owner.Ui.Post(_ =>
        {
            if (owner._attempt == attempt && owner.State is SessionState.Connecting) owner.SetState(new SessionState.Connecting(value));
        }, null);
    }
}
