using System.Collections.Concurrent;
using RemoteApps.Kit;
using Rfb.Core.Desktop;

namespace RemoteApps.Tests;

/// <summary>Náhrada vlákna rozhraní pro celé připojení proti zkušebnímu serveru. Práci z jádra spouští po jedné.</summary>
internal sealed class UiThread : SynchronizationContext
{
    private readonly BlockingCollection<Action> _queue = [];

    public override void Post(SendOrPostCallback callback, object? state) => _queue.Add(() => callback(state));

    /// <summary>Připojí se, schválí server a na každou otázku na heslo odpoví.</summary>
    /// <param name="password">Null znamená, že se aplikace na heslo ptát nemá.</param>
    /// <returns>Kolikrát se aplikace zeptala na heslo.</returns>
    public int Connect(IRemoteConnection connection, string? password, bool remember = false)
    {
        var questions = 0;
        connection.Connect();
        for (var end = Environment.TickCount64 + 30_000; connection.State is not SessionState.Connected;)
        {
            if (_queue.TryTake(out var work, 50)) work();
            Assert.True(Environment.TickCount64 < end, "Připojení se nedočkalo.");
            Assert.False(connection.State is SessionState.Failed or SessionState.Idle or SessionState.Ended, connection.State.ToString());
            switch (connection.Login.Pending)
            {
                case SessionPrompt.Trust trust: connection.Login.Answer(trust, TrustAnswer.Remember); break;
                case SessionPrompt.Login login:
                    questions++;
                    Assert.True(password is not null, "Aplikace se neměla ptát na heslo.");
                    connection.Login.Answer(login, new(login.Username, password), remember);
                    break;
            }
        }
        return questions;
    }
}
