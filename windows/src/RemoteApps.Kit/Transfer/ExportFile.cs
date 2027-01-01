using System.Buffers.Text;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace RemoteApps.Kit;

public enum ExportProblem { NotAnExport, Newer, TooLarge, Unsupported, WrongPassword, Unreadable, TooManyProfiles, TooManyFolders, TooManyLogins, TooManyTunnels, TooManyKeys }

/// <summary>Proč soubor s připojeními nejde použít. Text je pro uživatele a nikdy neobsahuje nic z obsahu.</summary>
public sealed class ExportException(ExportProblem problem) : Exception(Explain(problem))
{
    public ExportProblem Problem => problem;

    private static string Explain(ExportProblem problem) => problem switch
    {
        ExportProblem.Newer => "Soubor vytvořila novější verze aplikace. Nejdřív aktualizuj tuhle.",
        ExportProblem.TooLarge => "Soubor je moc velký, export má nejvýš 16 MB.",
        ExportProblem.Unsupported => "Soubor je poškozený, nebo je zašifrovaný způsobem, který aplikace neumí.",
        ExportProblem.WrongPassword => "Heslo nesouhlasí, nebo je soubor poškozený.",
        ExportProblem.Unreadable => "Heslo souhlasí, ale obsah souboru nejde přečíst. Nic se neuložilo.",
        ExportProblem.TooManyProfiles => $"Do jednoho souboru se vejde nejvýš {ExportContent.MostItems} připojení. Smaž ta, která už nepotřebuješ, a zkus to znovu.",
        ExportProblem.TooManyFolders => $"Do jednoho souboru se vejde nejvýš {ExportContent.MostItems} složek. Smaž ty, které už nepotřebuješ, a zkus to znovu.",
        ExportProblem.TooManyLogins => $"Do jednoho souboru se vejde nejvýš {ExportContent.MostLogins} přístupových údajů. Smaž ty, které už nepotřebuješ, a zkus to znovu.",
        ExportProblem.TooManyTunnels => $"Do jednoho souboru se vejde nejvýš {ExportContent.MostLogins} SSH tunelů. Smaž ty, které už nepotřebuješ, a zkus to znovu.",
        ExportProblem.TooManyKeys => $"Do jednoho souboru se vejde nejvýš {ExportContent.MostKeys} SSH klíčů. Smaž ty, které už nepotřebuješ, nebo exportuj bez hesel a klíčů.",
        _ => "Tohle není soubor s připojeními z RemoteApps.",
    };
}

/// <summary>Obálka exportu podle docs/FORMAT.md: co je vidět bez hesla. Obsah ověří až <see cref="Decrypt"/>.</summary>
public sealed class ExportFile
{
    public const string Extension = ".remoteapps";
    public const int Largest = 16 * 1024 * 1024;
    /// <summary>Nejkratší heslo pro export, ve znacích, jak je vidí uživatel.</summary>
    public const int ShortestPassword = 8;

    internal const int Iterations = 600_000;
    private const int FewestIterations = 100_000, MostIterations = 5_000_000;
    private const int KeyLength = 32, SaltLength = 16, NonceLength = 12, TagLength = 16;
    private const string Format = "remoteapps-export", Derivation = "pbkdf2-hmac-sha256", Cipher = "aes-256-gcm";

    private static readonly JsonSerializerOptions Readable = new()
    {
        WriteIndented = true,
        NewLine = "\n",
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    private readonly int _iterations;
    private readonly byte[] _salt, _nonce, _data;

    private ExportFile(int iterations, byte[] salt, byte[] nonce, byte[] data) => (_iterations, _salt, _nonce, _data) = (iterations, salt, nonce, data);

    public static bool IsLongEnough(string password) => new StringInfo(Normalized(password)).LengthInTextElements >= ShortestPassword;

    /// <exception cref="ExportException"/>
    /// <exception cref="IOException"/>
    /// <exception cref="UnauthorizedAccessException"/>
    public static ExportFile ReadFile(string path)
    {
        using var file = File.OpenRead(path);
        // Délka se zjišťuje čtením; soubor se mezitím může měnit.
        var data = new byte[(int)Math.Min(file.Length, Largest) + 1];
        return Parse(data.AsMemory(0, file.ReadAtLeast(data, data.Length, throwOnEndOfStream: false)));
    }

    /// <summary>Zkontroluje všechno, co jde bez hesla, hlavně počet kol: určuje ho cizí soubor.</summary>
    /// <exception cref="ExportException"/>
    public static ExportFile Parse(ReadOnlyMemory<byte> file)
    {
        if (file.Length > Largest) throw new ExportException(ExportProblem.TooLarge);
        JsonDocument document;
        try { document = JsonDocument.Parse(file, JsonFile.Strict); }
        catch (JsonException) { throw new ExportException(ExportProblem.NotAnExport); }
        using (document)
        {
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object || Text(root, "format") != Format) throw new ExportException(ExportProblem.NotAnExport);
            var version = Number(root, "version");
            // Novější verze může mít všechno ostatní jinak.
            if (version > 1) throw new ExportException(ExportProblem.Newer);
            if (version == 1 && Part(root, "kdf") is { } kdf && Part(root, "cipher") is { } cipher
                && Text(kdf, "name") == Derivation && Number(kdf, "iterations") is >= FewestIterations and <= MostIterations and var iterations
                && Data(kdf, "salt") is { Length: >= SaltLength and <= 64 } salt
                && Text(cipher, "name") == Cipher && Data(cipher, "nonce") is { Length: NonceLength } nonce
                && Data(root, "data") is { Length: >= TagLength } data)
                return new((int)iterations, salt, nonce, data);
            throw new ExportException(ExportProblem.Unsupported);
        }
    }

