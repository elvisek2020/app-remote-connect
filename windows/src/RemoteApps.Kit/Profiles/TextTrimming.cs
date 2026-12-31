namespace RemoteApps.Kit;

public static class TextTrimming
{
    /// <summary>Text bez mezer a konců řádků na krajích. K nim patří i mezera nulové šířky (U+200B), kterou s sebou nesou texty
    /// zkopírované z webu; <see cref="string.Trim()"/> ji nechává, aplikace pro Apple ne.</summary>
    public static string Trimmed(this string text)
    {
        static bool IsSpace(char unit) => char.IsWhiteSpace(unit) || unit == '\u200B';
        int start = 0, end = text.Length;
        while (start < end && IsSpace(text[start])) start++;
        while (end > start && IsSpace(text[end - 1])) end--;
        return text[start..end];
    }
}
