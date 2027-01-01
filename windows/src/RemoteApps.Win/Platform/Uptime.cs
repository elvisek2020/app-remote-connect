namespace RemoteApps.Win.Platform;

/// <summary>Hodiny pro zámek: nejdou vrátit a běží i ve spánku počítače.</summary>
internal sealed class Uptime : TimeProvider
{
    public override long TimestampFrequency => 1000;
    public override long GetTimestamp() => (long)Native.GetTickCount64();

    /// <summary>Jak dlouho uživatel nesáhl na klávesnici ani myš, v kterémkoli programu.</summary>
    public static unsafe TimeSpan Idle
    {
        get
        {
            var now = Native.GetTickCount();
            var input = new Native.LastInput { Size = (uint)sizeof(Native.LastInput) };
            if (!Native.GetLastInputInfo(&input)) return TimeSpan.Zero;
            // Počítadlo po 49 dnech přeteče, rozdíl ale platí dál.
            var idle = unchecked(now - input.Time);
            if (KeyboardHook.LastKeyTime is { } key) idle = Math.Min(idle, unchecked(now - key));
            return TimeSpan.FromMilliseconds(idle);
        }
    }
}
