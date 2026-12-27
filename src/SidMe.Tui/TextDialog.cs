using SidMe.Text;

namespace SidMe.Tui;

/// <summary>A full-screen, scrollable page of wrapped text.</summary>
internal static class TextDialog
{
    private const int FirstTextRow = 4;

    /// <summary>
    /// Shows the lines until the user presses Esc, Q, Enter, or one of the keys that
    /// open a text screen (I, W, L, F1, ?). With <paramref name="host"/>, playback goes
    /// on being watched meanwhile. <paramref name="startAtEnd"/> opens on the last
    /// page, for the message log.
    /// </summary>
    public static void Show(string title, IReadOnlyList<string> lines, IDialogHost? host = null, bool startAtEnd = false) =>
        Show(title, () => lines, host, startAtEnd);

    /// <param name="read">Asked again whenever the page is drawn, for text that is still being found out.</param>
    public static void Show(string title, Func<IReadOnlyList<string>> read, IDialogHost? host = null, bool startAtEnd = false)
    {
        int scroll = startAtEnd ? int.MaxValue : 0;

        Screen.Clear();
        ResizeTracker resize = ResizeTracker.Start();

        while (true)
        {
            int usableRows = Math.Max(5, Console.WindowHeight - 7);
            List<string> wrapped = WrapLines(read(), Math.Max(20, Console.WindowWidth - 2));
            int lastScroll = Math.Max(0, wrapped.Count - usableRows);
            scroll = Math.Clamp(scroll, 0, lastScroll);

            if (resize.Changed())
                Screen.Clear();

            Screen.Banner(title);

            for (int row = 0; row < usableRows; row++)
                Screen.WriteAt(FirstTextRow + row, scroll + row < wrapped.Count ? wrapped[scroll + row] : string.Empty, ConsoleColor.Gray);

            Screen.WriteAt(Math.Max(0, Console.WindowHeight - 2), "Keys    ↑/↓ scroll   PgUp/PgDn page   Home/End   Esc close", ConsoleTheme.Dim);

            if (DialogInput.ReadKey(host) is not ConsoleKeyInfo key)
                continue;

            if (Closes(key))
                return;

            switch (key.Key)
            {
                case ConsoleKey.UpArrow:
                    scroll = Math.Max(0, scroll - 1);
                    break;
                case ConsoleKey.DownArrow:
                    scroll = Math.Min(lastScroll, scroll + 1);
                    break;
                case ConsoleKey.PageUp:
                    scroll = Math.Max(0, scroll - usableRows);
                    break;
                case ConsoleKey.PageDown:
                    scroll = Math.Min(lastScroll, scroll + usableRows);
                    break;
                case ConsoleKey.Home:
                    scroll = 0;
                    break;
                case ConsoleKey.End:
                    scroll = lastScroll;
                    break;
            }
        }
    }

    /// <summary>The keys that close a text screen: the usual ones, and each key that opens one.</summary>
    internal static bool Closes(ConsoleKeyInfo key) =>
        key.Key is ConsoleKey.Escape or ConsoleKey.Q or ConsoleKey.Enter or ConsoleKey.I or ConsoleKey.L or ConsoleKey.W or ConsoleKey.F1
        || key.KeyChar == '?';

    /// <summary>
    /// Word-wraps each line to <paramref name="width"/> terminal columns, splitting
    /// at the last space that fits and hard-splitting words longer than a line, never
    /// inside a character. Tabs become four spaces. With <paramref name="fillRows"/>
    /// a word longer than a line is split where the line ends instead of starting a
    /// line of its own, so the line before it is not left short.
    /// </summary>
    internal static List<string> WrapLines(IEnumerable<string> lines, int width, bool fillRows = false)
    {
        List<string> result = new();
        foreach (string line in lines)
        {
            if (string.IsNullOrEmpty(line))
            {
                result.Add(string.Empty);
                continue;
            }

            string remaining = line.Replace("\t", "    ");
            while (TextColumns.Width(remaining) > width)
            {
                // The chars that fit in the line, which is width itself for plain
                // text; a line of wide characters fits half as many.
                int fit = Math.Max(1, TextColumns.Fit(remaining, width));
                int searchFrom = Math.Min(fit, remaining.Length - 1);
                int split = remaining.LastIndexOf(' ', searchFrom, searchFrom);
                if (split <= 0 || fillRows && TextColumns.Width(WordAt(remaining, split + 1)) > width)
                    split = fit;

                result.Add(remaining[..split].TrimEnd());
                remaining = remaining[split..].TrimStart();
            }

            result.Add(remaining);
        }

        return result;
    }

    /// <summary>The word of <paramref name="text"/> that starts at <paramref name="start"/>.</summary>
    private static string WordAt(string text, int start)
    {
        int end = text.IndexOf(' ', start);
        return end < 0 ? text[start..] : text[start..end];
    }
}
