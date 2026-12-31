using System.Globalization;
using RemoteApps.Kit;

namespace RemoteApps.Win.Platform;

/// <summary>Stav klávesnice pro vzdálené Windows. Volá se z vlákna rozhraní, kterému patří.</summary>
internal static unsafe class KeyboardState
{
    private const int VkCapsLock = 0x14, VkNumLock = 0x90, VkScrollLock = 0x91;

    public static LockState Locks() => new(IsOn(VkCapsLock), IsOn(VkNumLock), IsOn(VkScrollLock));

    private static bool IsOn(int key) => (Native.GetKeyState(key) & 1) != 0;

    /// <summary>Rozložení (KLID). Spodní polovina `GetKeyboardLayout` je jen jazyk a českou QWERTY by zaměnila za QWERTZ.</summary>
    public static uint Layout()
    {
        const int length = 9;
        var name = stackalloc char[length];
        return Native.GetKeyboardLayoutName(name) && uint.TryParse(new ReadOnlySpan<char>(name, length - 1), NumberStyles.AllowHexSpecifier, null, out var layout)
            ? layout
            : (uint)(Native.GetKeyboardLayout(0) & 0xFFFF);
    }
}
