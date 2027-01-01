using System.IO;
using System.Runtime.InteropServices;
using RemoteApps.Kit;

namespace RemoteApps.Win.Platform;

/// <summary>
/// Ověření majitele přes Windows Hello (obličej, otisk prstu, PIN). Volá se z vlákna rozhraní.
/// </summary>
/// <remarks>Přímo přes rozhraní `Windows.Security.Credentials.UI.UserConsentVerifier`: kvůli jedné třídě by jinak program musel
/// nést desítky megabajtů projekce Windows Runtime a neběžel by na starších Windows 10.</remarks>
internal sealed class WindowsHello : IOwnerVerifier
{
    private const string ClassName = "Windows.Security.Credentials.UI.UserConsentVerifier";
    private static readonly Guid Statics = new("AF4F3F91-564C-4DDC-B8B5-973447627C65"), Interop = new("39E050C3-4E74-441A-8DC0-B81104DF949C"),
        AsyncInfo = new("00000036-0000-0000-C000-000000000046");
    /// <summary>`IAsyncOperation&lt;UserConsentVerificationResult&gt;`</summary>
    private static readonly Guid Verification = new("FD596FFD-2318-558F-9DBE-D21DF43764A5");
    private const int Started = 0, Completed = 1, Canceled = 2;

    public Task<OwnerCheck> VerifyAsync(string reason) => VerifyAsync(reason, Native.GetActiveWindow());

    private static async Task<OwnerCheck> VerifyAsync(string reason, nint window)
    {
        try
        {
            var available = await ResultAsync(CheckAvailability());
            return Meaning(available != 0 ? available : await ResultAsync(Request(reason, window)));
        }
        catch (OperationCanceledException) { return OwnerCheck.Canceled; }
        catch (Exception error) when (error is ExternalException or InvalidCastException or NotImplementedException or UnauthorizedAccessException or ArgumentException
            or InvalidOperationException or TypeLoadException or FileNotFoundException)
        {
            // Druhů chyb je tu moc (součást chybí, je vypnutá, neodpovídá) a důsledek mají stejný: neověřeno.
            ErrorLog.Write(error);
            return OwnerCheck.Failed;
        }
    }

    /// <summary>`UserConsentVerificationResult`; dostupnost má pro prvních pět hodnot stejný význam.</summary>
    private static OwnerCheck Meaning(int result) => result switch
    {
        0 => OwnerCheck.Verified,
        1 or 2 => OwnerCheck.NotSetUp,
        3 => OwnerCheck.ForbiddenByPolicy,
        4 => OwnerCheck.Busy,
        5 => OwnerCheck.TooManyAttempts,
        6 => OwnerCheck.Canceled,
        _ => OwnerCheck.Failed,
    };

    // Pořadí metod: 0 až 2 IUnknown, 3 až 5 IInspectable, vlastní od 6.
    private static unsafe void** Methods(nint instance) => *(void***)instance;

    private static unsafe nint CheckAvailability()
    {
        var factory = Factory(Statics);
        try
        {
            nint operation = 0;
            Marshal.ThrowExceptionForHR(((delegate* unmanaged[Stdcall]<nint, nint*, int>)Methods(factory)[6])(factory, &operation));
            return operation;
        }
        finally { Marshal.Release(factory); }
    }

    private static unsafe nint Request(string reason, nint window)
    {
        nint message = 0, operation = 0;
        Marshal.ThrowExceptionForHR(Native.WindowsCreateString(reason, (uint)reason.Length, &message));
        try
        {
            // S oknem se otázka ukáže nad ním. Starší Windows 10 tohle rozhraní nemusí mít.
            if (window != 0 && TryFactory(Interop, out var interop) >= 0)
            {
                try
                {
                    fixed (Guid* kind = &Verification)
                        Marshal.ThrowExceptionForHR(((delegate* unmanaged[Stdcall]<nint, nint, nint, Guid*, nint*, int>)Methods(interop)[6])(interop, window, message, kind, &operation));
                    return operation;
                }
                finally { Marshal.Release(interop); }
            }
            var factory = Factory(Statics);
            try
            {
                Marshal.ThrowExceptionForHR(((delegate* unmanaged[Stdcall]<nint, nint, nint*, int>)Methods(factory)[7])(factory, message, &operation));
                return operation;
            }
            finally { Marshal.Release(factory); }
        }
        finally { _ = Native.WindowsDeleteString(message); }
    }

    private static nint Factory(Guid iid)
    {
        Marshal.ThrowExceptionForHR(TryFactory(iid, out var factory));
        return factory;
    }

    private static unsafe int TryFactory(Guid iid, out nint factory)
    {
        nint name = 0, found = 0;
        factory = 0;
        var result = Native.WindowsCreateString(ClassName, (uint)ClassName.Length, &name);
        if (result < 0) return result;
        result = Native.RoGetActivationFactory(name, &iid, &found);
        _ = Native.WindowsDeleteString(name);
        factory = found;
        return result;
    }

    // Čekání na výsledek. Dotazováním: zpětné volání by chtělo vlastní objekt COM a na padesáti milisekundách tu nezáleží.

    private static async Task<int> ResultAsync(nint operation)
    {
        try
        {
            int status, error;
            while ((status = Status(operation, out error)) == Started) await Task.Delay(50);
            if (status == Canceled) throw new OperationCanceledException();
            if (status != Completed) throw new COMException(null, error);
            return Value(operation);
        }
        finally { Marshal.Release(operation); }
    }

    private static unsafe int Status(nint operation, out int error)
    {
        Marshal.ThrowExceptionForHR(Marshal.QueryInterface(operation, in AsyncInfo, out var info));
        try
        {
            int status = 0, failure = 0;
            Marshal.ThrowExceptionForHR(((delegate* unmanaged[Stdcall]<nint, int*, int>)Methods(info)[7])(info, &status));
            if (status is not (Started or Completed)) _ = ((delegate* unmanaged[Stdcall]<nint, int*, int>)Methods(info)[8])(info, &failure);
            error = failure;
            return status;
        }
        finally { Marshal.Release(info); }
    }

    /// <summary>`IAsyncOperation.GetResults`; oba výsledky jsou výčty.</summary>
    private static unsafe int Value(nint operation)
    {
        int value = -1;
        Marshal.ThrowExceptionForHR(((delegate* unmanaged[Stdcall]<nint, int*, int>)Methods(operation)[8])(operation, &value));
        return value;
    }
}
