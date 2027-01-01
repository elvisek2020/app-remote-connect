using System.Text.Json;
using static RemoteApps.Kit.JsonFile;

namespace RemoteApps.Kit;

/// <summary>Přístupové údaje: účet, který může používat víc připojení a tunelů. Heslo v nich není, to je v
/// <see cref="ISecretStore"/> pod <see cref="Id"/> jako <see cref="SecretKind.Login"/>.</summary>
public sealed record SharedLogin
{
    public Guid Id { get; init; } = Guid.NewGuid();
    public string Name { get; init; } = "";
    public string Username { get; init; } = "";
    public bool? UsesDeviceKey { get; init; }
    public Guid? ImportedKey { get; init; }

    /// <summary>Klíč použije jen SSH, ostatní připojení se s týmiž údaji přihlašují heslem.</summary>
    public SshLoginMethod SshLogin
    {
        get => SshLoginMethod.Of(ImportedKey, UsesDeviceKey);
        init => (ImportedKey, UsesDeviceKey) = value.Fields;
    }

    /// <summary>Jestli jdou uložit.</summary>
    public bool IsComplete => TextRules.IsName(Name) && TextRules.IsPlain(Name, TextRules.LongestName) && Username.Length > 0 && TextRules.IsAccount(Username)
        && (ImportedKey is null || UsesDeviceKey != true);

    /// <summary>Odstraní mezery, které se do polí dostanou při kopírování.</summary>
    public SharedLogin Trimmed() => this with { Name = Name.Trimmed(), Username = Username.Trimmed() };
}

/// <summary>SSH tunel, který si připojení vybírají. Aplikace pro Windows ho zatím jen uchovává a přenáší.</summary>
public sealed record SshTunnel
{
    public Guid Id { get; init; } = Guid.NewGuid();
    public string Name { get; init; } = "";
    public string Host { get; init; } = "";
    public ushort Port { get; init; } = 22;
    /// <summary>Prázdný může být jen s <see cref="Login"/>.</summary>
    public string Username { get; init; } = "";
    public Guid? Login { get; init; }
    public bool? UsesDeviceKey { get; init; }
    public Guid? ImportedKey { get; init; }

    public SshLoginMethod SshLogin
    {
        get => SshLoginMethod.Of(ImportedKey, UsesDeviceKey);
        init => (ImportedKey, UsesDeviceKey) = value.Fields;
    }

    /// <inheritdoc cref="ConnectionProfile.Server"/>
    public string Server => new Rfb.Core.Desktop.Endpoint(Host, Port).ToString().ToLowerInvariant();

    /// <summary>Číslo, pod kterým se uloží tunel ze souboru, když svoje mít nesmí. Ze stejného tunelu vyjde vždycky stejné, i v aplikaci
    /// pro Apple.</summary>
    internal Guid CopyId => EmbeddedTunnel.DerivedId($"remoteapps-tunnel-copy/1\n{Id.ToString().ToUpperInvariant()}", Host, Port, Username);

    public bool IsComplete => TextRules.IsName(Name) && TextRules.IsPlain(Name, TextRules.LongestName) && Host.Length > 0 && TextRules.IsHost(Host) && Port != 0
        && TextRules.IsAccount(Username) && (Username.Length > 0 || Login is not null) && (ImportedKey is null || UsesDeviceKey != true);

    public SshTunnel Trimmed() => this with { Name = Name.Trimmed(), Host = Host.Trimmed(), Username = Username.Trimmed() };
}

/// <summary>Podoba přístupových údajů v JSON.</summary>
internal static class SharedLoginFile
{
    private const string What = "Přístupové údaje";

    /// <inheritdoc cref="ProfileFile.Decode(ReadOnlyMemory{byte})"/>
    public static SharedLogin Decode(ReadOnlyMemory<byte> data) => Read(What, () =>
    {
        using var document = JsonDocument.Parse(data, Strict);
        var login = Decode(document.RootElement);
        return login.IsComplete ? login : throw new InvalidDataException("Přístupové údaje nejsou úplné.");
    });

    /// <summary>Meze údajů nechává na volajícím.</summary>
    internal static SharedLogin Decode(JsonElement root)
    {
        RequireKnownSchema(root, What);
        return new()
        {
            Id = Required(root, "id").GetGuid(), Name = String(root, "name"), Username = String(root, "username"),
            UsesDeviceKey = Optional(root, "usesDeviceKey")?.GetBoolean(), ImportedKey = Optional(root, "importedKey")?.GetGuid(),
        };
    }

    /// <inheritdoc cref="JsonFile.Encode"/>
    public static byte[] Encode(SharedLogin login, ReadOnlyMemory<byte>? existing) => JsonFile.Encode(_ => new()
    {
        ["schema"] = 1,
        ["id"] = Text(login.Id),
        ["name"] = login.Name,
        ["username"] = login.Username,
        ["usesDeviceKey"] = login.UsesDeviceKey,
        ["importedKey"] = login.ImportedKey is { } key ? Text(key) : null,
    }, existing, What);
}

/// <summary>Podoba SSH tunelu v JSON.</summary>
internal static class SshTunnelFile
{
    private const string What = "SSH tunel";

    /// <inheritdoc cref="ProfileFile.Decode(ReadOnlyMemory{byte})"/>
    public static SshTunnel Decode(ReadOnlyMemory<byte> data) => Read(What, () =>
    {
        using var document = JsonDocument.Parse(data, Strict);
        var tunnel = Decode(document.RootElement);
        return tunnel.IsComplete ? tunnel : throw new InvalidDataException("SSH tunel není úplný.");
    });

    /// <summary>Meze údajů nechává na volajícím.</summary>
    internal static SshTunnel Decode(JsonElement root)
    {
        RequireKnownSchema(root, What);
        return new()
        {
            Id = Required(root, "id").GetGuid(), Name = String(root, "name"), Host = String(root, "host"), Port = Required(root, "port").GetUInt16(),
            Username = String(root, "username"), Login = Optional(root, "login")?.GetGuid(),
            UsesDeviceKey = Optional(root, "usesDeviceKey")?.GetBoolean(), ImportedKey = Optional(root, "importedKey")?.GetGuid(),
        };
    }

    /// <inheritdoc cref="JsonFile.Encode"/>
    public static byte[] Encode(SshTunnel tunnel, ReadOnlyMemory<byte>? existing) => JsonFile.Encode(_ => new()
    {
        ["schema"] = 1,
        ["id"] = Text(tunnel.Id),
        ["name"] = tunnel.Name,
        ["host"] = tunnel.Host,
        ["port"] = tunnel.Port,
        ["username"] = tunnel.Username,
        ["login"] = tunnel.Login is { } login ? Text(login) : null,
        ["usesDeviceKey"] = tunnel.UsesDeviceKey,
        ["importedKey"] = tunnel.ImportedKey is { } key ? Text(key) : null,
    }, existing, What);
}
