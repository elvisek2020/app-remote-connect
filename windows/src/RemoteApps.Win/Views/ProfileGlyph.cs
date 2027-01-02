using System.Windows;
using System.Windows.Controls;
using RemoteApps.Kit;
using RemoteApps.Win.Platform;

namespace RemoteApps.Win.Views;

/// <summary>Ikona připojení: vlastní, nebo podle druhu.</summary>
public sealed class ProfileGlyph : TextBlock
{
    /// <summary>Barva ikony, která vlastní nemá.</summary>
    internal const string StandardBrush = "AccentTextFillColorPrimaryBrush";

    public static readonly DependencyProperty ProfileProperty =
        DependencyProperty.Register(nameof(Profile), typeof(ConnectionProfile), typeof(ProfileGlyph), new(null, (glyph, _) => ((ProfileGlyph)glyph).Update()));

    /// <inheritdoc cref="FolderGlyph.IsPlainProperty"/>
    public static readonly DependencyProperty IsPlainProperty =
        DependencyProperty.Register(nameof(IsPlain), typeof(bool), typeof(ProfileGlyph), new(false, (glyph, _) => ((ProfileGlyph)glyph).Update()));

    /// <summary>Jiná ikona v barvě připojení, třeba pro jeho soubory. Bez připojení má barvu písma.</summary>
    public static readonly DependencyProperty GlyphProperty =
        DependencyProperty.Register(nameof(Glyph), typeof(string), typeof(ProfileGlyph), new(null, (glyph, _) => ((ProfileGlyph)glyph).Update()));

    public ProfileGlyph()
    {
        SetResourceReference(FontFamilyProperty, "Icons");
        VerticalAlignment = VerticalAlignment.Center;
    }

    public ConnectionProfile? Profile
    {
        get => (ConnectionProfile?)GetValue(ProfileProperty);
        set => SetValue(ProfileProperty, value);
    }

    public bool IsPlain
    {
        get => (bool)GetValue(IsPlainProperty);
        set => SetValue(IsPlainProperty, value);
    }

    public string? Glyph
    {
        get => (string?)GetValue(GlyphProperty);
        set => SetValue(GlyphProperty, value);
    }

    private void Update()
    {
        Text = Glyph ?? (Profile is null ? "" : Profile.KnownIcon is { } icon ? FolderGlyph.Of(icon) : Glyphs.Of(Profile.Kind));
        if (Profile is null) ClearValue(ForegroundProperty);
        else if (Profile?.KnownColor is not { } color) SetResourceReference(ForegroundProperty, StandardBrush);
        else if (IsPlain || SystemParameters.HighContrast) ClearValue(ForegroundProperty);
        else SetResourceReference(ForegroundProperty, Theme.Key(color));
    }
}
