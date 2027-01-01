// Copyright © 2026 Turing Software, LLC
// SPDX-License-Identifier: Apache-2.0
// Převedeno do C# z Marionette v1.0.2 (AppleScreenSharing/ARDConnection.swift), upraveno pro RemoteApps.

using System.Security.Cryptography;
using Rfb.Core.Crypto;
using Rfb.Core.Desktop;
using Rfb.Core.Protocol;
using Rfb.Core.Wire;

namespace Rfb.Core.Session;

/// <summary>
/// Jedno spojení s Macem: navázání, záznamová vrstva a proud zpráv. Přihlásí se jen přes SRP (36) a bez šifrování relaci
/// neotevře. Číst smí v jednu chvíli jen jeden volající, posílat kdokoli.
/// </summary>
internal sealed class MacConnection
{
    private const int ReadSize = 1 << 18;

    private readonly Stream _stream;
    private readonly TimeProvider _time;
    private readonly Outbound _outbound;
    private readonly InboundBuffer _wire = new();
    private readonly InboundBuffer _plain = new();
    private readonly ServerMessageParser _parser = new();
    private RecordOpener? _opener;
    private byte[]? _wrapKey;
    private ServerInit? _serverInit;
    /// <summary>Od kdy čtení čeká na bajty; 0, když nečeká.</summary>
    private long _waitingSince;
    private long _received;

    public MacConnection(Stream stream, TimeProvider time)
    {
        _stream = stream;
        _time = time;
        _outbound = new(stream);
    }

    public Outbound Outbound => _outbound;

    /// <summary>Jak dlouho od Macu nic nepřišlo. Čas, kdy si pro bajty nikdo nejde, se nepočítá: to nemlčí Mac.</summary>
    public TimeSpan Silence => Volatile.Read(ref _waitingSince) is var since and not 0 ? _time.GetElapsedTime(since) : TimeSpan.Zero;

    /// <summary>Všechny bajty přijaté ze sítě.</summary>
    public long Received => Volatile.Read(ref _received);

    // Navázání

    /// <summary>Přečte verzi, kterou server začíná, a cokoli kromě 003.889 odmítne, než se něco pošle. Na heslo se tak
    /// uživatele ptáme, až když odpověděl Mac.</summary>
    public async Task ExpectAppleServerAsync(CancellationToken cancellation)
    {
        var version = await ReadAsync(ProtocolVersion.Parse, cancellation).ConfigureAwait(false);
        if (version != ProtocolVersion.Apple) throw new ConnectionFailedException(FailureKind.OtherProtocol, $"Server mluví RFB {version}, Mac by odpověděl {ProtocolVersion.Apple}.");
    }

    /// <summary>Verze, přihlášení a úvodní zpráva od Macu.</summary>
    public async Task<ServerInit> LogInAsync(Credentials credentials, CancellationToken cancellation)
    {
        _outbound.Send(ProtocolVersion.Apple.Encode());
        var offer = await ReadAsync(SecurityOffer.Parse, cancellation).ConfigureAwait(false);
        if (offer.RefusalReason is { } reason) throw new ConnectionFailedException(FailureKind.PermissionDenied, reason);
        // Na slabší přihlášení se nepřechází nikdy: předalo by heslo komukoli, kdo typ 36 z nabídky vyškrtne.
        if (!offer.Types.Contains(SecurityType.Srp))
            throw new ConnectionFailedException(FailureKind.IdentityUnverifiable, $"Server nabízí jen přihlášení typu {string.Join(", ", offer.Types.Select(type => (byte)type))}.");

        _wrapKey = await LogInWithSrpAsync(credentials, cancellation).ConfigureAwait(false);
        // Mac posílá jen slovo s výsledkem, důvod za ním není.
        if (await ReadAsync((ref WireReader reader) => reader.U32(), cancellation).ConfigureAwait(false) != 0)
            throw new ConnectionFailedException(FailureKind.AuthenticationFailed);

        _outbound.Send(ClientMessage.ClientInit(ClientInitFlags.Shared | ClientInitFlags.Extended));
        var serverInit = await ReadAsync((ref WireReader reader) => ServerInit.Parse(ref reader, extended: true), cancellation).ConfigureAwait(false);
        if (serverInit.Flags is not { } flags) throw new ConnectionFailedException(FailureKind.UnsupportedServer, "Server neodpověděl rozšířenou úvodní zprávou Applu.");
        if (flags.HasFlag(ServerFlags.SessionSelectFollows)) throw new MalformedException("Mac nabízí výběr relace, o který nikdo nežádal");
        _parser.PixelFormat = serverInit.PixelFormat;
        return _serverInit = serverInit;
    }

