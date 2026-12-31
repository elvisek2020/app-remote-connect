using System.Net.Sockets;
using System.Runtime.CompilerServices;
using Renci.SshNet;
using Renci.SshNet.Messages;

namespace RemoteApps.Ssh;

/// <summary>Jediná místa, kde nestačí veřejné rozhraní SSH.NET. Že v připnuté verzi existují, hlídá test.</summary>
internal static class SshInternals
{
    /// <summary>Pošle zprávu. Volá se z libovolného vlákna a blokuje, dokud ji nepřevezme síť.</summary>
    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "SendMessage")]
    public static extern void SendMessage(Session session, Message message);

    /// <summary>Spojení hotového klienta. Při přihlášení ho předává metoda, ale server se může spokojit i bez ní.</summary>
    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "get_Session")]
    [return: UnsafeAccessorType("Renci.SshNet.ISession, Renci.SshNet")]
    public static extern object? Session(BaseClient client);

    /// <summary>Zavřít samotný socket je jediný způsob, jak hned přerušit čekání na server, který přestal odpovídat.</summary>
    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_socket")]
    public static extern ref Socket? Socket(Session session);
}
