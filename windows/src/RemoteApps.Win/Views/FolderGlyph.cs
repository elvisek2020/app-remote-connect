using System.Windows;
using System.Windows.Controls;
using RemoteApps.Kit;
using RemoteApps.Win.Platform;

namespace RemoteApps.Win.Views;

/// <summary>Ikona složky v její barvě. Bez složky neukazuje nic.</summary>
public sealed class FolderGlyph : TextBlock
{
    public static readonly DependencyProperty FolderProperty =
        DependencyProperty.Register(nameof(Folder), typeof(Folder), typeof(FolderGlyph), new(null, (glyph, _) => ((FolderGlyph)glyph).Update()));

    /// <summary>Barva písma místo barvy složky; na pozadí vybraného řádku by se některé barvy ztratily.</summary>
    public static readonly DependencyProperty IsPlainProperty =
        DependencyProperty.Register(nameof(IsPlain), typeof(bool), typeof(FolderGlyph), new(false, (glyph, _) => ((FolderGlyph)glyph).Update()));

    public FolderGlyph()
    {
        SetResourceReference(FontFamilyProperty, "Icons");
        VerticalAlignment = VerticalAlignment.Center;
    }

    public Folder? Folder
    {
        get => (Folder?)GetValue(FolderProperty);
        set => SetValue(FolderProperty, value);
    }

    public bool IsPlain
    {
        get => (bool)GetValue(IsPlainProperty);
        set => SetValue(IsPlainProperty, value);
    }

    private void Update()
    {
        Text = Folder is null ? "" : Of(Folder.KnownIcon);
        if (Folder is null || IsPlain || SystemParameters.HighContrast) ClearValue(ForegroundProperty); else SetResourceReference(ForegroundProperty, Theme.Key(Folder.KnownColor));
    }

    /// <summary>Jen znaky, které má Segoe Fluent Icons i starší Segoe MDL2 Assets z Windows 10.</summary>
    internal static string Of(FolderIcon icon) => icon.Name switch
    {
        "home" => "\uE80F",
        "work" => "\uE821",
        "server" => "\uE968",
        "desktop" => "\uE977",
        "laptop" => "\uE7F8",
        "phone" => "\uE8EA",
        "tv" => "\uE7F4",
        "cloud" => "\uE753",
        "globe" => "\uE774",
        "network" => "\uE839",
        "terminal" => "\uE756",
        "code" => "\uE943",
        "storage" => "\uEDA2",
        "camera" => "\uE722",
        "lightbulb" => "\uEA80",
        "wrench" => "\uE90F",
        "gear" => "\uE713",
        "lock" => "\uE72E",
        "key" => "\uE8D7",
        "star" => "\uE734",
        "heart" => "\uEB51",
        "people" => "\uE716",
        "game" => "\uE7FC",
        _ => "\uF12B",
    };
}
