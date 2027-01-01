namespace Rfb.Core.Desktop;

// Rozhraní mezi jádrem a aplikací. Aplikace za ním nevidí protokol.

public readonly record struct Endpoint(string Host, ushort Port)
{
    public override string ToString() => Host.Contains(':') ? $"[{Host}]:{Port}" : $"{Host}:{Port}";
}

public enum ConnectionPhase { OpeningTunnel, ReachingHost, Negotiating, Authenticating, PreparingDisplays }

/// <summary>Proč se připojení nepovedlo. Odpovídá `ConnectionFailure` v aplikaci pro Apple.</summary>
public enum FailureKind
{
    Unreachable, TimedOut, AuthenticationFailed, PermissionDenied, UnsupportedServer, OtherProtocol, Busy,
    ProtocolViolation, ServerNotAuthenticated, IdentityUnverifiable, NotEncrypted, Cancelled,
    /// <summary>Klíč SSH serveru nebo certifikát RDP uživatel neschválil, nebo se změnil.</summary>
    HostKeyRejected,
    /// <summary>Server posílá klienta na jiný počítač. Aplikace ho nenásleduje.</summary>
    Redirected,
}

public sealed class ConnectionFailedException(FailureKind kind, string? detail = null, Exception? inner = null) : Exception(detail ?? kind.ToString(), inner)
{
    public FailureKind Kind { get; } = kind;
    /// <summary>Text od serveru nebo jádra. Nikdy neobsahuje heslo.</summary>
    public string? Detail { get; } = detail;
}

/// <summary>Obnovuje se samo jen <see cref="ConnectionLost"/>.</summary>
public enum EndKind
{
    UserInitiated, RemoteClosed, ConnectionLost, ProtocolViolation,
    /// <inheritdoc cref="FailureKind.Redirected"/>
    Redirected,
}

public sealed record SessionEnd(EndKind Kind, string? Detail = null);

public sealed record Credentials(string Username, string Password)
{
    // Záznam by jinak heslo vypsal v každém logu a hlášení chyby.
    public override string ToString() => "Credentials(…)";
}

/// <summary>Jádro se na heslo ptá, až když ví, že na druhé straně je Mac.</summary>
/// <param name="Attempt">1 při prvním dotazu, při dalším pokusu po odmítnutém hesle o jedna víc.</param>
public sealed record CredentialRequest(Endpoint Server, int Attempt, string? PreviousFailure = null);

/// <summary>Vrací přihlášení, nebo null, když uživatel připojení zrušil.</summary>
public delegate ValueTask<Credentials?> CredentialProvider(CredentialRequest request, CancellationToken cancellation);

public sealed record SessionInfo(string RemoteName, Endpoint Server, bool IsEncrypted, bool IsServerAuthenticated, string SecurityDescription);

/// <param name="Frame">Kde displej leží v obrazu, v pixelech obrazu.</param>
/// <param name="Scale">Kolik pixelů obrazu má jeden bod vzdáleného systému (Retina = 2).</param>
public sealed record RemoteDisplay(uint Id, string Name, PixelRect Frame, double Scale, bool IsMain);

/// <param name="Generation">Roste s každou změnou. Vstup pro starší rozložení se zahodí.</param>
/// <param name="AllDisplays">Displeje, ze kterých jde vybírat, i když obraz právě ukazuje jen jeden.</param>
public sealed record DesktopLayout(int Generation, PixelSize Size, IReadOnlyList<RemoteDisplay> Displays, IReadOnlyList<RemoteDisplay> AllDisplays)
{
    public static readonly DesktopLayout Empty = new(0, default, [], []);
}

/// <summary>Tvar kurzoru: BGRA s přednásobenou průhledností, řádky bez mezer.</summary>
public sealed record CursorImage(int Width, int Height, int HotspotX, int HotspotY, byte[] Pixels);

/// <param name="Image">Null, dokud Mac žádný tvar neposlal; aplikace pak ukáže obyčejnou šipku.</param>
/// <param name="RemotePosition">Kam vzdálený systém posunul kurzor sám (v pixelech obrazu), jinak null.</param>
public sealed record CursorState(CursorImage? Image, bool IsVisible, PixelPoint? RemotePosition = null);

[Flags]
public enum PointerButtons { None = 0, Left = 1, Right = 2, Middle = 4 }

public enum KeyPhase { Down, Repeat, Up }

