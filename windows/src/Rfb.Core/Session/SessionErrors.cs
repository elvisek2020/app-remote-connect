// Copyright © 2026 Turing Software, LLC
// SPDX-License-Identifier: Apache-2.0
// Převedeno do C# z Marionette v1.0.2 (AppleScreenSharing/ARDError.swift, AppleScreenSharingBackend.swift, ARDSessionCore.swift), upraveno pro RemoteApps.

using System.Net.Sockets;
using System.Security.Cryptography;
using Rfb.Core.Crypto;
using Rfb.Core.Desktop;
using Rfb.Core.Pixels;
using Rfb.Core.Wire;

namespace Rfb.Core.Session;

/// <summary>Mac dlouho nic neodebírá a fronta k němu přerostla mez.</summary>
internal sealed class QueueOverflowException() : IOException("Mac nestíhá přijímat, co mu posíláme.");

/// <summary>Co chyby zevnitř jádra znamenají pro aplikaci.</summary>
internal static class SessionErrors
{
    public const string ClosedByMac = "Mac ukončil spojení.";

    /// <summary>Protistrana porušila protokol.</summary>
    private static bool IsViolation(Exception error) =>
        error is MalformedException or RecordException or CompressionException or AdaptiveTilesException or CryptographicException or SrpException;

    /// <summary>Chyba při navazování; null, když nepatří protokolu ani síti (třeba výjimka z dotazu na heslo).</summary>
    public static ConnectionFailedException? ToFailure(Exception error) => error switch
    {
        ConnectionFailedException failure => failure,
        SrpException { Error: SrpError.ServerNotAuthenticated } => new(FailureKind.ServerNotAuthenticated, error.Message, error),
        SrpException { Error: SrpError.CredentialTooLong } => new(FailureKind.AuthenticationFailed, error.Message, error),
        EndOfStreamException => new(FailureKind.Unreachable, ClosedByMac, error),
        IOException or SocketException or ObjectDisposedException => new(FailureKind.Unreachable, Describe(error), error),
        _ when IsViolation(error) => new(FailureKind.ProtocolViolation, error.Message, error),
        _ => null,
    };

    /// <summary>Proč skončila běžící relace.</summary>
    public static SessionEnd ToEnd(Exception error) => error switch
    {
        // Řádné zavření, i když přišlo uprostřed zprávy. Přerušené spojení (reset) je ztráta sítě, po které má smysl se vrátit.
        EndOfStreamException => new(EndKind.RemoteClosed),
        IOException or SocketException or ObjectDisposedException => new(EndKind.ConnectionLost, Describe(error)),
        ConnectionFailedException failure => new(EndKind.ProtocolViolation, failure.Detail),
        _ when IsViolation(error) => new(EndKind.ProtocolViolation, error.Message),
        // Neznámá výjimka by v textu mohla nést cokoli, proto jen její druh.
        _ => new(EndKind.ProtocolViolation, error.GetType().Name),
    };

    /// <summary>True pro chybu, se kterou se nepočítá: je to chyba naše, ne Macu nebo sítě.</summary>
    public static bool IsUnexpected(Exception error) =>
        !IsViolation(error) && error is not (IOException or SocketException or ObjectDisposedException or ConnectionFailedException);

    /// <summary>Co skončení relace před prvním obrazem znamená pro připojování.</summary>
    public static ConnectionFailedException ToFailure(SessionEnd end) => end.Kind switch
    {
        EndKind.UserInitiated => new(FailureKind.Cancelled),
        EndKind.ProtocolViolation => new(FailureKind.ProtocolViolation, end.Detail),
        _ => new(FailureKind.Unreachable, end.Detail ?? ClosedByMac),
    };

    private static string Describe(Exception error) => (error as SocketException ?? error.InnerException as SocketException)?.SocketErrorCode switch
    {
        SocketError.ConnectionReset or SocketError.ConnectionAborted or SocketError.Shutdown => "Spojení bylo přerušeno.",
        SocketError.TimedOut => "Mac přestal odpovídat.",
        SocketError.NetworkDown or SocketError.NetworkUnreachable or SocketError.HostUnreachable or SocketError.HostDown => "K Macu nevede cesta.",
        _ => error.Message,
    };
}
