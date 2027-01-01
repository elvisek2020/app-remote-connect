using System.Globalization;

namespace RemoteApps.Kit;

/// <summary>Návrh, jak z vlastních údajů uložených u připojení udělat společné. Heslo v něm není.</summary>
/// <param name="Name">Název nových údajů; okno ho smí změnit přes `with`.</param>
/// <param name="HasPassword">Jestli se převezme i uložené heslo.</param>
/// <param name="Existing">Stejné údaje tu už jsou, takže se připojení napojí na ně.</param>
public sealed record LoginProposal(string Name, string Username, SshLoginMethod SshLogin, bool HasPassword, IReadOnlyList<ConnectionProfile> Profiles, SharedLogin? Existing);

/// <param name="Logins">Kolik přístupových údajů přibylo.</param>
/// <param name="Profiles">Kolik připojení je teď používá.</param>
/// <param name="Failures">Co se nepodařilo a proč. Taková připojení zůstala, jak byla.</param>
public sealed record TakeoverResult(int Logins, int Profiles, IReadOnlyList<string> Failures);

public sealed partial class Library
{
    /// <summary>Čím se připojení přihlašuje samo. Dvě se stejnou hodnotou můžou mít společné údaje.</summary>
    private sealed record OwnLogin(string Account, string? Password, SshLoginMethod SshLogin)
    {
        public override string ToString() => "OwnLogin(…)";
    }

    /// <summary>Připojení s vlastním heslem nebo klíčem, sloučená podle účtu, hesla a klíče. Připojení, u kterého je jen jméno,
    /// v návrhu není: jestli je to stejný účet jako jinde, nejde poznat.</summary>
    /// <exception cref="SecretStoreException"/>
    public IReadOnlyList<LoginProposal> ProposeLogins()
    {
        var known = Logins.Logins.GroupBy(login => new OwnLogin(TextRules.Canonical(login.Username), Logins.Password(login), login.SshLogin)).ToDictionary(group => group.Key, group => group.First());
        List<LoginProposal> proposals = [];
        foreach (var group in Profiles.Profiles.Select(profile => (Profile: profile, Own: OwnLoginOf(profile))).Where(item => item.Own is not null).GroupBy(item => item.Own!.Value.Login))
        {
            var (_, own) = group.First();
            IReadOnlyList<ConnectionProfile> profiles = [.. group.Select(item => item.Profile)];
            var existing = known.GetValueOrDefault(group.Key);
            proposals.Add(new(existing?.Name ?? own!.Value.Username, own!.Value.Username, group.Key.SshLogin, group.Key.Password is not null, profiles, existing));
        }
        // Stejné jméno účtu na různých místech potřebuje rozlišit, i od údajů, které tu už jsou.
        var repeated = proposals.Where(proposal => proposal.Existing is null).CountBy(proposal => proposal.Name).Where(count => count.Value > 1).Select(count => count.Key)
            .Concat(Logins.Logins.Select(login => login.Name)).ToHashSet();
        return
        [
            .. proposals.Select(proposal => proposal with
            {
                Name = proposal.Existing is not null ? proposal.Name : NameOf(repeated.Contains(proposal.Name) ? $"{proposal.Name} – {proposal.Profiles[0].DisplayName}" : proposal.Name),
            }),
        ];
    }

    private static string NameOf(string text)
    {
        var name = new StringInfo(TextRules.Plain(text));
        return (name.LengthInTextElements > TextRules.LongestName ? name.SubstringByTextElements(0, TextRules.LongestName) : name.String).Trimmed();
    }

    private (OwnLogin Login, string Username)? OwnLoginOf(ConnectionProfile profile)
    {
        if (Logins.Of(profile) is not null) return null;
        var saved = Secrets.Load(profile.Id) is { Password.Length: > 0 } found && profile.Accepts(found.Server, found.Username) ? found : null;
        var username = profile.Username.Length > 0 ? profile.Username : saved?.Username ?? "";
        // Klíč má smysl jen u terminálu; jinde ho mohl nechat import.
        var key = profile.Kind == ProfileKind.Ssh ? profile.SshLogin : new SshLoginMethod.Password();
        if (username.Length == 0 || !TextRules.IsAccount(username) || saved is null && key is SshLoginMethod.Password) return null;
        return (new(TextRules.Canonical(username), saved?.Password, key), username);
    }

    /// <summary>Uloží návrhy, které uživatel potvrdil. Vlastní heslo se u připojení smaže, až když je u společných údajů.</summary>
    public TakeoverResult Take(IEnumerable<LoginProposal> proposals)
    {
        List<string> failures = [];
        int logins = 0, profiles = 0;
        bool Try(string what, Action save)
        {
            try { save(); return true; }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or SecretStoreException or NewerProfileException)
            {
                failures.Add($"{what}: {error.Message}");
                return false;
            }
        }
        Logins.Together(() => Profiles.Together(() =>
        {
            foreach (var proposal in proposals)
            {
                var login = proposal.Existing ?? new SharedLogin { Name = proposal.Name, Username = proposal.Username, SshLogin = proposal.SshLogin }.Trimmed();
                // Mezi návrhem a potvrzením se mohlo cokoli změnit; platí jen to, co pořád souhlasí.
                OwnLogin? shared = null;
                List<ConnectionProfile> users = [];
                if (!Try($"Údaje {login.Name}", () =>
                {
                    if (proposal.Existing is not null)
                    {
                        if (Logins.Find(login.Id) is not { } current) return;
                        shared = new(TextRules.Canonical(current.Username), Logins.Password(current), current.SshLogin);
                    }
                    foreach (var profile in proposal.Profiles.Select(profile => Profiles.Find(profile.Id)).OfType<ConnectionProfile>())
                        if (OwnLoginOf(profile) is { } own && own.Login == (shared ??= own.Login)) users.Add(profile);
                    if (users.Count == 0 || proposal.Existing is not null) return;
                    if (!login.IsComplete) throw new IOException("Název nejde použít.");
                    // Jméno i heslo se berou z připojení: návrh prošel oknem.
                    Logins.Save(login with { Username = OwnLoginOf(users[0])!.Value.Username, SshLogin = shared!.SshLogin }, shared.Password ?? "");
                    logins++;
                })) continue;
                foreach (var profile in users)
                {
                    Try(profile.DisplayName, () =>
                    {
                        Profiles.Save(profile with { Login = login.Id });
                        profiles++;
                        Secrets.Delete(profile.Id);
                    });
                }
            }
        }));
        return new(logins, profiles, failures);
    }
}