/// <summary>Klávesa pro Mac.</summary>
/// <param name="Usage">Která klávesa to fyzicky je: kód HID (stránka 0x07), např. 0x04 = A, 0xE3 = levý ⌘.
/// Modifikátory už jsou přemapované (Ctrl z Windows sem přijde jako ⌘).</param>
/// <param name="Characters">Co klávesa napsala podle rozložení ve Windows, bez vlivu ⌘ a ⌃. Null u kláves, které nepíšou.</param>
/// <param name="IsAltGrUnused">Drží se pravý Alt, ale rozložení ve Windows pro něj na téhle klávese nic nemá:
/// <paramref name="Characters"/> je znak bez něj a o účinku Option rozhodne Mac.</param>
public readonly record struct KeyInput(ushort Usage, KeyPhase Phase, string? Characters, bool IsAltGrUnused = false)
{
    // Napsaný znak může být kus hesla.
    public override string ToString() => $"KeyInput({Phase})";
}

/// <param name="IsPrecise">True: posun je v pixelech obrazu (touchpad). False: v zoubcích kolečka.</param>
public readonly record struct ScrollInput(double DeltaX, double DeltaY, bool IsPrecise);

/// <summary>Měření běžící relace. Obojí číslo od jejího začátku jen roste.</summary>
/// <param name="ReceivedBytes">Všechno přijaté ze sítě, i s režií šifrování a daty schránky.</param>
/// <param name="Frames">Kolikrát se ukázal změněný obraz.</param>
/// <param name="Encoding">Čím přišla poslední změna obrazu, text pro uživatele. Null, dokud žádná nepřišla.</param>
public readonly record struct PictureStatistics(long ReceivedBytes, long Frames, string? Encoding);

public enum NoticeKind { Bell, RemoteScreenLocked, RemoteScreenUnlocked, ControlDenied, ControlAllowed, SecureInputOn, SecureInputOff, Message }

public sealed record SessionNotice(NoticeKind Kind, string? Text = null);

/// <summary>Obsah vzdálené schránky.</summary>
/// <param name="IsConfidential">Zdroj ho označil jako tajný (správce hesel). Nesmí do historie schránky.</param>
public sealed record ClipboardText(string Text, bool IsConfidential)
{
    // Obsah schránky nesmí do logu, stejně jako heslo.
    public override string ToString() => "ClipboardText(…)";
}

/// <summary>Dostane aktuální pixely (BGRX, řádky po <paramref name="stride"/> bajtech). Musí být rychlé a nesmí si span nechat.</summary>
public delegate void PictureReader(ReadOnlySpan<byte> pixels, int stride, PixelSize size);

/// <summary>
/// Běžící relace. Události chodí postupně z vlákna jádra, nikdy souběžně; vstup jde posílat z libovolného vlákna a neblokuje.
/// </summary>
public interface IDesktopSession : IAsyncDisposable
{
    SessionInfo Info { get; }
    DesktopLayout Layout { get; }
    CursorState Cursor { get; }
    /// <summary>Levné čtení z libovolného vlákna. Po konci relace zůstává poslední.</summary>
    PictureStatistics Statistics { get; }

    /// <summary>Dokončí se, když relace z jakéhokoli důvodu skončí. Nikdy nevyhodí výjimku.</summary>
    Task<SessionEnd> Completion { get; }

    event Action<DesktopLayout>? LayoutChanged;
    /// <summary>Obraz se změnil v uvedených místech.</summary>
    event Action<DamageRegion>? PictureChanged;
    event Action<CursorState>? CursorChanged;
    event Action<SessionNotice>? Notice;
    /// <summary>Na vzdálené straně se změnila schránka; obsah se stáhne až přes <see cref="FetchClipboardAsync"/>.</summary>
    event Action? RemoteClipboardChanged;

    /// <summary>Zpřístupní pixely. Po dobu volání se obraz nemění.</summary>
    void ReadPicture(PictureReader reader);

    /// <param name="position">V pixelech celého obrazu. Mimo obraz se přitiskne k okraji.</param>
    void SendPointer(PixelPoint position, PointerButtons buttons, int layoutGeneration);
    void SendScroll(PixelPoint position, ScrollInput scroll, int layoutGeneration);
    void SendKey(KeyInput key);
    /// <summary>Text, který nevznikl po klávesách (vložení, mrtvé klávesy, emoji).</summary>
    void SendText(string text);
    /// <summary>Pustí všechny držené klávesy a tlačítka. Volá se při každé ztrátě fokusu.</summary>
    void ReleaseAll();

    /// <summary>Null znamená všechny displeje.</summary>
    void SelectDisplay(uint? display);
    /// <summary>Okno je schované: obraz se přestane posílat, spojení zůstane.</summary>
    void SetSuspended(bool suspended);

    Task<ClipboardText?> FetchClipboardAsync(CancellationToken cancellation = default);
    void SendClipboard(ClipboardText text);
}
