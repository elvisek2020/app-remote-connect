using RemoteApps.Kit;

namespace RemoteApps.Win.Views;

/// <summary>Znaky z písma ikon. Jen ty, které má Segoe Fluent Icons i starší Segoe MDL2 Assets z Windows 10.</summary>
internal static class Glyphs
{
    public const string Star = "\uE735", Expanded = "\uE70D", Collapsed = "\uE76C", Grip = "\uE76F";
    public const string Folder = "\uE8B7", File = "\uE7C3", Link = "\uE71B", Upload = "\uE898", Download = "\uE896", Cancel = "\uE711", Retry = "\uE72C";
    public const string Overview = "\uE8FD", ToWindow = "\uE8A7", ToTab = "\uE944";

    public static string Of(ProfileKind kind) => kind switch
    {
        ProfileKind.Windows => "\uE977",
        ProfileKind.Ssh => "\uE756",
        ProfileKind.Web => "\uE774",
        _ => "\uE7F8",
    };

    public static string Of(RemoteKind kind) => kind switch
    {
        RemoteKind.Folder => Folder,
        RemoteKind.Link => Link,
        _ => File,
    };
}
