using System.Globalization;

namespace RemoteApps.Kit;

/// <summary>Pořadí názvů jako ve Finderu a Průzkumníku: „Mac 2“ patří před „Mac 10“.</summary>
internal static class NaturalOrder
{
    public static int Compare(string left, string right) =>
        CultureInfo.CurrentCulture.CompareInfo.Compare(left, right, CompareOptions.IgnoreCase | CompareOptions.NumericOrdering);
}

/// <summary>
/// Záznamy na disku, jeden soubor JSON na záznam. Poškozený nebo novější soubor zůstane beze změny a ostatní
/// se načtou. Volá se z jednoho vlákna.
/// </summary>
public abstract class RecordStore<T> where T : class
{
    private readonly string _directory;
    private int _batches;

    private protected RecordStore(string directory)
    {
        _directory = directory;
        Reload();
    }

    private protected abstract T Decode(ReadOnlyMemory<byte> data);
    private protected abstract byte[] Encode(T item, ReadOnlyMemory<byte>? existing);
    private protected abstract Guid IdOf(T item);
    private protected abstract string TitleOf(T item);

    /// <summary>Seřazené podle zobrazeného jména.</summary>
    private protected IReadOnlyList<T> Items { get; private set; } = [];

    /// <summary>Názvy souborů, které se nepodařilo přečíst.</summary>
    public IReadOnlyList<string> UnreadableFiles { get; private set; } = [];

    /// <summary>Ty z nich, které uložila novější verze aplikace. Ostatní jsou poškozené.</summary>
    internal IReadOnlyList<string> NewerFiles { get; private set; } = [];

    public event Action? Changed;

    public T? Find(Guid id) => Items.FirstOrDefault(item => IdOf(item) == id);

    /// <summary>Soubor tu je, ale nejde přečíst. Import ho nesmí přepsat.</summary>
    internal bool IsUnreadable(Guid id) => UnreadableFiles.Contains(JsonFile.Name(id), StringComparer.OrdinalIgnoreCase);

    public void Reload()
    {
        List<T> loaded = [];
        List<string> unreadable = [], newer = [];
        var files = Directory.Exists(_directory) ? Directory.GetFiles(_directory) : [];
        foreach (var file in files.Where(file => Path.GetExtension(file) == ".json"))
        {
            var name = Path.GetFileName(file);
            try
            {
                var item = Decode(File.ReadAllBytes(file));
                // Jméno souboru je klíč: kopie pod jiným jménem by přepisovala originál.
                if (name == JsonFile.Name(IdOf(item))) loaded.Add(item); else unreadable.Add(name);
            }
            catch (NewerProfileException error)
            {
                unreadable.Add(name);
                // Kopie pod jiným jménem žádná položka není.
                if (Guid.TryParseExact(Path.GetFileNameWithoutExtension(name), "D", out var id) && (error.Id ?? id) == id) newer.Add(name);
            }
            catch (Exception error) when (error is InvalidDataException or IOException or UnauthorizedAccessException)
            {
                unreadable.Add(name);
            }
        }
        unreadable.Sort(StringComparer.Ordinal);
        (UnreadableFiles, NewerFiles) = (unreadable, newer);
        Publish(loaded);
    }

    /// <summary>Obsah souboru i s poli, která tahle verze nezná; pro export.</summary>
    /// <exception cref="NewerProfileException">Soubor mezitím přepsala novější verze aplikace.</exception>
    internal byte[] Export(T item) => Encode(item, Existing(IdOf(item)));

    /// <param name="beforeWrite">Co se má stát, až je jisté, že soubor jde přepsat.</param>
    private protected void Write(T item, Action? beforeWrite = null)
    {
        Directory.CreateDirectory(_directory);
        var id = IdOf(item);
        var data = Encode(item, Existing(id));
        beforeWrite?.Invoke();
        AtomicFile.Write(PathOf(id), data);
        Publish([.. Items.Where(known => IdOf(known) != id), item]);
    }

    private protected void Remove(Guid id)
    {
        // Bez složky na disku není co mazat a File.Delete by selhal.
        if (File.Exists(PathOf(id))) File.Delete(PathOf(id));
        Publish([.. Items.Where(item => IdOf(item) != id)]);
    }

    /// <summary>Víc změn najednou; seznam se seřadí a ohlásí až po poslední.</summary>
    internal void Together(Action changes)
    {
        _batches++;
        try { changes(); }
        finally
        {
            _batches--;
            Publish([.. Items]);
        }
    }

    private ReadOnlyMemory<byte>? Existing(Guid id) => File.Exists(PathOf(id)) ? File.ReadAllBytes(PathOf(id)) : null;
    private string PathOf(Guid id) => Path.Combine(_directory, JsonFile.Name(id));

    private void Publish(List<T> items)
    {
        if (_batches == 0)
        {
            items.Sort((left, right) => Ordering.CompareTitles(TitleOf(left), IdOf(left), TitleOf(right), IdOf(right)));
        }
        Items = items;
        if (_batches == 0) Changed?.Invoke();
    }
}
