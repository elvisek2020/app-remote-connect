// Copyright © 2026 Turing Software, LLC
// SPDX-License-Identifier: Apache-2.0
// Převedeno do C# z Marionette v1.0.2 (ARDProtocol/DisplayLayout.swift), upraveno pro RemoteApps.

using System.Buffers.Binary;
using Rfb.Core.Desktop;
using Rfb.Core.Wire;

namespace Rfb.Core.Protocol;

[Flags]
public enum DisplayLayoutFlags : uint
{
    None = 0,
    /// <summary>Relace se kreslí na virtuální displej, nebo mimo konzoli.</summary>
    OnVirtualDisplay = 0x01,
    OnConsole = 0x04,
    LockScreen = 0x08,
    LoginWindow = 0x10,
}

[Flags]
public enum ScreenFlags : uint
{
    None = 0,
    Main = 0x01,
    InMirrorSet = 0x02,
    DynamicVirtual = 0x04,
}

/// <param name="Density">Hustota displeje, 1 nebo 2. Když ji Mac neuvede, dopočítá se z rozměrů.</param>
/// <param name="ServerScale">Zmenšení na straně Macu; 1, dokud si o ně neřekneme.</param>
/// <param name="Points">Místo v uspořádání displejů Macu, v bodech. Vlevo a nad hlavním displejem záporné.</param>
/// <param name="Pixels">Místo v posílaném obrazu, v pixelech.</param>
public sealed record Screen(uint Id, double Density, double ServerScale, PixelRect Points, PixelRect Pixels, ScreenFlags Flags);

/// <summary>
/// Jaké má Mac displeje, který posílá a v jaké velikosti. Chodí při každé změně, i při přihlášení, zamčení a přepnutí
/// uživatele. Výběr displeje nebo změna velikosti platí, až když to řekne rozložení.
/// </summary>
/// <param name="Framebuffer">Posílaný obraz v pixelech; mění se s výběrem displeje.</param>
/// <param name="CurrentScreen">Posílaný displej, nebo null pro všechny dohromady.</param>
public sealed record DisplayLayout(
    ushort Version, PixelSize DesktopPoints, PixelSize Framebuffer, uint? CurrentScreen, DisplayLayoutFlags Flags, IReadOnlyList<Screen> Screens)
{
    private const int HeaderLength = 0x14;
    private const int RecordLength = 0x38;
    private const int MaximumScreens = 25;

    /// <summary>64 M pixelů, tedy 256 MB. Tři 6K displeje vedle sebe mají 61 M; pole by dovolila 65535 × 65535.</summary>
    public const int MaximumFramebufferPixels = 1 << 26;

    /// <summary>Jeden displej přes celý obraz: náhrada za rozložení od Macu, který žádné neposílá.</summary>
    public static DisplayLayout Single(int width, int height)
    {
        var size = new PixelSize(width, height);
        return new(0, size, size, null, DisplayLayoutFlags.None, [new(0, 1, 1, new(size), new(size), ScreenFlags.Main)]);
    }

    /// <summary>Některá vydání macOS psala příznaky v opačném pořadí bajtů. Všechny známé jsou v nejnižším bajtu,
    /// takže se obrací jen hodnota, která jinak nedává smysl.</summary>
    private static uint PlausibleFlags(uint raw)
    {
        var swapped = BinaryPrimitives.ReverseEndianness(raw);
        return (raw & ~0xffu) != 0 && (swapped & ~0xffu) == 0 ? swapped : raw;
    }

    /// <summary>Čte obsah rozložení bez úvodní délky. Nepoužitelné rozložení je chyba; <see cref="ServerMessageParser"/>
    /// ho přeskočí, protože další přijde s příští změnou.</summary>
    public static DisplayLayout Parse(ref WireReader reader)
    {
        if (reader.Remaining < HeaderLength) throw new MalformedException($"rozložení displejů má {reader.Remaining} B");
        var version = reader.U16();
        var desktop = new PixelSize(reader.U16(), reader.U16());
        var framebuffer = new PixelSize(reader.U16(), reader.U16());
        var current = reader.U32();
        var flags = (DisplayLayoutFlags)PlausibleFlags(reader.U32());
        int count = reader.U16();
        if (count is < 1 or > MaximumScreens) throw new MalformedException($"rozložení uvádí {count} displejů");
        if (reader.Remaining < count * RecordLength) throw new MalformedException($"rozložení uvádí {count} displejů v {reader.Remaining} B");
        if (framebuffer.IsEmpty || (long)framebuffer.Width * framebuffer.Height > MaximumFramebufferPixels)
            throw new MalformedException($"rozložení má obraz {framebuffer.Width}×{framebuffer.Height}");

        var screens = new List<Screen>(count);
        var mirrored = new HashSet<(int, int)>();
        for (var index = 0; index < count; index++)
        {
            var record = reader.Sub(RecordLength);
            var density = record.F64();
            var serverScale = record.F64();
            var id = record.U32();
            var points = Edges(ref record);
            var pixels = Edges(ref record);
            var screenFlags = (ScreenFlags)record.U32();

            // Jeden nepoužitelný záznam nesmí stát celé rozložení: při každém přihlášení takový přijde.
            if (points.IsEmpty || pixels.IsEmpty) continue;
            // Zrcadlené displeje ukazují totéž; stačí první.
            if (screenFlags.HasFlag(ScreenFlags.InMirrorSet) && !mirrored.Add((points.X, points.Y))) continue;
            if (!(serverScale > 0 && serverScale <= 1)) serverScale = 1;
            if (!(density >= 1 && density <= 4))
            {
                // Mac píše 0, když režim displeje nenajde; rozměry to řeknou také.
                density = Math.Round((double)pixels.Width / points.Width / serverScale, MidpointRounding.AwayFromZero);
                if (!(density >= 1 && density <= 4)) continue;
            }
            screens.Add(new(id, density, serverScale, points, pixels, screenFlags));
        }
        if (screens.Count == 0) throw new MalformedException("rozložení nemá žádný použitelný displej");
        return new(version, desktop, framebuffer, current == uint.MaxValue ? null : current, flags, screens);
    }

    /// <summary>Hrany v pořadí nahoře, vlevo, dole, vpravo; se znaménkem.</summary>
    private static PixelRect Edges(ref WireReader record)
    {
        int top = record.I16(), left = record.I16(), bottom = record.I16(), right = record.I16();
        return new(left, top, right - left, bottom - top);
    }
}
