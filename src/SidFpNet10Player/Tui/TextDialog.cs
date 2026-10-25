namespace SidFpNet10Player.Tui;

/// <summary>A full-screen, scrollable page of wrapped text.</summary>
internal static class TextDialog
{
    private const int FirstTextRow = 4;

    /// <summary>Shows the lines until the user presses Esc, Q or I.</summary>
    public static void Show(string title, IReadOnlyList<string> lines)
    {
        int scroll = 0;

        Console.Clear();
        ResizeTracker resize = ResizeTracker.Start();

        while (true)
        {
            int usableRows = Math.Max(5, Console.WindowHeight - 7);
            List<string> wrapped = WrapLines(lines, Math.Max(20, Console.WindowWidth - 2));
            int lastScroll = Math.Max(0, wrapped.Count - usableRows);
            scroll = Math.Clamp(scroll, 0, lastScroll);

            if (resize.Changed())
                Console.Clear();

            Screen.Banner(title);

            int row = FirstTextRow;
            foreach (string line in wrapped.Skip(scroll).Take(usableRows))
                Screen.WriteAt(row++, line, ConsoleColor.Gray);

            Screen.WriteAt(Math.Max(0, Console.WindowHeight - 2), "Keys    ↑/↓ scroll   PgUp/PgDn page   Home/End   Esc close", ConsoleColor.DarkGray);

            switch (Console.ReadKey(intercept: true).Key)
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
                case ConsoleKey.Escape:
                case ConsoleKey.Q:
                case ConsoleKey.I:
                    return;
            }
        }
    }

    /// <summary>
    /// Word-wraps each line to <paramref name="width"/>, splitting at the last space
    /// that fits and hard-splitting words longer than a line. Tabs become four spaces.
    /// </summary>
    internal static List<string> WrapLines(IEnumerable<string> lines, int width)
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
            while (remaining.Length > width)
            {
                int split = remaining.LastIndexOf(' ', Math.Min(width, remaining.Length - 1), Math.Min(width, remaining.Length - 1));
                if (split <= 0)
                    split = width;

                result.Add(remaining[..split].TrimEnd());
                remaining = remaining[split..].TrimStart();
            }

            result.Add(remaining);
        }

        return result;
    }
}
