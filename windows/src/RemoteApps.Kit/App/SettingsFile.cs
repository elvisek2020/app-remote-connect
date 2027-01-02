using System.Text.Json;
using System.Text.Json.Nodes;

namespace RemoteApps.Kit;

public enum SettingsProblem
{
    None,
    /// <summary>Některé hodnoty nešly přečíst a platí pro ně výchozí; ostatní zůstaly.</summary>
    Partial,
    /// <summary>Soubor není platný, takže platí výchozí volby.</summary>
    Damaged,
    /// <summary>Soubor tu je, ale nejde otevřít. Možná je v pořádku, takže se do něj nezapisuje.</summary>
    Unavailable,
}

/// <summary>
/// Místní volby v jednom souboru JSON. Je mezi nimi i zámek aplikace, takže se nesmějí potichu vrátit na výchozí: co nejde přečíst,
/// zůstane stranou v kopii a aplikace o tom ví.
/// </summary>
public sealed class SettingsFile(string path)
{
    /// <summary>Jak dlouho čekat, než soubor pustí jiný program, třeba zálohování.</summary>
    internal IReadOnlyList<TimeSpan> Delays { get; init; } = [.. new[] { 50, 100, 200, 400 }.Select(milliseconds => TimeSpan.FromMilliseconds(milliseconds))];

    /// <summary>Původní obsah není nikde jinde, takže se nesmí přepsat.</summary>
    private bool _isProtected;

    public SettingsProblem Problem { get; private set; }

    /// <summary>Poškozený soubor odloží do kopie a zapíše, co z něj přečíst šlo. Další čtení už nic nepozná, takže to smí volat jen ten,
    /// kdo o <see cref="Problem"/> uživateli řekne.</summary>
    public T Load<T>() where T : class, new() => Load<T>(repairs: true);

    /// <summary>Jen přečte a poškozený soubor nechá, jak je. Zapsat se přes něj pak nedá.</summary>
    public T Peek<T>() where T : class, new() => Load<T>(repairs: false);

    private T Load<T>(bool repairs) where T : class, new()
    {
        (Problem, _isProtected) = (SettingsProblem.None, false);
        byte[]? data;
        try { data = Read(); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            (Problem, _isProtected) = (SettingsProblem.Unavailable, true);
            return new();
        }
        if (data is null) return new();
        try
        {
            if (JsonSerializer.Deserialize<T>(data) is { } whole) return whole;
        }
        catch (JsonException) { }

        var (value, problem) = Salvage<T>(data);
        Problem = problem;
        if (!repairs)
        {
            _isProtected = true;
            return value;
        }
        try
        {
            File.Copy(path, Path.ChangeExtension(path, $"damaged-{Guid.NewGuid():D}.json"));
            // Hned, aby i příští spuštění platilo to, co se povedlo přečíst.
            Save(value);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { _isProtected = true; }
        return value;
    }

    /// <summary>Každou hodnotu přečte zvlášť, takže chyba v jedné nezahodí ostatní, hlavně ne zámek.</summary>
    private static (T Value, SettingsProblem Problem) Salvage<T>(byte[] data) where T : class, new()
    {
        try
        {
            using var document = JsonDocument.Parse(data);
            if (document.RootElement.ValueKind != JsonValueKind.Object) return (new(), SettingsProblem.Damaged);
            var good = new JsonObject();
            foreach (var property in document.RootElement.EnumerateObject())
            {
                JsonObject With(JsonObject fields)
                {
                    fields[property.Name] = JsonNode.Parse(property.Value.GetRawText());
                    return fields;
                }
                try { With([]).Deserialize<T>(); }
                catch (JsonException) { continue; }
                With(good);
            }
            return (good.Deserialize<T>() ?? new(), SettingsProblem.Partial);
        }
        catch (JsonException) { return (new(), SettingsProblem.Damaged); }
    }

    /// <returns>Null, když soubor ještě není.</returns>
    private byte[]? Read()
    {
        for (var attempt = 0; ; attempt++)
        {
            try { return File.ReadAllBytes(path); }
            catch (Exception error) when (error is FileNotFoundException or DirectoryNotFoundException) { return null; }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException && attempt < Delays.Count) { Thread.Sleep(Delays[attempt]); }
        }
    }

    /// <returns>False, když se nezapsalo; volba pak jen neplatí příště.</returns>
    public bool Save<T>(T value)
    {
        if (_isProtected) return false;
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            AtomicFile.Write(path, JsonSerializer.SerializeToUtf8Bytes(value));
            return true;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return false; }
    }
}
