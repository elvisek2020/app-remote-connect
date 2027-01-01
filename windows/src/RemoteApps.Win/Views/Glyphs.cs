using RemoteApps.Kit;

namespace RemoteApps.Win.Views;

/// <summary>Znaky z písma ikon. Jen ty, které má Segoe Fluent Icons i starší Segoe MDL2 Assets z Windows 10.</summary>
internal static class Glyphs
{
    public const string Star = "\uE735", Expanded = "\uE70D", Collapsed = "\uE76C";

    public static string Of(ProfileKind kind) => kind switch
    {
        ProfileKind.Windows => "\uE977",
        ProfileKind.Ssh => "\uE756",
        _ => "\uE7F8",
    };
}
