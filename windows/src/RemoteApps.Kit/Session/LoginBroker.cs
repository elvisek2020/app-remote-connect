using Rfb.Core.Desktop;

namespace RemoteApps.Kit;

/// <summary>Otázka pro uživatele. Odpovídá se na ni metodou <c>Answer</c> v <see cref="LoginBroker"/>.</summary>
public abstract record SessionPrompt
{
    private SessionPrompt() { }

    /// <param name="Username">Účet z profilu k předvyplnění; může být prázdný.</param>
    /// <param name="AsksForUsername">False u SSH a s přístupovými údaji: účet je daný a zadává se jen heslo.</param>
    /// <param name="Shared">Přístupové údaje, do kterých se heslo uloží. Používat je můžou i jiná připojení.</param>
    /// <param name="CanRemember">False u rychlého připojení: uložení se ani nenabízí.</param>
    public sealed record Login(CredentialRequest Request, string Username, bool AsksForUsername, SharedLogin? Shared = null, bool CanRemember = true) : SessionPrompt;

    public sealed record Trust(TrustRequest Request) : SessionPrompt
    {
        /// <summary>Server se dřív prokázal jinak. Dá se jen odmítnout.</summary>
        public bool IsChanged => Request.PreviousFingerprint is not null;
    }

    public sealed record Passphrase(PassphraseRequest Request) : SessionPrompt;
}

/// <summary>
/// Odpovídá na otázky při připojování: co ví, doplní sám, na zbytek se zeptá uživatele. Pamatuje si heslo jen pro
/// server a účet, u kterých prošlo. Všechno kromě otázek z jádra běží ve vlákně uživatelského rozhraní.
/// </summary>
public sealed class LoginBroker
{
    private readonly ConnectionProfile _profile;
    private readonly ISecretStore _secrets;
    private readonly ISshKeyStore? _keys;
    private readonly LoginStore? _logins;
    private readonly SynchronizationContext _ui;
    /// <summary>Připojení s účtem a klíčem, které platí pro tuhle relaci, a údaje, ze kterých jsou.</summary>
    private ConnectionProfile _resolved;
    private SharedLogin? _shared;
    /// <summary>Uložené společné heslo při minulém připojení.</summary>
    private Credentials? _savedBefore;
    private Question? _question;
    /// <summary>Co uživatel zadal v tomto pokusu a zatím se neví, jestli to platí.</summary>
    private (Credentials Credentials, bool Remember)? _entered;
    /// <summary>Známé heslo, které v tomto pokusu odešlo.</summary>
    private Credentials? _supplied;
    /// <summary>Heslo, které už jednou prošlo; jen v paměti, pro obnovení spojení.</summary>
    private Credentials? _verified;
    /// <summary>Známé heslo, které server odmítl. Podruhé by jen přidalo neúspěšný pokus na účtu.</summary>
    private Credentials? _rejected;
    /// <summary>Heslo, které už klíč otevřelo; jen v paměti, pro obnovení spojení.</summary>
    private string? _verifiedPassphrase;
    /// <summary>Server schválený jen pro tuhle relaci. Platí i pro její obnovení, jiný klíč nebo certifikát už ne.</summary>
    private TrustRequest? _approvedOnce;

    internal LoginBroker(ConnectionProfile profile, ISecretStore secrets, SynchronizationContext ui, ISshKeyStore? keys = null, LoginStore? logins = null, bool isTemporary = false)
    {
        _profile = _resolved = profile;
        _secrets = secrets;
        _ui = ui;
        _keys = keys;
        _logins = logins;
        IsTemporary = isTemporary;
    }

    /// <summary>Rychlé připojení mimo seznam: heslo se nikam neuloží a po konci relace nezůstane ani v paměti.</summary>
    public bool IsTemporary { get; }

    /// <summary>Převezme přihlášení, které prošlo v jiném okně téhož připojení, aby se na heslo nebylo potřeba ptát znovu. Heslo zůstane
    /// jen v paměti a platí dál jen pro stejný server a účet: kdyby se účet mezitím změnil, zahodí ho <see cref="Resolve()"/>.</summary>
    internal void TakeOver(LoginBroker other)
    {
        if (other._profile.Id != _profile.Id || !other._profile.LeadsLike(_profile)) return;
        (_resolved, _shared, _savedBefore) = (other._resolved, other._shared, other._savedBefore);
        (_verified, _verifiedPassphrase) = (other._verified, other._verifiedPassphrase);
    }

    /// <summary>Otázka, která čeká na odpověď, nebo null.</summary>
    public SessionPrompt? Pending => _question?.Prompt;

    /// <summary>Změnila se <see cref="Pending"/>. Null znamená, že se dialog má zavřít.</summary>
    public event Action? PendingChanged;

    /// <summary>Proč automatické obnovení nemohlo pokračovat bez uživatele.</summary>
    internal SessionState.Failed? AutomaticFailure { get; private set; }

