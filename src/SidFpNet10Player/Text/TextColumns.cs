using System.Globalization;
using System.Text;

namespace SidFpNet10Player.Text;

/// <summary>
/// How many terminal columns text takes, which is not its length in chars. East
/// Asian wide characters and most emoji take two columns, combining marks and
/// format characters none. The fixed layout clips every row to the window width,
/// and counting chars let a row of wide characters wrap onto the next one, where
/// nothing ever repainted the overflow.
/// </summary>
/// <remarks>
/// An approximation of wcwidth over the ranges terminals agree on. A character a
/// terminal draws wider than this says can still wrap; one it draws narrower only
/// leaves a column unused.
/// </remarks>
internal static class TextColumns
{
    public static int Of(Rune rune)
    {
        // The soft hyphen is a format character that terminals draw anyway, one
        // column wide, as glibc's wcwidth, xterm and VTE all count it.
        if (rune.Value == 0x00AD)
            return 1;

        UnicodeCategory category = Rune.GetUnicodeCategory(rune);
        if (category is UnicodeCategory.NonSpacingMark or UnicodeCategory.EnclosingMark or UnicodeCategory.Format)
            return 0;

        return IsWide(rune.Value) ? 2 : 1;
    }

    private static bool IsWide(int c) =>
        (c >= 0x1100 && c <= 0x115F)       // Hangul Jamo initials
        || (c >= 0x2E80 && c <= 0xA4CF && c != 0x303F)   // CJK radicals to Yi
        || (c >= 0xAC00 && c <= 0xD7A3)    // Hangul syllables
        || (c >= 0xF900 && c <= 0xFAFF)    // CJK compatibility ideographs
        || (c >= 0xFE30 && c <= 0xFE4F)    // CJK compatibility forms
        || (c >= 0xFF00 && c <= 0xFF60)    // fullwidth forms
        || (c >= 0xFFE0 && c <= 0xFFE6)
        || (c >= 0x1F300 && c <= 0x1FAFF)  // emoji and pictographs
        || (c >= 0x20000 && c <= 0x3FFFD); // CJK extensions B onwards

    /// <summary>The columns <paramref name="text"/> takes.</summary>
    public static int Width(string text)
    {
        int width = 0;
        foreach (Rune rune in text.EnumerateRunes())
            width += Of(rune);
        return width;
    }

    /// <summary>
    /// How many chars from the start fit in <paramref name="columns"/>, never
    /// ending inside a surrogate pair.
    /// </summary>
    public static int Fit(string text, int columns)
    {
        int width = 0;
        int chars = 0;
        foreach (Rune rune in text.EnumerateRunes())
        {
            int w = Of(rune);
            if (width + w > columns)
                break;
            width += w;
            chars += rune.Utf16SequenceLength;
        }
        return chars;
    }

    /// <summary>The longest prefix of <paramref name="text"/> that fits in <paramref name="columns"/>.</summary>
    public static string Clip(string text, int columns)
    {
        if (columns <= 0)
            return string.Empty;

        int chars = Fit(text, columns);
        return chars >= text.Length ? text : text[..chars];
    }
}