    private static JsonElement? Part(JsonElement parent, string name) => parent.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Object ? value : null;
    private static string? Text(JsonElement parent, string name) => parent.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
    private static long Number(JsonElement parent, string name) =>
        parent.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out var number) ? number : 0;
    private static byte[]? Data(JsonElement parent, string name) =>
        parent.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String && value.TryGetBytesFromBase64(out var data) ? data : null;

    /// <summary>Odvození klíče je schválně pomalé, takže patří mimo vlákno rozhraní. Výsledek má volající po použití smazat.</summary>
    /// <exception cref="ExportException"/>
    public byte[] Decrypt(string password)
    {
        var content = GC.AllocateUninitializedArray<byte>(_data.Length - TagLength, pinned: true);
        try
        {
            WithKey(password, _salt, _iterations, cipher => cipher.Decrypt(_nonce, _data.AsSpan(..^TagLength), _data.AsSpan(^TagLength..), content, Authenticated(_iterations)));
            return content;
        }
        catch (AuthenticationTagMismatchException)
        {
            CryptographicOperations.ZeroMemory(content);
            throw new ExportException(ExportProblem.WrongPassword);
        }
    }

    /// <summary>Zašifruje obsah s novou solí a nonce. Klíč se odvozuje pomalu, takže patří mimo vlákno rozhraní.</summary>
    /// <exception cref="ExportException">Výsledek by žádná aplikace nepřečetla, protože je moc velký.</exception>
    public static byte[] Encrypt(byte[] content, string password)
    {
        if (!IsLongEnough(password)) throw new ArgumentException("Heslo pro export je moc krátké.", nameof(password));
        if (Base64.GetMaxEncodedToUtf8Length(Math.Min(content.Length, Largest)) > Largest - 1024) throw new ExportException(ExportProblem.TooLarge);
        byte[] salt = RandomNumberGenerator.GetBytes(SaltLength), nonce = RandomNumberGenerator.GetBytes(NonceLength), data = new byte[content.Length + TagLength];
        WithKey(password, salt, Iterations, cipher => cipher.Encrypt(nonce, content, data.AsSpan(..^TagLength), data.AsSpan(^TagLength..), Authenticated(Iterations)));
        return JsonSerializer.SerializeToUtf8Bytes(new
        {
            format = Format,
            version = 1,
            kdf = new { name = Derivation, iterations = Iterations, salt },
            cipher = new { name = Cipher, nonce },
            data,
        }, Readable);
    }

    /// <summary>Parametry, které jsou v souboru nešifrované, ale nikdo je nesmí změnit.</summary>
    private static byte[] Authenticated(int iterations) => Encoding.ASCII.GetBytes(string.Create(CultureInfo.InvariantCulture, $"{Format}/1/{Derivation}/{iterations}/{Cipher}"));

    private static void WithKey(string password, byte[] salt, int iterations, Action<AesGcm> work)
    {
        var text = Normalized(password);
        byte[] bytes = GC.AllocateArray<byte>(Encoding.UTF8.GetByteCount(text), pinned: true), key = GC.AllocateArray<byte>(KeyLength, pinned: true);
        try
        {
            Encoding.UTF8.GetBytes(text, bytes);
            Rfc2898DeriveBytes.Pbkdf2(bytes, salt, key, iterations, HashAlgorithmName.SHA256);
            using var cipher = new AesGcm(key, TagLength);
            work(cipher);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(bytes);
            CryptographicOperations.ZeroMemory(key);
        }
    }

    /// <summary>Mac a Windows skládají háčky a čárky různě; stejné heslo musí dát stejný klíč.</summary>
    private static string Normalized(string password)
    {
        try { return password.Normalize(NormalizationForm.FormC); }
        // Půlka znaku mimo základní rovinu. Kódování UTF-8 ji nahradí, a to pokaždé stejně.
        catch (ArgumentException) { return password; }
    }
}
