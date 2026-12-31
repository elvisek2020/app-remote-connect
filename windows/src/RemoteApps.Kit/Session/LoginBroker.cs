using Rfb.Core.Desktop;

namespace RemoteApps.Kit;

/// <summary>Otázka na heslo pro uživatele.</summary>
/// <param name="Username">Účet z profilu k předvyplnění; může být prázdný.</param>
public sealed record LoginPrompt(CredentialRequest Request, string Username);

/// <summary>
/// Odpovídá jádru na otázky na heslo: co ví, doplní sám, na zbytek se zeptá uživatele. Pamatuje si heslo jen pro
/// server a účet, u kterých prošlo. Všechno kromě otázky z jádra běží ve vlákně uživatelského rozhraní.
/// </summary>
public sealed class LoginBroker
{
    private sealed record Question(LoginPrompt Prompt, TaskCompletionSource<Credentials?> Answer);

    private readonly ConnectionProfile _profile;
    private readonly ISecretStore _secrets;
    private readonly SynchronizationContext _ui;
    private Question? _question;
    /// <summary>Co uživatel zadal v tomto pokusu a zatím se neví, jestli to platí.</summary>
    private (Credentials Credentials, bool Remember)? _entered;
    /// <summary>Známé heslo, které v tomto pokusu odešlo.</summary>
    private Credentials? _supplied;
    /// <summary>Heslo, které už jednou prošlo; jen v paměti, pro obnovení spojení.</summary>
    private Credentials? _verified;
    /// <summary>Známé heslo, které Mac odmítl. Podruhé by jen přidalo neúspěšný pokus na účtu.</summary>
    private Credentials? _rejected;

    internal LoginBroker(ConnectionProfile profile, ISecretStore secrets, SynchronizationContext ui)
    {
        _profile = profile;
        _secrets = secrets;
        _ui = ui;
    }

    /// <summary>Otázka, která čeká na odpověď, nebo null.</summary>
    public LoginPrompt? Pending => _question?.Prompt;

    /// <summary>Změnila se <see cref="Pending"/>. Null znamená, že se dialog má zavřít.</summary>
    public event Action? PendingChanged;

    /// <summary>Proč automatické obnovení nemohlo pokračovat bez uživatele.</summary>
    internal SessionState.Failed? AutomaticFailure { get; private set; }

    /// <summary>Odpověď uživatele; null připojení zruší. Odpověď na otázku, která už neplatí, se zahodí.</summary>
    /// <param name="remember">Uloží heslo, ale až když ho Mac přijme.</param>
    public void Answer(LoginPrompt prompt, Credentials? credentials, bool remember = false)
    {
        if (ReferenceEquals(Pending, prompt)) Complete(credentials, remember);
    }

    /// <summary>Zapomene heslo i v běžící relaci. Další připojení se na něj zeptá. Uložené heslo maže volající.</summary>
    public void Forget()
    {
        _verified = _supplied = null;
        if (_entered is { } entered) _entered = entered with { Remember = false };
    }

    /// <summary>Pro jeden pokus o připojení. Automatický pokus se uživatele nikdy neptá.</summary>
    /// <param name="isCurrent">Jestli pokus ještě platí; na otázky starších se odpoví zrušením.</param>
    internal CredentialProvider BeginAttempt(bool automatic, Func<bool> isCurrent)
    {
        AutomaticFailure = null;
        _entered = null;
        _supplied = null;
        return async (request, cancellation) =>
        {
            var answer = new TaskCompletionSource<Credentials?>(TaskCreationOptions.RunContinuationsAsynchronously);
            _ui.Post(_ => Resolve(request, automatic, isCurrent, answer), null);
            // Zrušení dokončí otázku samo, i kdyby vlákno rozhraní už neběželo.
            using var registration = cancellation.Register(() => answer.TrySetResult(null));
            var result = await answer.Task.ConfigureAwait(false);
            if (cancellation.IsCancellationRequested) _ui.Post(_ => Withdraw(answer), null);
            return result;
        };
    }

    private void Resolve(CredentialRequest request, bool automatic, Func<bool> isCurrent, TaskCompletionSource<Credentials?> answer)
    {
        if (answer.Task.IsCompleted) return;
        if (!isCurrent())
        {
            answer.TrySetResult(null);
            return;
        }
        if (request.Attempt == 1 && Known(request.Server) is { } known)
        {
            _supplied = known;
            answer.TrySetResult(known);
            return;
        }
        if (request.Attempt > 1)
        {
            _entered = null;
            Reject();
        }
        if (automatic)
        {
            AutomaticFailure = new(FailureKind.AuthenticationFailed, request.PreviousFailure);
            answer.TrySetResult(null);
            return;
        }
        _question?.Answer.TrySetResult(null);
        _question = new(new(request, _profile.Username), answer);
        PendingChanged?.Invoke();
    }

    /// <summary>Heslo platí jen pro server a účet, u kterých prošlo.</summary>
    private Credentials? Known(Endpoint server)
    {
        if (server.ToString().ToLowerInvariant() != _profile.Server) return null;
        var known = _verified ?? Saved();
        return known == _rejected ? null : known;
    }

    private Credentials? Saved()
    {
        if (_profile.Kind == ProfileKind.Demo) return null;
        SavedCredentials? saved;
        try { saved = _secrets.Load(_profile.Id); } catch (SecretStoreException) { return null; }
        if (saved is null || saved.Server != _profile.Server) return null;
        return _profile.Username.Length == 0 || _profile.Username == saved.Username ? new(saved.Username, saved.Password) : null;
    }

    private void Complete(Credentials? credentials, bool remember)
    {
        if (_question is not { } question) return;
        _question = null;
        if (question.Answer.TrySetResult(credentials) && credentials is not null) _entered = (credentials, remember);
        PendingChanged?.Invoke();
    }

    private void Withdraw(TaskCompletionSource<Credentials?> answer)
    {
        if (_question?.Answer == answer) Complete(null, false);
    }

    /// <summary>Mac odmítl heslo, které se poslalo samo.</summary>
    internal void Reject()
    {
        if (_supplied is null) return;
        _rejected = _supplied;
        _supplied = _verified = null;
    }

    /// <summary>Připojení prošlo, použité heslo platí. Vrací sdělení, když se ho nepodařilo uložit.</summary>
    internal string? Commit()
    {
        string? notice = null;
        if (_entered is { } entered)
        {
            _verified = entered.Credentials;
            if (_profile.Kind != ProfileKind.Demo) notice = Store(entered.Credentials, entered.Remember);
        }
        else if (_supplied is not null)
        {
            _verified = _supplied;
        }
        _entered = null;
        _supplied = null;
        _rejected = null;
        return notice;
    }

    private string? Store(Credentials credentials, bool remember)
    {
        try
        {
            // Bez souhlasu s uložením se smaže i staré heslo: právě neprošlo a příště by přidalo neúspěšný pokus.
            if (remember) _secrets.Save(_profile.Id, new(credentials.Username, credentials.Password, _profile.Server));
            else _secrets.Delete(_profile.Id);
            return null;
        }
        catch (SecretStoreException error)
        {
            return remember ? $"Heslo se nepodařilo uložit. {error.Message}" : null;
        }
    }

    /// <summary>Relace se zavírá: žádná otázka nesmí zůstat viset a heslo nemá v paměti co dělat.</summary>
    internal void Reset()
    {
        _entered = null;
        _supplied = _verified = _rejected = null;
        Complete(null, false);
    }
}
