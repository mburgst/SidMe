using SidFpNet10Player.Text;

namespace SidFpNet10Player.Tui;

/// <summary>
/// Fixed-position drawing for the full-screen views. Every row is painted whole,
/// so a view can repaint in place without clearing and flashing.
/// </summary>
internal static class Screen
{
    /// <summary>Width of the key column in a <see cref="WritePairAt"/> row.</summary>
    public const int KeyWidth = 16;

    /// <summary>Widest the title box and rules get, matching the classic 80-column layout.</summary>
    private const int MaxBoxWidth = 80;

    /// <summary>
    /// Paints one whole row: clears it, then writes the text clipped to the window.
    /// Rows at or past the bottom of the window are skipped, never wrapped or
    /// scrolled.
    /// </summary>
    /// <param name="keyLength">
    /// When positive, the first keyLength characters are drawn dark gray as a key
    /// column and the rest in <paramref name="foreground"/>.
    /// </param>
    /// <param name="background">Behind the text only, for a highlighted row; the rest of the row stays default.</param>
    public static void WriteAt(int row, string text, ConsoleColor foreground, int keyLength = 0, ConsoleColor? background = null)
    {
        if (row < 0 || row >= Console.WindowHeight)
            return;

        // No save and restore of the cursor around the write. The cursor is hidden,
        // so restoring it achieved nothing visible, and on Unix reading
        // Console.CursorLeft/Top can cost a terminal round trip whose reply arrives
        // on the same input stream as the keys.
        Console.SetCursorPosition(0, row);
        Console.Write(new string(' ', Math.Max(1, Console.WindowWidth - 1)));
        Console.SetCursorPosition(0, row);

        // Sanitise at the single point where text reaches the terminal. Tune metadata,
        // STIL entries and file names all arrive from files and all pass through here.
        string clipped = ClipToWidth(SidCharset.ForDisplay(text));
        if (keyLength <= 0)
        {
            Console.ForegroundColor = foreground;
            if (background is ConsoleColor back)
                Console.BackgroundColor = back;
            Console.Write(clipped);
            Console.ResetColor();
            return;
        }

        string keyPart = clipped.Length <= keyLength ? clipped : clipped[..keyLength];
        string valuePart = clipped.Length <= keyLength ? string.Empty : clipped[keyLength..];
        Console.ForegroundColor = ConsoleColor.DarkGray;
        Console.Write(keyPart);
        Console.ResetColor();
        Console.ForegroundColor = foreground;
        Console.Write(valuePart);
        Console.ResetColor();
    }

    /// <summary>A "Key            value" row, key column dark gray.</summary>
    public static void WritePairAt(int row, string key, string value) =>
        WriteAt(row, $"{key.PadRight(KeyWidth)}{value}", ConsoleColor.Gray, keyLength: KeyWidth);

    /// <summary>A horizontal rule, at most 78 wide and at least 20.</summary>
    public static void DrawLineAt(int row) =>
        WriteAt(row, new string('─', Math.Min(78, Math.Max(20, Console.WindowWidth - 1))), ConsoleColor.DarkGray);

    /// <summary>
    /// The three-row title box at the top of every full-screen view. It shrinks
    /// with the window: at exactly 80 columns a fixed 80-wide box lost its right
    /// edge, because every row is clipped to one less than the width so the
    /// terminal never wraps.
    /// </summary>
    public static void Banner(string title)
    {
        int width = Math.Clamp(Console.WindowWidth - 1, 4, MaxBoxWidth);
        int inner = width - 4;
        string text = title.Length > inner ? title[..inner] : title.PadRight(inner);

        WriteAt(0, "┌" + new string('─', width - 2) + "┐", ConsoleColor.Cyan);
        WriteAt(1, "│ " + text + " │", ConsoleColor.Cyan);
        WriteAt(2, "└" + new string('─', width - 2) + "┘", ConsoleColor.Cyan);
    }

    /// <summary>
    /// Text cut to one less than the window width, so writing it never wraps.
    /// Never splits a surrogate pair, which would leave half a character.
    /// </summary>
    public static string ClipToWidth(string text)
    {
        int width = Console.WindowWidth;
        if (width <= 1)
            return string.Empty;

        if (text.Length < width)
            return text;

        int cut = width - 1;
        if (char.IsHighSurrogate(text[cut - 1]))
            cut--;
        return text[..cut];
    }

    /// <summary>Puts the terminal back the way the shell expects it.</summary>
    public static void TrySetup()
    {
        // Both of these are best-effort. A terminal that rejects UTF-8 should not stop
        // the player; the box-drawing characters just render as replacements.
        try { Console.OutputEncoding = System.Text.Encoding.UTF8; } catch (IOException) { }
        try { Console.CursorVisible = false; } catch (IOException) { }
    }

    /// <summary>
    /// Restores colours, cursor and encoding. With <paramref name="clear"/> it also
    /// wipes the screen and homes the cursor: every view paints by absolute
    /// position, so without that the shell prompt came back on row 0, on top of
    /// the old title box, with the rest of the TUI left standing below it.
    /// </summary>
    public static void Restore(System.Text.Encoding originalEncoding, bool clear)
    {
        try { Console.ResetColor(); } catch (IOException) { }
        if (clear)
        {
            try { Console.Clear(); } catch (IOException) { }
        }
        try { Console.CursorVisible = true; } catch (IOException) { }
        try { Console.OutputEncoding = originalEncoding; } catch (IOException) { }
    }
}

/// <summary>
/// Notices a terminal resize between two calls. Every row position is derived from
/// the window size, so a resize invalidates the whole layout, and nothing else
/// reports one.
/// </summary>
internal struct ResizeTracker
{
    private int _width;
    private int _height;

    public static ResizeTracker Start() => new() { _width = Console.WindowWidth, _height = Console.WindowHeight };

    /// <summary>True once per size change.</summary>
    public bool Changed()
    {
        int width = Console.WindowWidth;
        int height = Console.WindowHeight;
        if (width == _width && height == _height)
            return false;

        _width = width;
        _height = height;
        return true;
    }
}
