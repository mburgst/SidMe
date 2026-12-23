using SidFpNet10Player.Hvsc;

namespace SidFpNet10Player.Tui;

/// <summary>Finds a tune in HVSC by name, over the paths Songlengths.md5 lists.</summary>
internal static class SearchScreen
{
    private const int MaxShown = 500;

    /// <summary>The list for <paramref name="query"/>, and the line that says how much of it is shown.</summary>
    internal static (List<FileBrowser.Entry> Entries, string Count) Search(HvscPathList list, string query)
    {
        (List<string> shown, int total) = list.Find(query, MaxShown);
        List<FileBrowser.Entry> entries = shown
            .Select(path => new FileBrowser.Entry(FileBrowser.EntryKind.Sid, path, path))
            .ToList();
        if (entries.Count == 0)
            entries.Add(new FileBrowser.Entry(FileBrowser.EntryKind.Notice, $"<no tune matches \"{query.Trim()}\">", string.Empty));

        string count = total > shown.Count
            ? $"{total:N0} tunes match, the first {shown.Count:N0} are listed; keep typing"
            : total == 1 ? "1 tune matches" : $"{total:N0} tunes match";
        return (entries, count);
    }

    /// <summary>The HVSC path picked, or null when the search was closed.</summary>
    public static string? Show(HvscPathList list, IDialogHost? host = null)
    {
        var mode = new FileBrowser.BrowseMode(
            $"Find in HVSC ({list.Count:N0} tunes)",
            string.Empty,
            "Type words of the name or folder  ↑/↓ select  Enter play  Backspace edit  Esc close",
            "Type to search  ↑/↓ select  Enter play  Esc close",
            PickDirectory: false,
            AllowClear: false);

        string query = string.Empty;
        (List<FileBrowser.Entry> entries, string count) = Search(list, query);
        int selected = 0;
        int scroll = 0;
        bool clear = true;
        ResizeTracker resize = ResizeTracker.Start();

        void Update()
        {
            (entries, count) = Search(list, query);
            selected = 0;
            scroll = 0;
        }

        while (true)
        {
            int pageRows = Math.Max(1, Console.WindowHeight - FileBrowser.FirstEntryRow - 1);
            selected = Math.Clamp(selected, 0, entries.Count - 1);
            if (selected < scroll) scroll = selected;
            if (selected >= scroll + pageRows) scroll = selected - pageRows + 1;

            if (resize.Changed())
                clear = true;
            if (clear)
            {
                Screen.Clear();
                clear = false;
            }

            FileBrowser.Draw(mode, $"Find: {query}_", entries, selected, scroll, pageRows, count);

            if (DialogInput.ReadKey(host) is not ConsoleKeyInfo info)
                continue;

            switch (info.Key)
            {
                case ConsoleKey.UpArrow: selected--; continue;
                case ConsoleKey.DownArrow: selected++; continue;
                case ConsoleKey.PageUp: selected -= pageRows; continue;
                case ConsoleKey.PageDown: selected += pageRows; continue;
                case ConsoleKey.Home: selected = 0; continue;
                case ConsoleKey.End: selected = entries.Count - 1; continue;
                case ConsoleKey.Escape:
                    return null;
                case ConsoleKey.Enter:
                    if (entries[selected].Kind == FileBrowser.EntryKind.Sid)
                        return entries[selected].Path;
                    continue;
                case ConsoleKey.Backspace:
                    if (query.Length > 0)
                    {
                        query = query[..^1];
                        Update();
                    }
                    continue;
            }

            if (!char.IsControl(info.KeyChar))
            {
                query += info.KeyChar;
                Update();
            }
        }
    }
}
