using System.Globalization;
using SidMe.App;
using SidMe.Hvsc;
using SidMe.Text;

namespace SidMe.Tui;

/// <summary>Finds a tune by typing: in HVSC, or among the favourites and the tunes played last.</summary>
internal static class SearchScreen
{
    private const int MaxShown = 500;

    /// <summary>What <see cref="Show"/> lists for the words typed so far, and the line that says how much of it that is.</summary>
    internal readonly record struct Results(List<FileBrowser.Entry> Entries, string Count, bool Refresh = false);
    internal delegate Results Source(string query);

    /// <summary>Resolve the database paths only on opening and when the collection changes.</summary>
    internal static Source ForCollection(PlayerSession session)
    {
        int generation = -1;
        HvscSearch? search = null;
        return query =>
        {
            if (generation != session.HvscGeneration)
            {
                search = session.Search;
                generation = session.HvscGeneration;
            }
            return Search(search, query);
        };
    }

    /// <summary>The list for <paramref name="query"/> in a collection.</summary>
    internal static Results Search(HvscSearch? search, string query)
    {
        if (search is null)
            return new([Nothing("<no collection>")], "Choose the HVSC folder with H.");
        var (shown, total, note, refresh, technical) = search.Find(query, MaxShown);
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
            count = $"{total:N0} tunes · also {TechnicalTerm.Help}";
        return new(entries, note.Length == 0 ? count : $"{count} ({note})", refresh);
    }

    // Show samples the generation exactly once on opening and after each
    // input wait. Search the very same lists, even if another player writes.
    internal static FileBrowser.Entry? ShowLibrary(UserLibrary library, IDialogHost host)
    {
        UserLibrary.LibrarySnapshot snapshot = default;
        int Refresh()
        {
            snapshot = library.Snapshot(null);
            return snapshot.Version;
        }

        return Show("Favourites and tunes played last", query => Search(snapshot, query), Refresh, host);
    }

    /// <summary>The favourites, then the tunes played last, with every word typed in title, author or path.</summary>
    internal static Results Search(UserLibrary library, string query) => Search(library.Snapshot(null), query);

    internal static Results Search(UserLibrary.LibrarySnapshot snapshot, string query)
    {
        var filter = new WordFilter(query);
        IReadOnlyList<LibraryTune> favourites = snapshot.Favourites, recent = snapshot.Recent;
        var entries = new List<FileBrowser.Entry>(filter.IsEmpty ? favourites.Count + recent.Count : 0);

        void List(IReadOnlyList<LibraryTune> tunes, bool favourites)
        {
            string mark = favourites ? "*" : " ";
            foreach (LibraryTune tune in tunes)
            {
                if (!filter.IsEmpty && !filter.MatchesFields(tune.Title, tune.Author, tune.Path, mark, "-"))
                    continue;
                entries.Add(new FileBrowser.Entry(FileBrowser.EntryKind.Sid, $"{mark} {tune.Title} - {tune.Author}  {tune.Path}", tune.Path, favourites));
            }
        }

        List(favourites, favourites: true);
        int stars = entries.Count;
        List(recent, favourites: false);
        int played = entries.Count - stars;
        if (entries.Count == 0)
            entries.Add(Nothing(filter.IsEmpty ? "<nothing yet: V marks a favourite>" : "<no tune matches>"));
        return new(entries, $"{stars} favourites (*), then {played} played last");
    }

    /// <summary>Console input can split one character over two consecutive keystrokes.</summary>
    internal struct TextInput
    {
        private char _high;
        public readonly bool Pending => _high != 0;

        public string Append(string text, char key)
        {
            char high = _high;
            _high = char.IsHighSurrogate(key) ? key : default;
            if (Pending)
                return text;
            if (char.IsLowSurrogate(key))
                return high == 0 ? text : $"{text}{high}{key}";
            return text + key;
        }

        public string Backspace(string text)
        {
            if (Pending || text.Length == 0)
            {
                _high = default;
                return text;
            }
            int last = StringInfo.ParseCombiningCharacters(text)[^1];
            return text[..last];
        }
    }

