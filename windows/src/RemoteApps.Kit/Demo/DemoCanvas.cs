using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using Rfb.Core.Desktop;

namespace RemoteApps.Kit;

/// <summary>Kreslení ukázkové plochy: obdélníky a jednoduché písmo 5 × 7, bez závislosti na systému.</summary>
internal sealed class DemoCanvas(PixelSize size)
{
    /// <summary>Znaky od mezery po vlnovku, sedm řádků na znak; číslice soustavy o základu 32 je pět bodů řádku.</summary>
    private const string Glyphs =
        "00000004444004AAA0000AAVAVAA4FKE5U4OP248J3CIK8LIDC4800002488842842224804LEL40044V4400000C48000V00000000CC01248G0" +
        "EHJLPHE4C4444EEH1248VV2421HE26AIV22VGU11HE68GUHHEV124888EHHEHHEEHHF12C" +
        "0CC0CC00CC0C48248G84200V0V008421248EH12404EH1DLLE" +
        "EHHVHHHUHHUHHUEHGGGHEUHHHHHUVGGUGGVVGGUGGGEHGNHHFHHHVHHHE44444E72222ICHIKOKIHGGGGGGVHRLLHHHHHPLJHHEHHHHHE" +
        "UHHUGGGEHHHLIDUHHUKIHFGGE11UV444444HHHHHHEHHHHHA4HHHLLLAHHA4AHHHHHA444V1248GV" +
        "E88888E0G84210E22222E4AH0000000000V8420000" +
        "00E1FHFGGMPHHU00EGGHE11DJHHF00EHVGE698S8880FHHF1EGGMPHHH40C444E20622ICGGIKOKIC44444E00QLLHH00MPHHH00EHHHE" +
        "00UHUGG00DJF1100MPGGG00EGE1U88S889600HHHJD00HHHA400HHLLA00HA4AH00HHF1E00V248V" +
        "244844244444448442448008L200";

    private readonly uint[] _pixels = new uint[size.Width * size.Height];

    public ReadOnlySpan<byte> Bytes => MemoryMarshal.AsBytes(_pixels.AsSpan());

    /// <param name="color">0xRRGGBB</param>
    public void Fill(PixelRect rectangle, uint color)
    {
        var clipped = rectangle.Intersection(new(size));
        for (var y = clipped.Y; y < clipped.MaxY; y++) _pixels.AsSpan(y * size.Width + clipped.X, clipped.Width).Fill(color | 0xFF000000);
    }

    public void Disc(int centerX, int centerY, int radius, uint color)
    {
        for (var y = -radius; y <= radius; y++)
        {
            var half = (int)Math.Sqrt(radius * radius - y * y);
            Fill(new(centerX - half, centerY + y, 2 * half + 1, 1), color);
        }
    }

    /// <param name="scale">Kolik pixelů má jeden bod písma. Znak zabírá 6 × 12 bodů včetně háčků.</param>
    public void Text(string text, int x, int y, int scale, uint color)
    {
        foreach (var rune in text.Normalize(NormalizationForm.FormD).EnumerateRunes())
        {
            if (Rune.GetUnicodeCategory(rune) == UnicodeCategory.NonSpacingMark)
            {
                string accent = rune.Value switch { 0x301 => "24", 0x30C => "A4", 0x30A => "4A4", 0x308 => "A", 0x302 => "4A", _ => "" };
                Rows(accent, x - 6 * scale, y + (3 + _top - 1 - accent.Length) * scale, scale, color);
                continue;
            }
            var glyph = rune.Value is >= ' ' and <= '~' ? Glyphs.Substring((rune.Value - ' ') * 7, 7) : "VHHHHHV";
            _top = Math.Max(0, glyph.AsSpan().IndexOfAnyExcept('0'));
            Rows(glyph, x, y + 3 * scale, scale, color);
            x += 6 * scale;
        }
    }

    /// <summary>První neprázdný řádek posledního písmene; háček patří těsně nad něj.</summary>
    private int _top;

    private void Rows(string rows, int x, int y, int scale, uint color)
    {
        for (var row = 0; row < rows.Length; row++)
        {
            var bits = char.IsAsciiDigit(rows[row]) ? rows[row] - '0' : rows[row] - 'A' + 10;
            for (var column = 0; column < 5; column++)
            {
                if ((bits & (16 >> column)) != 0) Fill(new(x + column * scale, y + row * scale, scale, scale), color);
            }
        }
    }
}
