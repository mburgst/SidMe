using SidMe.App;
using SidMe.Hvsc;
using SidMe.Text;

namespace SidMe.Tui;

/// <summary>Finds a tune by typing: in HVSC, or among the favourites and the tunes played last.</summary>
internal static class SearchScreen
{
    private const int MaxShown = 500;

    /// <summary>What <see cref="Show"/> lists for the words typed so far, and the line that says how much of it that is.</summary>
    internal delegate (List<FileBrowser.Entry> Entries, string Count) Source(string query);

    /// <summary>The list for <paramref name="query"/> in a collection.</summary>
    internal static (List<FileBrowser.Entry> Entries, string Count) Search(HvscSearch search, string query)
    {
        var (shown, total, note, _) = search.Find(query, MaxShown);
        bool technical = TechnicalTerm.AnyIn(query);
        var entries = new List<FileBrowser.Entry>(shown.Count);
        foreach (FoundTune tune in shown)
        {
            string? detail = technical ? tune.Facts?.Describe() : null;
            string gap = technical ? "  " : "";
            string text = tune.Title.Length > 0 ? $"{detail}{gap}{tune.Title} - {tune.Credits}  {tune.Path}"
                : technical ? $"{detail}{gap}{tune.Path}" : tune.Path;
            entries.Add(new FileBrowser.Entry(FileBrowser.EntryKind.Sid, text, tune.Path));
        }
        if (entries.Count == 0)
            entries.Add(Nothing($"<no tune matches \"{query.Trim()}\">"));

        string count = total > shown.Count
            ? $"{total:N0} tunes match, the first {shown.Count:N0} are listed; keep typing"
            : total == 1 ? "1 tune matches" : $"{total:N0} tunes match";
        if (string.IsNullOrWhiteSpace(query))
            count = $"also {TechnicalTerm.Help}";
        return (entries, note.Length == 0 ? count : $"{count} ({note})");
    }

    /// <summary>The favourites, then the tunes played last, with every word typed in title, author or path.</summary>
    internal static (List<FileBrowser.Entry> Entries, string Count) Search(UserLibrary library, string query)
    {
        var filter = new WordFilter(query);
        List<FileBrowser.Entry> Listed(IReadOnlyList<LibraryTune> tunes, string mark) =>
            [.. tunes.Select(tune => new FileBrowser.Entry(FileBrowser.EntryKind.Sid, $"{mark} {tune.Title} - {tune.Author}  {tune.Path}", tune.Path))
                .Where(entry => filter.Matches(entry.Text))];

        List<FileBrowser.Entry> favourites = Listed(library.Favourites, "*");
        List<FileBrowser.Entry> recent = Listed(library.Recent, " ");
        List<FileBrowser.Entry> entries = [.. favourites, .. recent];
        if (entries.Count == 0)
            entries.Add(Nothing(filter.IsEmpty ? "<nothing yet: V marks a favourite>" : "<no tune matches>"));
        return (entries, $"{favourites.Count} favourites (*), then {recent.Count} played last");
    }

    private static FileBrowser.Entry Nothing(string text) => new(FileBrowser.EntryKind.Notice, text, string.Empty);

    /// <summary>The path picked, or null when the search was closed.</summary>
    public static string? Show(string title, Source source, IDialogHost? host = null)
    {
        var mode = new FileBrowser.BrowseMode(
            title,
            string.Empty,
            "Type words of title, author or folder  ↑/↓ select  Enter play  Backspace edit  Esc close",
            "Type to search  ↑/↓ select  Enter play  Esc close",
            PickDirectory: false,
            AllowClear: false);

        string query = string.Empty;
        (List<FileBrowser.Entry> entries, string count) = source(query);
        DateTime listed = DateTime.UtcNow;
        int selected = 0;
        int scroll = 0;
        bool clear = true;
        ResizeTracker resize = ResizeTracker.Start();

        void Update()
        {
            (entries, count) = source(query);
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

            FileBrowser.Draw(mode, mode.Title, $"Find: {query}_", entries, selected, scroll, pageRows, count);

            if (DialogInput.ReadKey(host) is not ConsoleKeyInfo info)
            {
                // The titles may have been read meanwhile. The selection stays.
                if (DateTime.UtcNow - listed > TimeSpan.FromSeconds(1) && count.Contains("reading titles"))
                {
                    (entries, count) = source(query);
                    listed = DateTime.UtcNow;
                }
                continue;
            }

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
