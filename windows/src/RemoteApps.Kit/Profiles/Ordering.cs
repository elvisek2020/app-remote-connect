namespace RemoteApps.Kit;

/// <summary>Ruční pořadí sourozenců podle docs/FORMAT.md.</summary>
internal static class Ordering
{
    /// <summary>Větší číslo by v JSON některé nástroje zaokrouhlily.</summary>
    public const long Largest = (1L << 53) - 1;
    private const long Step = 1024;

    /// <summary>Nejdřív očíslované vzestupně, pak ostatní; při shodě podle názvu a čísla položky.</summary>
    public static IReadOnlyList<T> Sorted<T>(IEnumerable<T> items, Func<T, long?> order, Func<T, string> title, Func<T, Guid> id)
    {
        List<T> sorted = [.. items];
        sorted.Sort((left, right) =>
        {
            var byOrder = (order(left) ?? long.MaxValue).CompareTo(order(right) ?? long.MaxValue);
            return byOrder != 0 ? byOrder : CompareTitles(title(left), id(left), title(right), id(right));
        });
        return sorted;
    }

    public static int CompareTitles(string left, Guid leftId, string right, Guid rightId)
    {
        var order = NaturalOrder.Compare(left, right);
        return order != 0 ? order : CompareIds(leftId, rightId);
    }

    /// <summary>Jako text, ne jako <see cref="Guid.CompareTo(Guid)"/>: pořadí musí být stejné i v aplikaci pro Apple.</summary>
    public static int CompareIds(Guid left, Guid right) => string.CompareOrdinal(JsonFile.Text(left), JsonFile.Text(right));

    /// <summary>Čísla všech sourozenců i s položkou vloženou na místo <paramref name="index"/>. Když je mezi sousedy místo,
    /// změní se jen ona, jinak se očíslují všichni.</summary>
    /// <param name="others">Čísla ostatních sourozenců v pořadí, v jakém jsou vidět.</param>
    public static IReadOnlyList<long?> Insert(IReadOnlyList<long?> others, int index)
    {
        // Jediná položka žádné číslo nepotřebuje.
        if (others.Count == 0) return [null];
        long? middle = (index > 0, index < others.Count) switch
        {
            (true, true) => others[index - 1] is { } low && others[index] is { } high && high - low >= 2 ? low + (high - low) / 2 : null,
            (false, _) => others[0] is > 0 and var first ? first / 2 : null,
            _ => others[^1] is <= Largest - Step and var last ? last + Step : null,
        };
        if (middle is not null) return [.. others.Take(index), middle, .. others.Skip(index)];
        return [.. Enumerable.Range(1, others.Count + 1).Select(number => (long?)(number * Step))];
    }
}
