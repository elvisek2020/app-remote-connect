using System.Net.Sockets;
using Renci.SshNet.Common;
using Renci.SshNet.Messages.Transport;
using Rfb.Core.Desktop;

namespace RemoteApps.Ssh;

/// <summary>Převádí chyby SSH.NET na to, čemu rozumí zbytek aplikace.</summary>
internal static class SshFailures
{
    private const int MaximumText = 300;

    public static ConnectionFailedException Translate(Exception error, CancellationToken cancellation) => error switch
    {
        _ when cancellation.IsCancellationRequested => new(FailureKind.Cancelled, null, error),
        ConnectionFailedException known => known,
        SshOperationTimeoutException or TimeoutException or OperationCanceledException => new(FailureKind.TimedOut, null, error),
        SocketException { SocketErrorCode: SocketError.TimedOut } => new(FailureKind.TimedOut, null, error),
        SshAuthenticationException => new(FailureKind.AuthenticationFailed, null, error),
        // Sem patří i server, který spojení přijme a hned zavře, třeba když se zrovna spouští.
        _ => new(FailureKind.Unreachable, Describe(error), error),
    };

    /// <summary>Důvod pro uživatele. Může obsahovat text od serveru.</summary>
    public static string Describe(Exception error) => error switch
    {
        SocketException => Clean(error.Message),
        SshConnectionException { DisconnectReason: DisconnectReason.None or DisconnectReason.ConnectionLost, InnerException: SocketException inner } => Clean(inner.Message),
        SshConnectionException { DisconnectReason: DisconnectReason.None or DisconnectReason.ConnectionLost } => "Server spojení zavřel.",
        SshConnectionException { DisconnectReason: DisconnectReason.KeyExchangeFailed } => $"Se serverem se nejde domluvit na bezpečném šifrování. {Clean(error.Message)}",
        SshConnectionException => $"Server spojení ukončil. {Clean(error.Message)}",
        _ => "Server poslal nečekanou odpověď.",
    };

    /// <summary>Jeden krátký řádek bez řídicích znaků; text může být od serveru.</summary>
    public static string Clean(string text)
    {
        var line = string.Concat(text.Take(MaximumText).Select(unit => char.IsControl(unit) || unit is '\u2028' or '\u2029' ? ' ' : unit)).Trim();
        return text.Length > MaximumText ? line + "…" : line;
    }
}