    /// <summary>
    /// Vrátí klíč, pod kterým přijdou klíče relace, až když Mac prokázal, že drží ověřovač účtu.
    /// </summary>
    private async Task<byte[]> LogInWithSrpAsync(Credentials credentials, CancellationToken cancellation)
    {
        // Volba typu a zpráva 1 jsou jedno pole, a tedy jeden zápis. Rozdělené by macOS 15.6 zacyklily.
        _outbound.Send(SrpLogin.FirstMessage(credentials.Username));
        var challenge = await ReadAsync(SrpLogin.ParseChallenge, cancellation).ConfigureAwait(false);
        var response = await ComputeAsync(() => SrpLogin.Respond(challenge, credentials.Password), cancellation).ConfigureAwait(false);
        _outbound.Send(response.Message);
        var proof = await ReadAsync(SrpLogin.ParseVerdict, cancellation).ConfigureAwait(false)
            ?? throw new ConnectionFailedException(FailureKind.AuthenticationFailed);
        SrpLogin.Verify(proof, response.ExpectedServerProof);
        return response.WrapKey;
    }

    /// <summary>Výpočet mimo vlákno volajícího. Zrušit nejde, po zrušení se na něj jen přestane čekat.</summary>
    private static async Task<SrpLogin.Response> ComputeAsync(Func<SrpLogin.Response> compute, CancellationToken cancellation)
    {
        var work = Task.Run(compute, CancellationToken.None);
        try
        {
            return await work.WaitAsync(cancellation).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            _ = work.ContinueWith(late =>
            {
                if (late.IsCompletedSuccessfully) CryptographicOperations.ZeroMemory(late.Result.WrapKey);
                else _ = late.Exception;
            }, TaskScheduler.Default);
            throw;
        }
    }

    /// <summary>Představí se a přepne spojení na šifrované záznamy. Vrací šifru pro klávesy a myš, nebo null, když ji Mac nebere.</summary>
    public async Task<InputCipher?> OpenAsync(bool watchesClipboard, CancellationToken cancellation)
    {
        var (serverInit, wrapKey) = (_serverInit!, _wrapKey!);
        // Úvodní zpráva není krytá důkazem z přihlášení. Mac, který prý šifrovat nebude, mluví přes někoho cizího.
        if (!serverInit.Accepts(ClientMessageType.SetEncryption))
            throw new ConnectionFailedException(FailureKind.NotEncrypted, "Mac tvrdí, že relaci nebude šifrovat.");

        // Mac posílá stavy, jen když v tomhle pořadí dostal představení, režim a žádost o schránku, a žádost o schránku
        // uvnitř záznamové vrstvy ignoruje.
        _outbound.Send(ClientMessage.ViewerInfo());
        _outbound.Send(ClientMessage.SetMode(ViewerMode.Control));
        if (watchesClipboard) _outbound.Send(ClientMessage.AutoPasteboard(true));
        _outbound.Send(ClientMessage.StartEncryption());
        _outbound.Send(ClientMessage.EnableInboundDecryption());

        var wrapped = await ReadRekeyAsync(cancellation).ConfigureAwait(false);
        var keys = RecordKeys.Unwrap(wrapped, wrapKey, out _);
        CryptographicOperations.ZeroMemory(wrapKey);
        _wrapKey = null;
        try
        {
            _opener = new(keys);
            _outbound.StartSealing(keys);
            return serverInit.Accepts(ClientMessageType.EncryptedInputEvent) ? new(keys.Key) : null;
        }
        finally
        {
            keys.Clear();
        }
    }

