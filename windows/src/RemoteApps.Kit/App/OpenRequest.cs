using System.Buffers.Binary;
using System.Text;

namespace RemoteApps.Kit;

/// <summary>Co druhé spuštění aplikace předá té, která už běží: cestu k souboru s připojeními, nebo jen přání ukázat okno.</summary>
public static class OpenRequest
{
    public const int LargestMessage = 32 * 1024;

    /// <summary>První soubor s připojeními mezi parametry programu, s úplnou cestou.</summary>
    public static string? FindFile(IEnumerable<string> arguments)
    {
        foreach (var argument in arguments)
        {
            string path;
            // Relativní cesta platí jen ve složce, ze které se program spustil.
            try { path = Path.GetFullPath(argument); }
            catch (Exception error) when (error is ArgumentException or IOException or NotSupportedException) { continue; }
            if (IsFile(path)) return path;
        }
        return null;
    }

    public static byte[] Encode(string? file) => Encoding.UTF8.GetBytes(file ?? "");

    /// <param name="message">Celá zpráva; prázdná znamená jen ukázat okno.</param>
    /// <returns>False, když zpráva není v pořádku. Pak se nemá stát nic.</returns>
    public static bool TryDecode(ReadOnlySpan<byte> message, out string? file)
    {
        file = null;
        if (message.Length > LargestMessage) return false;
        if (message.IsEmpty) return true;
        string path;
        try { path = new UTF8Encoding(false, throwOnInvalidBytes: true).GetString(message); }
        catch (DecoderFallbackException) { return false; }
        if (!IsFile(path)) return false;
        file = path;
        return true;
    }

    // Předání rourou: délka, zpráva a od příjemce jeden bajt, že ji převzal. Bez něj by se nepoznalo, že první kopie jen stojí.

    /// <summary>Předá soubor běžící aplikaci a počká, až ho převezme.</summary>
    /// <exception cref="IOException">Druhá strana mezitím skončila.</exception>
    public static async Task SendAsync(Stream pipe, string? file, CancellationToken cancellation)
    {
        var message = Encode(file);
        var length = new byte[sizeof(int)];
        BinaryPrimitives.WriteInt32LittleEndian(length, message.Length);
        await pipe.WriteAsync((byte[])[.. length, .. message], cancellation).ConfigureAwait(false);
        await pipe.ReadExactlyAsync(new byte[1], cancellation).ConfigureAwait(false);
    }

    /// <summary>Převezme zprávu z dalšího spuštění a potvrdí ji, až ji <paramref name="received"/> zpracuje.</summary>
    /// <param name="received">Volá se v kontextu volajícího, tedy ve vlákně rozhraní.</param>
    /// <param name="limit">Jak dlouho smí odesílatel zprávu psát.</param>
    /// <exception cref="IOException">Odesílatel skončil dřív, než zprávu dopsal nebo převzal potvrzení.</exception>
    public static async Task ReceiveAsync(Stream pipe, Action<string?> received, TimeSpan limit, CancellationToken cancellation)
    {
        byte[] message;
        using (var writing = CancellationTokenSource.CreateLinkedTokenSource(cancellation))
        {
            writing.CancelAfter(limit);
            var header = new byte[sizeof(int)];
            await pipe.ReadExactlyAsync(header, writing.Token);
            if (BinaryPrimitives.ReadInt32LittleEndian(header) is not (>= 0 and <= LargestMessage and var length)) return;
            await pipe.ReadExactlyAsync(message = new byte[length], writing.Token);
        }
        // Soubor může být na síti, která neodpovídá, a na tu rozhraní čekat nesmí.
        var (isValid, file) = await Task.Run(() => (TryDecode(message, out var path), path), cancellation);
        if (isValid) received(file);
        await pipe.WriteAsync(new byte[1], cancellation);
        // Zavřením roury by se nepřečtené potvrzení mohlo ztratit. Odesílatel ji po něm zavře sám.
        using var closing = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        closing.CancelAfter(limit);
        await pipe.ReadAtLeastAsync(new byte[1], 1, throwOnEndOfStream: false, closing.Token);
    }

    private static bool IsFile(string path) =>
        path.EndsWith(ExportFile.Extension, StringComparison.OrdinalIgnoreCase) && !path.Any(char.IsControl) && Path.IsPathFullyQualified(path)
        // Tvar \\.\ a \\?\ vede na zařízení a obchází běžná pravidla cest.
        && !path.StartsWith(@"\\.\", StringComparison.Ordinal) && !path.StartsWith(@"\\?\", StringComparison.Ordinal)
        && File.Exists(path);
}
