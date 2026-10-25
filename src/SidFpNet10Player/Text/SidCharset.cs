using System.Text;

namespace SidFpNet10Player.Text;

/// <summary>
/// Character-set handling for text that comes from the C64 world rather than from
/// .NET. None of it is UTF-8, and decoding it as UTF-8 silently replaces every
/// accented character with U+FFFD.
/// </summary>
public static class SidCharset
{
    /// <summary>
    /// The HVSC documents (STIL.txt, Songlengths.md5) are ISO-8859-1. The real
    /// STIL.txt carries thousands of high bytes and is not valid UTF-8, so the
    /// encoding has to be stated explicitly when reading them.
    /// </summary>
    public static Encoding HvscDocuments => Encoding.Latin1;

    /// <summary>
    /// Replaces control characters with a dot so text taken from a file cannot
    /// drive the terminal. PSID title/author/released fields are 32 raw bytes that
    /// libsidplayfp passes through verbatim, so a crafted tune could otherwise
    /// embed escape sequences that clear the screen, recolour it, move the cursor
    /// or rewrite the window title. STIL text and file names are the same problem.
    /// </summary>
    public static string ForDisplay(string text)
    {
        if (text.Length == 0)
            return text;

        int first = -1;
        for (int i = 0; i < text.Length; i++)
        {
            if (IsUnsafeForTerminal(text[i]))
            {
                first = i;
                break;
            }
        }

        if (first < 0)
            return text;

        return string.Create(text.Length, (text, first), static (span, state) =>
        {
            state.text.CopyTo(span);
            for (int i = state.first; i < span.Length; i++)
            {
                if (IsUnsafeForTerminal(span[i]))
                    span[i] = '.';
            }
        });
    }

    // C0, DEL and the C1 range. Tab is included: it moves the cursor and breaks
    // the fixed-column layout.
    private static bool IsUnsafeForTerminal(char c) =>
        c < ' ' || c == '\u007F' || (c >= '\u0080' && c <= '\u009F');

    /// <summary>
    /// Decodes a PSID/RSID header string. libsidplayfp hands these through as the
    /// raw header bytes with no conversion, and the file format specifies
    /// ISO-8859-1. UTF-8 is tried first anyway because some modern converters
    /// write it, and ASCII decodes identically either way.
    /// </summary>
    /// <remarks>
    /// Validates instead of decoding strictly and catching the failure, which threw
    /// a first-chance exception for every accented HVSC title, several per tune.
    /// </remarks>
    public static string DecodeTuneText(ReadOnlySpan<byte> bytes)
    {
        if (bytes.IsEmpty)
            return string.Empty;

        return System.Text.Unicode.Utf8.IsValid(bytes)
            ? Encoding.UTF8.GetString(bytes)
            : Encoding.Latin1.GetString(bytes);
    }
}
