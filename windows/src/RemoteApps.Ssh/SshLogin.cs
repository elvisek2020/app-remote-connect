// Copyright © 2026 Turing Software, LLC
// SPDX-License-Identifier: Apache-2.0
// Převedeno do C# z Marionette v1.0.2 (RemoteDesktopTransport/SSHConnection.swift), upraveno pro RemoteApps.

using System.Security.Cryptography;
using RemoteApps.Kit;
using Renci.SshNet;
using Renci.SshNet.Common;
using Renci.SshNet.Messages.Transport;
using Renci.SshNet.Security;
using Rfb.Core.Desktop;

namespace RemoteApps.Ssh;

/// <summary>Klíč, kterým se má přihlášení zkusit dřív než heslem.</summary>
/// <param name="Open">Otevře klíč heslem; <see cref="SshKeyImportException"/> znamená, že se to nepovedlo.</param>
internal sealed record SshIdentity(string Name, bool AsksForPassphrase, Func<string?, Key> Open)
{
    public override string ToString() => $"SshIdentity({Name})";
}

/// <summary>
/// Přihlášení v jednom spojení: nejdřív klíč, pak heslo, a kde ho server nebere přímo, tak jako odpověď na jeho otázku.
/// Kterou metodu server chce a v jakém pořadí, řídí SSH.NET. Začíná, až když je server ověřený.
/// </summary>
/// <param name="cancellation">Zrušení celého připojení; přeruší i čekání na uživatele.</param>
internal sealed class SshLogin(Endpoint server, string username, SshIdentity? identity, ISessionPrompts prompts, CancellationToken cancellation)
{
    private const int MaximumAttempts = 3;
    private const string MoreThanPassword = "Server chce při přihlášení víc než heslo, třeba kód z telefonu. To aplikace zatím neumí.";

    private readonly HashSet<string> _rejectedPasswords = [];
    private int _passwordAttempts;
    private bool _isPasswordAccepted;

    /// <summary>Heslo, které otevřelo klíč, i když server potom chtěl ještě heslo k účtu.</summary>
    public string? UnlockedPassphrase { get; private set; }

    /// <summary>Proč se klíč nedal použít. Nic neříká o tom, jestli ho server zná.</summary>
    public string? KeyFailure { get; private set; }

    /// <summary>Server se kvůli klíči rozloučil, místo aby ho odmítl. Bez klíče se s ním ještě domluvit dá.</summary>
    public bool IsKeyUnwelcome { get; private set; }

    /// <param name="started">Zavolá se před každou metodou.</param>
    public AuthenticationMethod[] Methods(Action<Session> started)
    {
        AuthenticationMethod key = new Method(username, "publickey", started, UseKey);
        AuthenticationMethod[] password =
        [
            new Method(username, "password", started, session => UsePassword(session, DirectLogin)),
            new Method(username, "keyboard-interactive", started, session => UsePassword(session, AnsweringLogin)),
        ];
        return identity is null ? password : [key, .. password];
    }

    /// <param name="Next">Co server chce dál, když mu tahle metoda nestačila.</param>
    private readonly record struct Outcome(AuthenticationResult Result, string[]? Next = null);

    private sealed class Method(string username, string name, Action<Session> started, Func<Session, Outcome> authenticate) : AuthenticationMethod(username)
    {
        public override string Name => name;

        public override AuthenticationResult Authenticate(Session session)
        {
            started(session);
            var outcome = authenticate(session);
            AllowedAuthentications = outcome.Next ?? [];
            return outcome.Result;
        }
    }

    private Outcome UseKey(Session session)
    {
        if (Unlock() is not { } key) return new(AuthenticationResult.Failure);
        try
        {
            using var method = new PrivateKeyAuthenticationMethod(username, new SingleKey(SshKeyFile.Algorithm(key)));
            return Try(method, session);
        }
        catch (ConnectionFailedException)
        {
            IsKeyUnwelcome = true;
            throw;
        }
        catch (CryptographicException)
        {
            KeyFailure = $"Klíčem {identity!.Name} se nejde podepsat.";
            return new(AuthenticationResult.Failure);
        }
        finally
        {
            SshKeyFiles.Clear(key);
        }
    }