    /// <summary>Uživatel zrušil otázku na heslo ke klíči, takže se místo něj nemá ptát na heslo k účtu.</summary>
    internal bool IsCancelled { get; private set; }

    /// <summary>Účet a klíč, kterými se má uživatelem spuštěné připojení přihlásit. Údaje se mezitím mohly změnit.</summary>
    internal ConnectionProfile Resolve()
    {
        var old = (_resolved.Username, _resolved.SshLogin, _shared?.Id);
        _resolved = _logins?.Resolve(_profile) ?? _profile;
        _shared = _logins?.Of(_profile);
        if (old != (_resolved.Username, _resolved.SshLogin, _shared?.Id))
        {
            _verified = _rejected = null;
            _verifiedPassphrase = null;
        }
        // Společné heslo mohl uživatel mezitím změnit ve správě údajů nebo u jiného připojení. To nové má přednost.
        var saved = _shared is null ? null : Saved();
        if (saved is not null && saved != _savedBefore) _verified = null;
        _savedBefore = saved;
        return _resolved;
    }

    // Odpovědi uživatele. Odpověď na otázku, která už neplatí, se zahodí.

    /// <summary>Null připojení zruší.</summary>
    /// <param name="remember">Uloží heslo, ale až když ho server přijme.</param>
    public void Answer(SessionPrompt.Login prompt, Credentials? credentials, bool remember = false)
    {
        // Účet přístupových údajů se při připojování nemění, ani kdyby okno poslalo jiný.
        if (prompt.Shared is not null) credentials = credentials is null ? null : credentials with { Username = prompt.Username };
        if (!Settle(prompt, credentials)) return;
        if (credentials is not null) _entered = (credentials, remember && !IsTemporary);
        PendingChanged?.Invoke();
    }

    /// <summary>Změněný klíč se nedá odkliknout; nejdřív je potřeba vědomě zapomenout ten starý.</summary>
    public void Answer(SessionPrompt.Trust prompt, TrustAnswer answer)
    {
        if (prompt.IsChanged) answer = TrustAnswer.Refuse;
        if (!Settle(prompt, answer)) return;
        _approvedOnce = answer == TrustAnswer.Once ? prompt.Request : null;
        PendingChanged?.Invoke();
    }

    /// <summary>Null zruší celé připojení.</summary>
    public void Answer(SessionPrompt.Passphrase prompt, string? passphrase)
    {
        if (!Settle(prompt, passphrase)) return;
        IsCancelled = passphrase is null;
        PendingChanged?.Invoke();
    }

    /// <summary>Zapomene hesla i v běžící relaci. Další připojení se na ně zeptá. Uložené heslo maže volající.</summary>
    public void Forget()
    {
        _verified = _supplied = null;
        _verifiedPassphrase = null;
        if (_entered is { } entered) _entered = entered with { Remember = false };
    }

    /// <summary>Klíč byl smazaný: běžící relace pokračuje, ale znovu se jím nepřihlásí.</summary>
    public void ForgetPassphrase() => _verifiedPassphrase = null;

    /// <summary>Pro jeden pokus o připojení. Automatický pokus se uživatele nikdy neptá.</summary>
    /// <param name="isCurrent">Jestli pokus ještě platí; na otázky starších se odpoví zrušením.</param>
    internal ISessionPrompts BeginAttempt(bool automatic, Func<bool> isCurrent)
    {
        AutomaticFailure = null;
        IsCancelled = false;
        _entered = null;
        _supplied = null;
        return new Attempt(this, automatic, isCurrent);
    }

    private sealed class Attempt(LoginBroker owner, bool automatic, Func<bool> isCurrent) : ISessionPrompts
    {
        public ValueTask<Credentials?> CredentialsAsync(CredentialRequest request, CancellationToken cancellation) =>
            AskAsync<Credentials>(answer => owner.Resolve(request, automatic, answer), cancellation);

        public ValueTask<TrustAnswer> TrustAsync(TrustRequest request, CancellationToken cancellation) =>
            AskAsync<TrustAnswer>(answer => owner.Resolve(request, automatic, answer), cancellation);

        public ValueTask<string?> PassphraseAsync(PassphraseRequest request, CancellationToken cancellation) =>
            AskAsync<string>(answer => owner.Resolve(request, automatic, answer), cancellation);

        /// <summary>Zrušení je vždycky výchozí hodnota: null, u důvěry <see cref="TrustAnswer.Refuse"/>.</summary>
        private async ValueTask<T?> AskAsync<T>(Action<TaskCompletionSource<T?>> resolve, CancellationToken cancellation)
        {
            var answer = new TaskCompletionSource<T?>(TaskCreationOptions.RunContinuationsAsynchronously);
            owner._ui.Post(_ =>
            {
                if (answer.Task.IsCompleted) return;
                if (isCurrent() && !owner.IsCancelled) resolve(answer); else answer.TrySetResult(default);
            }, null);
            // Zrušení dokončí otázku samo, i kdyby vlákno rozhraní už neběželo.
            using var registration = cancellation.Register(() => answer.TrySetResult(default));
            var result = await answer.Task.ConfigureAwait(false);
            if (cancellation.IsCancellationRequested) owner._ui.Post(_ => { if (owner._question?.Answer == answer) owner.Withdraw(); }, null);
            return result;
        }
    }