    private static FileBrowser.Entry Nothing(string text) => new(FileBrowser.EntryKind.Notice, text, string.Empty);

    // A name-only hit can move to another row or disappear entirely.
    // Never let Enter play an unrelated tune that took its place.
    internal static int KeepSelection(FileBrowser.Entry? previous, List<FileBrowser.Entry> entries) =>
        previous is not FileBrowser.Entry row ? -1 : row.Kind != FileBrowser.EntryKind.Sid ? 0
        : entries.FindIndex(entry => entry.Kind == FileBrowser.EntryKind.Sid
            && entry.FromFavourites == row.FromFavourites && entry.Path == row.Path);

    /// <summary>The row picked, or null when the search was closed.</summary>
    public static FileBrowser.Entry? Show(string title, Source source, Func<int> generation, IDialogHost host)
    {
        var mode = new FileBrowser.BrowseMode(
            title,
            string.Empty,
            "Type words of title, author or folder  ↑/↓ select  Enter play  Backspace edit  Esc close",
            "Type to search  ↑/↓ select  Enter play  Esc close",
            PickDirectory: false,
            AllowClear: false);

        string query = string.Empty;
        var typing = new TextInput();
        int version = generation();
        var (entries, count, refresh) = source(query);
        DateTime listed = DateTime.UtcNow;
        int selected = 0;
        int scroll = 0;
        bool clear = true;
        ResizeTracker resize = ResizeTracker.Start();

        void Update()
        {
            (entries, count, refresh) = source(query);
            listed = DateTime.UtcNow;
            selected = 0;
            scroll = 0;
        }

        while (true)
        {
            int pageRows = Math.Max(1, Console.WindowHeight - FileBrowser.FirstEntryRow - 1);
            if (selected >= entries.Count)
                selected = entries.Count - 1;
            if (selected < scroll) scroll = Math.Max(0, selected);
            if (selected >= scroll + pageRows) scroll = selected - pageRows + 1;

            if (resize.Changed())
                clear = true;
            if (clear)
            {
                Screen.Clear();
                clear = false;
            }

            FileBrowser.Draw(mode, mode.Title, $"Find: {query}_", entries, selected, scroll, pageRows,
                selected < 0 ? $"Choose a tune again. {count}" : count);

            ConsoleKeyInfo? input = DialogInput.ReadKey(host);
            // Idle can finish a download or update the shared favourites.
            int current = generation();
            if (version != current || (input is null && refresh && DateTime.UtcNow - listed > TimeSpan.FromSeconds(1)))
            {
                version = current;
                FileBrowser.Entry? previous = selected < 0 ? null : entries[selected];
                Update();
                selected = KeepSelection(previous, entries);
                if (input?.Key == ConsoleKey.Enter)
                    continue;   // show the updated list before accepting it
            }
            if (input is not ConsoleKeyInfo info)
                continue;

            switch (info.Key)
            {
                case ConsoleKey.UpArrow: selected = Math.Max(0, selected - 1); continue;
                case ConsoleKey.DownArrow: selected++; continue;
                case ConsoleKey.PageUp: selected = Math.Max(0, selected - pageRows); continue;
                case ConsoleKey.PageDown: selected += pageRows; continue;
                case ConsoleKey.Home: selected = 0; continue;
                case ConsoleKey.End: selected = entries.Count - 1; continue;
                case ConsoleKey.Escape:
                    return null;
                case ConsoleKey.Enter:
                    if (selected >= 0 && entries[selected].Kind == FileBrowser.EntryKind.Sid)
                        return entries[selected];
                    continue;
                case ConsoleKey.Backspace:
                    if (query.Length > 0 || typing.Pending)
                    {
                        query = typing.Backspace(query);
                        Update();
                    }
                    continue;
            }

            if (!char.IsControl(info.KeyChar))
            {
                string next = typing.Append(query, info.KeyChar);
                if (next == query)
                    continue;
                query = next;
                Update();
            }
        }
    }
}
