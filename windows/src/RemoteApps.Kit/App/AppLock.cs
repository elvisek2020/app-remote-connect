namespace RemoteApps.Kit;

/// <summary>Jak ověření majitele dopadlo. Všechno kromě <see cref="Verified"/> znamená, že se nic neodemkne.</summary>
public enum OwnerCheck { Verified, Canceled, NotSetUp, ForbiddenByPolicy, Busy, TooManyAttempts, Failed }

/// <summary>Ověření, že u počítače sedí majitel účtu (Windows Hello).</summary>
public interface IOwnerVerifier
{
    /// <summary>Zeptá se uživatele. Nevyhazuje výjimky.</summary>
    /// <param name="reason">Proč se ptá; uvidí to uživatel.</param>
    Task<OwnerCheck> VerifyAsync(string reason);
}

/// <param name="AfterLeaving">Jak dlouho smí být aplikace na pozadí; nula zamkne hned.</param>
/// <param name="WhenIdle">Jak dlouho se smí nic nedít, null nehlídá.</param>
public sealed record LockOptions(bool IsOn, TimeSpan AfterLeaving, TimeSpan? WhenIdle)
{
    public static IReadOnlyList<int> LeavingMinutes { get; } = [0, 1, 5, 15];
    public static IReadOnlyList<int> IdleMinutes { get; } = [5, 15, 30];
    public const int StandardLeavingMinutes = 1;

    /// <summary>Volby ze souboru. Čas, který aplikace nenabízí, nahradí výchozí, aby se zámek nedal nastavit na nikdy.</summary>
    public static LockOptions Of(bool isOn, int leaving, int? idle) => new(isOn,
        TimeSpan.FromMinutes(LeavingMinutes.Contains(leaving) ? leaving : StandardLeavingMinutes),
        idle is { } minutes && IdleMinutes.Contains(minutes) ? TimeSpan.FromMinutes(minutes) : null);

    /// <summary>Změna, kterou by si cizí člověk u odemčené aplikace mohl zámek oslabit. Zapnutí ji chce taky: kdo se neumí
    /// ověřit, by se už nedostal dovnitř.</summary>
    internal bool NeedsOwner(LockOptions next) => IsOn != next.IsOn
        || IsOn && (next.AfterLeaving > AfterLeaving || WhenIdle is { } idle && (next.WhenIdle is not { } longer || longer > idle));
}

/// <summary>
/// Zámek aplikace: kdy se zamkne a co ji odemkne. Skrývá jen okna, data nešifruje. Volá se z vlákna rozhraní.
/// </summary>
/// <param name="time">Hodiny, které jdou jen dopředu a běží i ve spánku.</param>
public sealed class AppLock(TimeProvider time, IOwnerVerifier verifier, LockOptions options)
{
    /// <summary>Po ověření se okno systému zavírá o chvíli později, než přijde výsledek; do té doby je aplikace ještě na pozadí.</summary>
    internal static readonly TimeSpan Grace = TimeSpan.FromSeconds(3);

    private bool _isPresent = true;
    private bool _isVerifying;
    /// <summary>Od kdy je aplikace na pozadí.</summary>
    private long? _leftAt;
    private TimeSpan _shortestAbsence;
    /// <summary>Ověření obličejem systém jako vstup nepočítá, takže nečinnost začíná nejdřív tady.</summary>
    private long _usedAt = time.GetTimestamp();

    public LockOptions Options { get; private set; } = options;
    /// <summary>Po spuštění je zamčeno vždy.</summary>
    public bool IsLocked { get; private set; } = options.IsOn;

    /// <summary>Zamklo nebo odemklo se.</summary>
    public event Action? Changed;

    /// <summary>Zamkne hned. Bez zapnutého zámku nedělá nic, nebylo by jak odemknout.</summary>
    public void Lock()
    {
        if (!Options.IsOn || IsLocked) return;
        IsLocked = true;
        Changed?.Invoke();
    }

    /// <summary>Uživatel do aplikace přišel, nebo z ní odešel: do jiného programu, nebo zamkl Windows.</summary>
    public void SetPresent(bool isPresent)
    {
        if (_isPresent == isPresent) return;
        _isPresent = isPresent;
        if (isPresent)
        {
            // Po probuzení počítače může návrat předběhnout pravidelnou kontrolu.
            LockAfterLeaving();
            _leftAt = null;
            return;
        }
        (_leftAt, _shortestAbsence) = (time.GetTimestamp(), TimeSpan.Zero);
        LockAfterLeaving();
    }

    /// <summary>Pravidelná kontrola.</summary>
    /// <param name="idle">Jak dlouho uživatel nesáhl na klávesnici ani myš.</param>
    public void Check(TimeSpan idle)
    {
        LockAfterLeaving();
        var unused = time.GetElapsedTime(_usedAt);
        if (Options.WhenIdle is { } limit && (idle < unused ? idle : unused) >= limit) Lock();
    }

    private void LockAfterLeaving()
    {
        // Okno Windows Hello aplikaci na pozadí odsune samo.
        if (_isVerifying || _leftAt is not { } left) return;
        var limit = Options.AfterLeaving > _shortestAbsence ? Options.AfterLeaving : _shortestAbsence;
        if (time.GetElapsedTime(left) >= limit) Lock();
    }

    /// <summary>Odemkne, když se majitel ověří.</summary>
    public async Task<OwnerCheck> UnlockAsync()
    {
        if (!IsLocked) return OwnerCheck.Verified;
        var result = await VerifyAsync("Odemknout RemoteApps");
        if (result != OwnerCheck.Verified || !IsLocked) return result;
        IsLocked = false;
        Changed?.Invoke();
        return result;
    }

    /// <summary>Změní volby. Zapnutí, vypnutí a delší časy chtějí ověření majitele; bez něj platí dál ty staré.</summary>
    public async Task<OwnerCheck> ChangeAsync(LockOptions next)
    {
        if (IsLocked) return OwnerCheck.Canceled;
        if (Options.NeedsOwner(next))
        {
            var result = await VerifyAsync(!Options.IsOn ? "Zapnout zámek RemoteApps" : next.IsOn ? "Změnit zámek RemoteApps" : "Vypnout zámek RemoteApps");
            if (result != OwnerCheck.Verified) return result;
            // Mezitím se mohlo zamknout pro nečinnost.
            if (IsLocked) return OwnerCheck.Canceled;
        }
        Options = next;
        _usedAt = time.GetTimestamp();
        return OwnerCheck.Verified;
    }

    private async Task<OwnerCheck> VerifyAsync(string reason)
    {
        if (_isVerifying) return OwnerCheck.Busy;
        _isVerifying = true;
        try
        {
            var result = await verifier.VerifyAsync(reason);
            if (result == OwnerCheck.Verified) _usedAt = time.GetTimestamp();
            return result;
        }
        finally
        {
            _isVerifying = false;
            if (!_isPresent) (_leftAt, _shortestAbsence) = (time.GetTimestamp(), Grace);
        }
    }
}
