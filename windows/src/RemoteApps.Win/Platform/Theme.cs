using System.Windows;
using System.Windows.Media;
using Microsoft.Win32;
using RemoteApps.Kit;

namespace RemoteApps.Win.Platform;

/// <summary>Světlý nebo tmavý režim Windows a barvy, které podle něj volí aplikace sama.</summary>
internal static class Theme
{
    private const string Personalize = @"HKEY_CURRENT_USER\Software\Microsoft\Windows\CurrentVersion\Themes\Personalize";

    /// <summary>Rozhoduje se stejně jako ThemeMode ve WPF, i když volba v registru chybí, aby barvy seděly k pozadí oken.</summary>
    public static bool IsDark => SystemParameters.HighContrast
        ? SystemColors.WindowColor is var back && back.R + back.G + back.B < 3 * 128
        : (Registry.GetValue(Personalize, "AppsUseLightTheme", null) ?? Registry.GetValue(Personalize, "SystemUsesLightTheme", null)) is null or 0;

    /// <summary>Jméno štětce v prostředcích aplikace. Přes DynamicResource se překreslí i po změně režimu.</summary>
    public static string Key(FolderColor color) => $"Folder.{color.Name}";

    /// <summary>Připraví barvy složek a bude je měnit s režimem Windows.</summary>
    public static void Follow(ResourceDictionary resources)
    {
        Fill(resources);
        SystemEvents.UserPreferenceChanged += (_, _) => Fill(resources);
    }

    private static void Fill(ResourceDictionary resources)
    {
        var isDark = IsDark;
        foreach (var color in Folder.Colors)
        {
            var value = isDark ? color.Dark : color.Light;
            var brush = new SolidColorBrush(Color.FromRgb((byte)(value >> 16), (byte)(value >> 8), (byte)value));
            brush.Freeze();
            // Stejná barva by zbytečně překreslila všechna okna.
            if (resources[Key(color)] is not SolidColorBrush old || old.Color != brush.Color) resources[Key(color)] = brush;
        }
    }
}