    /// <summary>Čte nešifrovaný proud až po výměnu klíčů. O nic jsme zatím nežádali, takže před ní smí přijít jen stav nebo zvonek.</summary>
    private async Task<byte[]> ReadRekeyAsync(CancellationToken cancellation)
    {
        while (true)
        {
            ServerEvent? next;
            while (!_parser.TryNext(_wire, out next)) await FillAsync(cancellation).ConfigureAwait(false);
            switch (next)
            {
                case ServerEvent.Bell or ServerEvent.Status or ServerEvent.UpdateEnded:
                case ServerEvent.Skipped { Type: ServerMessageType.Accessibility or ServerMessageType.UserRequest or ServerMessageType.SystemInfo }:
                // Za výměnou už je všechno šifrované, musí tedy být ve zprávě sama.
                case ServerEvent.UpdateBegan { RectangleCount: <= 1 }:
                    continue;
                case ServerEvent.Rectangle { Body: RectangleBody.Rekey(var keys) }:
                    return keys;
                default:
                    throw new MalformedException("před šifrováním přišla nečekaná zpráva");
            }
        }
    }

    // Zprávy

    public void Send(ReadOnlySpan<byte> message) => _outbound.Send(message);

    /// <summary>Řekne Macu, v jakém formátu má posílat nekomprimované pixely.</summary>
    public void SetPixelFormat(PixelFormat format)
    {
        _parser.PixelFormat = format;
        _outbound.Send(ClientMessage.SetPixelFormat(format));
    }

    /// <summary>Další událost, nebo null, když Mac spojení řádně zavřel.</summary>
    public async ValueTask<ServerEvent?> NextEventAsync()
    {
        while (true)
        {
            _opener!.Open(_wire, _plain);
            if (_parser.TryNext(_plain, out var next))
            {
                // Mac klíče mění jen na žádost a my žádáme jednou. Záznamy zabalené starým klíčem by nová výměna rozbila.
                return next is ServerEvent.Rectangle { Body: RectangleBody.Rekey } ? throw new MalformedException("Mac uprostřed relace vyměnil klíče") : next;
            }
            try
            {
                await FillAsync(CancellationToken.None).ConfigureAwait(false);
            }
            catch (EndOfStreamException) when (_wire.IsEmpty && _plain.IsEmpty && !_parser.IsInsideUpdate)
            {
                return null;
            }
        }
    }

    /// <summary>Čte naprázdno, dokud se spojení nezavře. Zavření s nepřečtenými daty by druhé straně zahodilo i to, co
    /// jsme poslali naposledy, tedy puštění kláves.</summary>
    public async Task DiscardAsync()
    {
        var waste = new byte[1 << 16];
        try { while (await _stream.ReadAsync(waste).ConfigureAwait(false) > 0) { } }
        catch (Exception) { /* Spojení je zavřené. */ }
        _opener?.Dispose();
    }

    public Task CloseAsync(TimeSpan drainLimit)
    {
        if (_wrapKey is { } key) CryptographicOperations.ZeroMemory(key);
        return _outbound.CloseAsync(drainLimit, _time);
    }

    private async Task<T> ReadAsync<T>(WireParser<T> parse, CancellationToken cancellation)
    {
        T value;
        while (!_wire.TryParse(parse, out value)) await FillAsync(cancellation).ConfigureAwait(false);
        return value;
    }

    private async ValueTask FillAsync(CancellationToken cancellation)
    {
        int count;
        Volatile.Write(ref _waitingSince, Math.Max(1, _time.GetTimestamp()));
        try { count = await _stream.ReadAsync(_wire.Reserve(ReadSize)[..ReadSize], cancellation).ConfigureAwait(false); }
        catch (Exception) when (_outbound.Failure is QueueOverflowException overflow) { throw overflow; }
        finally { Volatile.Write(ref _waitingSince, 0); }
        if (count == 0) throw new EndOfStreamException();
        _wire.Advance(count);
        // Čte vždycky jen jeden, takže stačí, aby hodnotu viděli ostatní.
        Volatile.Write(ref _received, _received + count);
    }
}
