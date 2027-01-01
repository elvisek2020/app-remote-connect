using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using RemoteApps.Kit;

namespace RemoteApps.Win.Platform;

/// <summary>Hesla ve Správci přihlašovacích údajů Windows. Zůstávají na tomto počítači a účtu, do domény se nešíří.</summary>
internal sealed unsafe class CredentialStore : ISecretStore
{
    /// <summary>Jméno u připojení se nesmí změnit, uživatelé pod ním už hesla mají.</summary>
    private static string Target(Guid id, SecretKind kind) => kind switch
    {
        SecretKind.Connection => $"RemoteApps/screen-sharing/{id:D}",
        SecretKind.Login => $"RemoteApps/login/{id:D}",
        _ => throw new ArgumentOutOfRangeException(nameof(kind)),
    };

    public SavedCredentials? Load(Guid id, SecretKind kind = SecretKind.Connection)
    {
        Native.Credential* credential;
        if (!Native.CredRead(Target(id, kind), Native.CredentialTypeGeneric, 0, &credential))
        {
            var error = Marshal.GetLastPInvokeError();
            return error == Native.ErrorNotFound ? null : throw Failure("přečíst", error);
        }
        var blob = new Span<byte>(credential->Blob, (int)credential->BlobSize);
        try
        {
            // Server je u hesla, aby se nedaly změnit jedno bez druhého. Pole pro poznámku je na adresu krátké.
            var separator = blob.IndexOf((byte)0);
            if (separator < 0 || credential->UserName is null) return null;
            return new(new string(credential->UserName), Encoding.UTF8.GetString(blob[(separator + 1)..]), Encoding.UTF8.GetString(blob[..separator]));
        }
        finally
        {
            CryptographicOperations.ZeroMemory(blob);
            Native.CredFree(credential);
        }
    }

    public void Save(Guid id, SavedCredentials credentials, SecretKind kind = SecretKind.Connection)
    {
        // Připnuté pole sběrač paměti nepřesune, takže po něm nikde nezůstane nesmazaná kopie.
        var blob = GC.AllocateArray<byte>(Encoding.UTF8.GetByteCount(credentials.Server) + 1 + Encoding.UTF8.GetByteCount(credentials.Password), pinned: true);
        try
        {
            if (blob.Length > Native.CredentialMaximumSize) throw new SecretStoreException("Heslo je pro Správce přihlašovacích údajů moc dlouhé.");
            var separator = Encoding.UTF8.GetBytes(credentials.Server, blob);
            Encoding.UTF8.GetBytes(credentials.Password, blob.AsSpan(separator + 1));
            fixed (char* target = Target(id, kind), username = credentials.Username)
            fixed (byte* bytes = blob)
            {
                var credential = new Native.Credential
                {
                    Type = Native.CredentialTypeGeneric,
                    TargetName = target,
                    BlobSize = (uint)blob.Length,
                    Blob = bytes,
                    Persist = Native.CredentialPersistLocalMachine,
                    UserName = username,
                };
                if (!Native.CredWrite(&credential, 0)) throw Failure("uložit", Marshal.GetLastPInvokeError());
            }
        }
        finally
        {
            CryptographicOperations.ZeroMemory(blob);
        }
    }

    public void Delete(Guid id, SecretKind kind = SecretKind.Connection)
    {
        if (Native.CredDelete(Target(id, kind), Native.CredentialTypeGeneric, 0)) return;
        var error = Marshal.GetLastPInvokeError();
        if (error != Native.ErrorNotFound) throw Failure("smazat", error);
    }

    private static SecretStoreException Failure(string what, int error) =>
        new($"Správce přihlašovacích údajů nedovolil heslo {what}: {Marshal.GetPInvokeErrorMessage(error).Trim()} (chyba {error})");
}