    private abstract record Question(SessionPrompt Prompt, object Answer)
    {
        public abstract void Cancel();
    }

    private sealed record Question<T>(SessionPrompt Prompt, TaskCompletionSource<T?> Source) : Question(Prompt, Source)
    {
        public override void Cancel() => Source.TrySetResult(default);
    }

    private void Resolve(CredentialRequest request, bool automatic, TaskCompletionSource<Credentials?> answer)
    {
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
        if (automatic) Fail(new(FailureKind.AuthenticationFailed, request.PreviousFailure), answer);
        else Ask(new SessionPrompt.Login(request, _resolved.Username, AsksForUsername: _shared is null && _profile.Kind != ProfileKind.Ssh, _shared, CanRemember: !IsTemporary), answer);
    }

    private void Resolve(TrustRequest request, bool automatic, TaskCompletionSource<TrustAnswer> answer)
    {
        if (!automatic) Ask(new SessionPrompt.Trust(request), answer);
        else if (request == _approvedOnce) answer.TrySetResult(TrustAnswer.Once);
        else Fail(new(FailureKind.HostKeyRejected), answer);
    }

    private void Resolve(PassphraseRequest request, bool automatic, TaskCompletionSource<string?> answer)
    {
        if (request.Attempt == 1 && (_verifiedPassphrase ?? SavedPassphrase()) is { } known) answer.TrySetResult(known);
        else if (automatic) Fail(new(FailureKind.AuthenticationFailed, "Ke klíči je potřeba znovu zadat heslo."), answer);
        else Ask(new SessionPrompt.Passphrase(request), answer);
    }

    private void Fail<T>(SessionState.Failed failure, TaskCompletionSource<T?> answer)
    {
        AutomaticFailure = failure;
        answer.TrySetResult(default);
    }

    private void Ask<T>(SessionPrompt prompt, TaskCompletionSource<T?> answer)
    {
        _question?.Cancel();
        _question = new Question<T>(prompt, answer);
        PendingChanged?.Invoke();
    }

    /// <summary>Předá odpověď a otázku zavře. False znamená, že otázka už neplatila.</summary>
    private bool Settle<T>(SessionPrompt prompt, T? answer)
    {
        if (_question is not Question<T> question || !ReferenceEquals(question.Prompt, prompt)) return false;
        // Otázku mohlo mezitím zrušit jádro; oznámí to až zpráva, která je na cestě.
        if (!question.Source.TrySetResult(answer)) return false;
        _question = null;
        return true;
    }

    private void Withdraw()
    {
        if (_question is not { } question) return;
        _question = null;
        question.Cancel();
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
        if (IsTemporary) return null;
        SavedCredentials? saved;
        try
        {
            if (_shared is not null) return _logins!.Password(_shared) is { Length: > 0 } password ? new(_shared.Username, password) : null;
            saved = _secrets.Load(_profile.Id);
        }
        catch (SecretStoreException) { return null; }
        return saved is not null && _profile.Accepts(saved.Server, saved.Username) ? new(saved.Username, saved.Password) : null;
    }

    private string? SavedPassphrase()
    {
        if (_resolved.SshLogin is not SshLoginMethod.ImportedKey(var id)) return null;
        try { return _keys?.Load(id)?.Passphrase; } catch (SecretStoreException) { return null; }
    }

    /// <summary>Server odmítl heslo, které se poslalo samo.</summary>
    internal void Reject()
    {
        if (_supplied is null) return;
        _rejected = _supplied;
        _supplied = _verified = null;
    }

    /// <summary>Připojení prošlo, použitá hesla platí. Vrací sdělení, když se heslo nepodařilo uložit.</summary>
    /// <param name="passphrase">Heslo, které při tom otevřelo klíč.</param>
    internal string? Commit(string? passphrase = null)
    {
        string? notice = null;
        _verifiedPassphrase = passphrase;
        if (_entered is { } entered)
        {
            _verified = entered.Credentials;
            notice = Store(entered.Credentials, entered.Remember);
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
        if (IsTemporary) return null;
        try
        {
            if (_shared is not null)
            {
                // Heslo, které neprošlo tady, může jinde platit, takže se bez souhlasu nemaže.
                return !remember || _logins!.Remember(_shared, credentials.Password) ? null : "Heslo se neuložilo, přístupové údaje se mezitím změnily.";
            }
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

    /// <summary>Relace se zavírá: žádná otázka nesmí zůstat viset a hesla nemají v paměti co dělat.</summary>
    internal void Reset()
    {
        _entered = null;
        _supplied = _verified = _rejected = _savedBefore = null;
        _verifiedPassphrase = null;
        _approvedOnce = null;
        Withdraw();
    }
}