    private sealed class SingleKey(HostAlgorithm algorithm) : IPrivateKeySource
    {
        public IReadOnlyCollection<HostAlgorithm> HostKeyAlgorithms { get; } = [algorithm];
    }

    private Key? Unlock()
    {
        for (var attempt = 1; ; attempt++)
        {
            var passphrase = identity!.AsksForPassphrase ? Answer(prompts.PassphraseAsync(new(identity.Name, attempt), cancellation)) : null;
            try
            {
                var key = identity.Open(passphrase);
                UnlockedPassphrase = passphrase;
                return key;
            }
            catch (Exception error) when (error is SshKeyImportException or SecretStoreException)
            {
                if (identity.AsksForPassphrase && attempt < MaximumAttempts) continue;
                KeyFailure = $"Klíč {identity.Name} nejde otevřít. {error.Message}";
                return null;
            }
        }
    }

    private Outcome UsePassword(Session session, Func<string, AuthenticationMethod> login)
    {
        // Druhá otázka po přijatém hesle už se ptá na něco jiného.
        if (_isPasswordAccepted) throw new ConnectionFailedException(FailureKind.AuthenticationFailed, MoreThanPassword);
        string? previousFailure = null;
        while (_passwordAttempts < MaximumAttempts)
        {
            var password = Answer(prompts.CredentialsAsync(new(server, ++_passwordAttempts, previousFailure), cancellation)).Password;
            if (_rejectedPasswords.Contains(password))
            {
                previousFailure = "Tohle heslo už server odmítl.";
                continue;
            }
            using var method = login(password);
            var outcome = Try(method, session);
            if (outcome.Result != AuthenticationResult.Failure)
            {
                _isPasswordAccepted = true;
                return outcome;
            }
            _rejectedPasswords.Add(password);
            previousFailure = "Heslo není správné.";
        }
        throw new ConnectionFailedException(FailureKind.AuthenticationFailed, KeyFailure);
    }

    private PasswordAuthenticationMethod DirectLogin(string password)
    {
        var method = new PasswordAuthenticationMethod(username, password);
        method.PasswordExpired += (_, _) =>
            throw new ConnectionFailedException(FailureKind.AuthenticationFailed, "Heslo k účtu vypršelo. Změň ho na serveru.");
        return method;
    }

    /// <summary>Server se místo hesla ptá otázkami. Heslo smí dostat jen na jedinou otázku se skrytou odpovědí.</summary>
    private KeyboardInteractiveAuthenticationMethod AnsweringLogin(string password)
    {
        var method = new KeyboardInteractiveAuthenticationMethod(username);
        var isAnswered = false;
        method.AuthenticationPrompt += (_, challenge) =>
        {
            if (challenge.Prompts.Count == 0) return;
            if (isAnswered || challenge.Prompts is not [{ IsEchoed: false } question])
                throw new ConnectionFailedException(FailureKind.AuthenticationFailed, MoreThanPassword);
            isAnswered = true;
            question.Response = password;
        };
        return method;
    }

    private static Outcome Try(AuthenticationMethod method, Session session)
    {
        try
        {
            var result = method.Authenticate(session);
            return new(result, method.AllowedAuthentications);
        }
        catch (SshConnectionException error) when (error.DisconnectReason is not (DisconnectReason.None or DisconnectReason.ConnectionLost))
        {
            // OpenSSH po posledním povoleném pokusu neodmítne, ale rozloučí se. Kdyby to vypadalo jako výpadek,
            // obnovování spojení by odmítnuté heslo posílalo znovu.
            throw new ConnectionFailedException(FailureKind.AuthenticationFailed, SshFailures.Describe(error), error);
        }
    }

    /// <summary>SSH.NET volá přihlášení ve vlastním vlákně a synchronně, takže se tu na uživatele čeká.</summary>
    private T Answer<T>(ValueTask<T?> question) where T : class
    {
        var answer = question.AsTask().GetAwaiter().GetResult();
        return answer is null || cancellation.IsCancellationRequested ? throw new ConnectionFailedException(FailureKind.Cancelled) : answer;
    }
}
