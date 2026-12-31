using RemoteApps.Kit;

namespace RemoteApps.Win.Platform;

/// <summary>
/// Co klávesa píše podle rozložení ve Windows. Rozepsaná mrtvá klávesa se drží tady a ne ve Windows, kde by ji
/// rozbil kterýkoli další dotaz: složí se tak, že se s písmenem přehraje znovu.
/// </summary>
internal sealed unsafe class KeyTranslator
{
    private const byte VkShift = 0x10, VkControl = 0x11, VkAlt = 0x12, VkCapsLock = 0x14, VkSpace = 0x20, VkLeftShift = 0xA0, VkLeftControl = 0xA2, VkRightAlt = 0xA5;
    /// <summary>Příznak `ToUnicodeEx`: neměnit stav klávesnice (Windows 10 1607 a novější).</summary>
    private const uint KeepState = 4;

    private readonly List<KeyTextQuery> _dead = [];

    public KeyText Translate(KeyTextQuery query)
    {
        var layout = Native.GetKeyboardLayout(0);
        if (query.IsShortcut || _dead.Count == 0)
        {
            var single = Ask(query, KeepState, layout);
            if (single.IsDead && !query.IsShortcut) _dead.Add(query);
            return single;
        }
        ClearSystemState(layout);
        foreach (var dead in _dead) Ask(dead, 0, layout);
        var composed = Ask(query, 0, layout);
        ClearSystemState(layout);
        // Některá rozložení skládají i víc mrtvých kláves za sebou.
        if (composed.IsDead) _dead.Add(query); else _dead.Clear();
        return composed;
    }

    /// <summary>Zahodí rozepsanou mrtvou klávesu, i tu, kterou ve Windows nechal jiný program.</summary>
    public void Reset()
    {
        _dead.Clear();
        ClearSystemState(Native.GetKeyboardLayout(0));
    }

    private static void ClearSystemState(nint layout)
    {
        // Mezerník mrtvou klávesu dokončí; víc než pár jich za sebou být nemůže.
        for (var attempt = 0; attempt < 4 && Ask(new(0x39, false, VkSpace, false, false, false), 0, layout).IsDead; attempt++) { }
    }

    private static KeyText Ask(KeyTextQuery query, uint flags, nint layout)
    {
        var state = stackalloc byte[256];
        if (query.Shift) state[VkShift] = state[VkLeftShift] = 0x80;
        if (query.AltGr) state[VkControl] = state[VkLeftControl] = state[VkAlt] = state[VkRightAlt] = 0x80;
        // Caps Lock háček nechává Windows, takže jeho stav platí. Spodní bit je zapnuto.
        if ((Native.GetKeyState(VkCapsLock) & 1) != 0) state[VkCapsLock] = 1;
        const int length = 16;
        var buffer = stackalloc char[length];
        var count = Native.ToUnicodeEx(query.VirtualKey, query.ScanCode, state, buffer, length, flags, layout);
        return count < 0 ? new(null, IsDead: true) : new(count == 0 ? null : new string(buffer, 0, Math.Min(count, length)));
    }
}
