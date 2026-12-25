using System.Collections.Concurrent;
using SidMe.App;
using SidMe.Hvsc;
using SidMe.Text;

namespace SidMe.Tui;

/// <summary>Full-screen pickers for a .sid file and for a folder.</summary>
public static class FileBrowser
{
    internal enum EntryKind
    {
        /// <summary>[OK] Use the folder being shown (folder mode only).</summary>
        UseCurrent,
        /// <summary>[M] Type or paste a path.</summary>
        Manual,
        /// <summary>[C] Clear the configured folder (folder mode, when allowed).</summary>
        Clear,
        Parent,
        /// <summary>A subfolder or, on Windows, another drive.</summary>
        Directory,
        Sid,
        /// <summary>A message such as an unreadable folder. Selecting it does nothing.</summary>
        Notice,
    }

    internal readonly record struct Entry(EntryKind Kind, string Text, string Path);

    internal sealed record BrowseMode(string Title, string ManualTitle, string LongHelp, string ShortHelp, bool PickDirectory, bool AllowClear)
    {
        /// <summary>What a typed path must be for the picker to return it.</summary>
        public bool Accepts(string path) => PickDirectory ? System.IO.Directory.Exists(path) : File.Exists(path);

        public static BrowseMode Sid() => new(
            "SID file browser",
            "Manual SID path",
            "↑/↓ select  Enter load, close  Space play, stay  V favourite  Backspace parent  G files/HVSC  M path  / filter  Esc close",
            "Enter load  Space play+stay  V fav  Bksp up  G HVSC  M path  / filter  Esc",
            PickDirectory: false,
            AllowClear: false);

        public static BrowseMode Folder(string title, bool allowClear) => new(
            title,
            "Manual folder path",
            allowClear
                ? "↑/↓ select  Enter open/use  Space/S select highlighted  Backspace parent  M manual  C clear  / filter  Esc cancel"
                : "↑/↓ select  Enter open/use  Space/S select highlighted  Backspace parent  M manual  / filter  Esc cancel",
            allowClear
                ? "↑/↓ Enter open  Spc/S select  Bksp up  M manual  C clear  / filter  Esc cancel"
                : "↑/↓ Enter open  Spc/S select  Bksp up  M manual  / filter  Esc cancel",
            PickDirectory: true,
            AllowClear: allowClear);
    }

    internal enum ActionKind
    {
        /// <summary>Nothing to do; keep browsing.</summary>
        Stay,
        /// <summary>Open the folder in <see cref="BrowseAction.Path"/>.</summary>
        Navigate,
        /// <summary>Ask for a typed path.</summary>
        Prompt,
        /// <summary>Close the picker with <see cref="BrowseAction.Path"/>: a path, "" for clear, null for cancel.</summary>
        Return,
    }

    internal readonly record struct BrowseAction(ActionKind Kind, string? Path = null);

    internal const int FirstEntryRow = 4;

    /// <param name="highlight">The entry to start on, typically the tune playing; the top when it is not listed.</param>
    /// <param name="host">Keeps playback watched while the browser is open.</param>
    /// <param name="session">Whose two views G changes between; null for a plain picker without them.</param>
    internal static string? BrowseForSid(string startDirectory, string? highlight = null, IDialogHost? host = null, PlayerSession? session = null) =>
        Browse(startDirectory, BrowseMode.Sid(), highlight, host, session);

    /// <returns>The chosen folder, an empty string when the user cleared it, or null when cancelled.</returns>
    internal static string? BrowseForDirectory(string startDirectory, string title = "Folder selector", bool allowClear = false,
        string? highlight = null, IDialogHost? host = null) =>
        Browse(startDirectory, BrowseMode.Folder(title, allowClear), highlight, host);

    /// <summary>
    /// What a key does to the highlighted entry. Pure, so the differences between
    /// the two modes are pinned by checks rather than by reading two loops side by
    /// side: Space, S and C exist only in folder mode (C only when clearing is
    /// allowed), [OK] returns the folder being shown, and Enter on a folder always
    /// opens it while Space/S picks it.
    /// </summary>
    internal static BrowseAction Activate(ConsoleKey key, Entry entry, BrowseMode mode, string current)
    {
        if (key == ConsoleKey.Escape)
            return new(ActionKind.Return, null);
        if (key == ConsoleKey.C && mode.AllowClear)
            return new(ActionKind.Return, string.Empty);
        if (key == ConsoleKey.M)
            return new(ActionKind.Prompt);
        if (key == ConsoleKey.Backspace)
            return new(ActionKind.Navigate, System.IO.Directory.GetParent(current)?.FullName ?? current);

        bool select = mode.PickDirectory && key is ConsoleKey.Spacebar or ConsoleKey.S;
        if (key != ConsoleKey.Enter && !select)
            return new(ActionKind.Stay);

        return entry.Kind switch
        {
            EntryKind.Clear => new(ActionKind.Return, string.Empty),
            EntryKind.UseCurrent => new(ActionKind.Return, current),
            EntryKind.Manual => new(ActionKind.Prompt),
            EntryKind.Directory or EntryKind.Parent => select
                ? new(ActionKind.Return, entry.Path)
                : new(ActionKind.Navigate, entry.Path),
            EntryKind.Sid => new(ActionKind.Return, entry.Path),
            // Nothing to open or pick. An unreadable folder used to count as a
            // folder, so Space returned it as the HVSC root.
            _ => new(ActionKind.Stay),
        };
    }

    private static string? Browse(string startDirectory, BrowseMode mode, string? highlight, IDialogHost? host, PlayerSession? session = null)
    {
        BrowseViews? views = session?.Views;
        using var details = new DetailsReader(session);
        string current = NormalizeStartDirectory(startDirectory);
        views?.Opened(current);
        // Listed once per folder, not once per key: re-reading and re-sorting on
        // every arrow press was slow on large HVSC folders and network drives.
        List<Entry> all = List();
        List<Entry> entries = all;
        string? notice = null;
        // Typed with / while a filter is on, null otherwise.
        string? filter = null;
        int selected = HighlightIndex(all, highlight);
        int scroll = 0;
        bool centre = true;
        bool clear = true;
        ResizeTracker resize = ResizeTracker.Start();

        List<Entry> List()
        {
            bool top = views is { IsHvsc: true } && views.IsRoot(current);
            List<Entry> listed = BuildEntries(current, mode, inCollection: views is { IsHvsc: true }, top);
            details.Start([.. listed.Where(entry => entry.Kind == EntryKind.Sid).Select(entry => entry.Path)]);
            return listed;
        }

        // On the playing tune when opened, and on the folder just left when going
        // up: the highlight always started at the top, so the tune next to the one
        // playing, or the next musician's folder, meant scrolling down from there.
        void Navigate(string directory, string? keep)
        {
            // A typed "C:\C64\C64Music\" kept its separator, and its [..] entry
            // then pointed at the folder itself. Roots keep theirs.
            current = Path.TrimEndingDirectorySeparator(directory);
            views?.Opened(current);
            all = List();
            entries = all;
            filter = null;
            selected = HighlightIndex(all, keep);
            scroll = 0;
            centre = true;
            clear = true;
        }

        void SetFilter(string? text)
        {
            string? keep = text is null && entries.Count > 0 ? entries[selected].Path : null;
            filter = text;
            entries = text is null ? all : Filter(all, text, details.For);
            // Without the filter the list goes on where it was, not at the top.
            selected = keep is { Length: > 0 } ? HighlightIndex(all, keep) : 0;
            scroll = 0;
            centre = true;
        }

        while (true)
        {
            // Never more rows than fit below the header: a floor above that put the
            // highlight off screen on a short window, where Enter then acted on an
            // entry nobody could see.
            int pageRows = Math.Max(1, Console.WindowHeight - FirstEntryRow - 1);
            selected = Math.Clamp(selected, 0, entries.Count - 1);
            if (centre)
            {
                scroll = Math.Max(0, selected - pageRows / 2);
                centre = false;
            }
            if (selected < scroll) scroll = selected;
            if (selected >= scroll + pageRows) scroll = selected - pageRows + 1;

            if (resize.Changed())
                clear = true;
            if (clear)
            {
                Screen.Clear();
                clear = false;
            }

            string title = views is null ? mode.Title : views.IsHvsc ? "HVSC browser" : "File browser";
            Draw(mode, title, views?.Name(current) ?? current, entries, selected, scroll, pageRows,
                filter is null ? notice : FilterLine(filter, entries, all), details.For, session?.CurrentFile);

            if (DialogInput.ReadKey(host) is not ConsoleKeyInfo info)
                continue;

            notice = null;
            ConsoleKey key = info.Key;
            switch (key)
            {
                case ConsoleKey.UpArrow: selected--; continue;
                case ConsoleKey.DownArrow: selected++; continue;
                case ConsoleKey.PageUp: selected -= pageRows; continue;
                case ConsoleKey.PageDown: selected += pageRows; continue;
                case ConsoleKey.Home: selected = 0; continue;
                case ConsoleKey.End: selected = entries.Count - 1; continue;
            }

            // A folder of 1,298 tunes, Rob Hubbard's say, took about 60 PgDn presses
            // to cross. While a filter is on, every printable key is text, M, S and
            // Space included; Backspace edits it, Esc drops it, Enter opens.
            if (filter is not null)
            {
                if (key == ConsoleKey.Escape)
                {
                    SetFilter(null);
                    continue;
                }
                if (key == ConsoleKey.Backspace)
                {
                    SetFilter(filter.Length > 0 ? filter[..^1] : null);
                    continue;
                }
                if (key != ConsoleKey.Enter)
                {
                    if (!char.IsControl(info.KeyChar))
                        SetFilter(filter + info.KeyChar);
                    continue;
                }
            }
            else if (info.KeyChar == '/')
            {
                // By character: '/' is Oem2 on a US layout, Shift+7 on a German
                // one, and Divide on Unix terminals.
                SetFilter(string.Empty);
                continue;
            }

            if (views is not null && filter is null && key == ConsoleKey.G)
            {
                if (views.Switch(!views.IsHvsc) is string other)
                    Navigate(other, highlight);
                else
                    notice = "No HVSC collection yet: on the main screen D downloads it, H picks its folder.";
                continue;
            }

            // Listening through a folder: the browser used to close with every tune.
            if (session is not null && filter is null && entries[selected] is { Kind: EntryKind.Sid } tune && key is ConsoleKey.Spacebar or ConsoleKey.V)
            {
                try
                {
                    notice = key == ConsoleKey.V ? session.ToggleFavourite(tune.Path) : session.LoadTune(tune.Path);
                }
                catch (Exception ex) when (ex is InvalidOperationException or IOException or UnauthorizedAccessException)
                {
                    notice = ex.Message;
                }
                continue;
            }

            // The collection's view ends at its root.
            if (views is not null && filter is null && key == ConsoleKey.Backspace && views.Above(current) is null)
                continue;

            Entry chosen = entries[selected];
            BrowseAction action = Activate(key, chosen, mode, current);
            switch (action.Kind)
            {
                case ActionKind.Return:
                    return action.Path;

                case ActionKind.Navigate:
                    bool up = key == ConsoleKey.Backspace || chosen.Kind == EntryKind.Parent;
                    Navigate(action.Path!, up ? current : null);
                    break;

                case ActionKind.Prompt:
                    BrowseAction typed = PromptForPath(current, mode);
                    if (typed.Kind == ActionKind.Return)
                        return typed.Path;
                    if (typed.Kind == ActionKind.Navigate)
                        Navigate(typed.Path!, null);
                    clear = true;
                    break;
            }
        }
    }

    /// <summary>The entry for <paramref name="path"/>, a folder or a tune, or the top when it is not listed.</summary>
    internal static int HighlightIndex(IReadOnlyList<Entry> entries, string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
            return 0;

        try
        {
            string?[] paths = entries.Select(e => e.Kind is EntryKind.Directory or EntryKind.Sid ? e.Path : null).ToArray();
            return Math.Max(0, Paths.IndexOf(paths, path));
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return 0;
        }
    }

    /// <summary>
    /// The folders and tunes whose names hold every word of <paramref name="text"/>,
    /// in any order and letter case. The fixed entries ([OK], [M], [C], [..]) are
    /// left out while filtering; with no match, one notice says so, because the
    /// list is never empty.
    /// </summary>
    /// <param name="details">Titles and authors as far as they are read; a tune is found by them too.</param>
    internal static List<Entry> Filter(IReadOnlyList<Entry> all, string text, Func<string, TuneDetails?>? details = null)
    {
        string[] terms = text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        List<Entry> matches = all
            .Where(e => InFolder(e) && Matches(e.Text + "\n" + (e.Kind == EntryKind.Sid ? details?.Invoke(e.Path)?.Credits(e.Text) : null)))
            .ToList();
        if (matches.Count == 0)
            matches.Add(new Entry(EntryKind.Notice, $"<no match for \"{text.Trim()}\">", string.Empty));
        return matches;

        bool Matches(string words) => terms.All(term => words.Contains(term, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>The row under the help while filtering: what was typed, and how many of the folder's entries match.</summary>
    internal static string FilterLine(string filter, IReadOnlyList<Entry> shown, IReadOnlyList<Entry> all) =>
        $"Filter: {filter}_   {shown.Count(InFolder):N0} of {all.Count(InFolder):N0}   Esc clears";

    /// <summary>A subfolder or a tune of the folder shown; not a fixed entry, and not another drive.</summary>
    private static bool InFolder(Entry entry) =>
        entry.Kind == EntryKind.Sid
        || entry.Kind == EntryKind.Directory && !string.Equals(Path.GetPathRoot(entry.Path), entry.Path, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Reads the listed tunes' titles, authors and HVSC facts in the background;
    /// the rows show them as they come, with the next redraw.
    /// </summary>
    private sealed class DetailsReader(PlayerSession? session) : IDisposable
    {
        private CancellationTokenSource? _cancel;
        private ConcurrentDictionary<string, TuneDetails> _known = new();

        public TuneDetails? For(string file) => _known.GetValueOrDefault(file);

        public void Start(string[] files)
        {
            _cancel?.Cancel();
            var known = _known = new();
            if (session is null || files.Length == 0)
                return;

            CancellationToken cancel = (_cancel = new CancellationTokenSource()).Token;
            string? root = session.Config.HvscRootFolder;
            _ = Task.Run(() =>
            {
                int next = 0;
                foreach (IReadOnlyList<TuneDetails> batch in FolderDetails.Read(files, root, cancel))
                {
                    foreach (TuneDetails details in batch)
                        known[files[next++]] = details;
                }
            }, cancel);
        }

        public void Dispose() => _cancel?.Cancel();
    }

    /// <summary>The width of the name column once a window has room for the details beside it.</summary>
    private const int NameColumn = 34;

    /// <summary>A tune's row: name, title and author, and HVSC's facts at the right edge.</summary>
    internal static string TuneLine(string line, TuneDetails details, int width)
    {
        if (width < 60)
            return line;

        string name = TextColumns.Width(line) > NameColumn ? TextColumns.Clip(line, NameColumn - 1) + "…" : line;
        name += new string(' ', NameColumn - TextColumns.Width(name) + 2);
        string facts = details.Facts;
        int room = width - NameColumn - 2 - (facts.Length > 0 ? facts.Length + 2 : 0);
        string all = details.Credits(line[(line.IndexOf(']') + 1)..].Trim());
        string credits = TextColumns.Width(all) > room ? TextColumns.Clip(all, room - 1) + "…" : all;
        return facts.Length == 0 ? name + credits
            : name + credits + new string(' ', room - TextColumns.Width(credits) + 2) + facts;
    }

    internal static void Draw(BrowseMode mode, string title, string current, List<Entry> entries, int selected, int scroll, int pageRows, string? filterLine,
        Func<string, TuneDetails?>? details = null, string? playing = null)
    {
        Screen.WriteAt(0, title, ConsoleColor.Cyan);
        // Through WriteAt like every other row: the folder name comes from the file
        // system, and on Linux it can contain control characters that would
        // otherwise reach the terminal, or be long enough to wrap and push the
        // list out of line with the selection.
        Screen.WriteAt(1, current, ConsoleColor.Gray);
        Screen.WriteAt(2, Console.WindowWidth > mode.LongHelp.Length ? mode.LongHelp : mode.ShortHelp, ConsoleTheme.Dim);
        Screen.WriteAt(3, filterLine ?? string.Empty, ConsoleColor.Yellow);

        int row = FirstEntryRow;
        int maxWidth = Math.Max(10, Console.WindowWidth - 1);
        foreach (Entry entry in entries.Skip(scroll).Take(pageRows))
        {
            bool isSelected = row - FirstEntryRow + scroll == selected;
            string line = $"{Prefix(entry.Kind),-5} {entry.Text}";
            if (entry.Kind == EntryKind.Sid && details?.Invoke(entry.Path) is TuneDetails known)
                line = TuneLine(line, known, maxWidth);
            if (TextColumns.Width(line) > maxWidth)
                line = TextColumns.Clip(line, maxWidth - 1) + "…";

            // Every row on a bar, black or the white highlight, as the picker has
            // always drawn it; on a light terminal theme the bar is what keeps the
            // yellow and gray entries readable.
            Screen.WriteAt(row++, line,
                isSelected ? ConsoleColor.Black : entry.Kind == EntryKind.Sid && entry.Path == playing ? ConsoleColor.Green : Colour(entry.Kind),
                background: isSelected ? ConsoleColor.White : ConsoleColor.Black);
        }

        // Blank whatever a longer listing left behind.
        for (; row < FirstEntryRow + pageRows; row++)
            Screen.WriteAt(row, string.Empty, ConsoleColor.Gray);
    }

    private static string Prefix(EntryKind kind) => kind switch
    {
        EntryKind.Clear => "[C]",
        EntryKind.UseCurrent => "[OK]",
        EntryKind.Manual => "[M]",
        EntryKind.Parent => "[..]",
        EntryKind.Directory => "[D]",
        EntryKind.Notice => "[!]",
        _ => "[SID]",
    };

    private static ConsoleColor Colour(EntryKind kind) => kind switch
    {
        EntryKind.Clear => ConsoleColor.Red,
        EntryKind.UseCurrent => ConsoleColor.Green,
        EntryKind.Parent or EntryKind.Directory => ConsoleColor.Yellow,
        EntryKind.Notice => ConsoleColor.DarkYellow,
        _ => ConsoleColor.Gray,
    };

    private static string NormalizeStartDirectory(string startDirectory)
    {
        if (System.IO.Directory.Exists(startDirectory))
            return Path.GetFullPath(startDirectory);

        return Environment.CurrentDirectory;
    }

    /// <param name="inCollection">In the collection's view: no other drives.</param>
    /// <param name="top">The folder is that view's root: nothing above it.</param>
    internal static List<Entry> BuildEntries(string current, BrowseMode mode, bool inCollection = false, bool top = false)
    {
        var entries = new List<Entry>();
        if (mode.PickDirectory)
            entries.Add(new Entry(EntryKind.UseCurrent, $"use this folder: {current}", current));

        entries.Add(new Entry(EntryKind.Manual, mode.PickDirectory ? "type/paste full folder path..." : "type/paste full SID path...", current));

        if (mode.AllowClear)
            entries.Add(new Entry(EntryKind.Clear, "clear configured folder", string.Empty));

        DirectoryInfo? parent = System.IO.Directory.GetParent(current);
        if (parent is not null && !top)
            entries.Add(new Entry(EntryKind.Parent, parent.FullName, parent.FullName));

        // Only at the top of a drive, where there is no ".." to go up by: in every
        // folder, two dozen drives stood between ".." and the tunes.
        if (OperatingSystem.IsWindows() && !inCollection && parent is null)
        {
            foreach (string drive in System.IO.Directory.GetLogicalDrives().OrderBy(d => d, StringComparer.OrdinalIgnoreCase))
            {
                if (!string.Equals(Path.GetPathRoot(current), drive, StringComparison.OrdinalIgnoreCase))
                    entries.Add(new Entry(EntryKind.Directory, drive, drive));
            }
        }

        try
        {
            // One pass over the folder for both lists: reading it once for the
            // folders and again for the tunes doubled the wait on WSL's /mnt and on
            // network shares. A link to a folder comes back as a DirectoryInfo, as
            // it did from EnumerateDirectories.
            var folders = new List<Entry>();
            var tunes = new List<Entry>();
            foreach (FileSystemInfo item in new DirectoryInfo(current).EnumerateFileSystemInfos("*", Paths.SidFiles))
            {
                if (item is DirectoryInfo)
                    folders.Add(new Entry(EntryKind.Directory, item.Name, item.FullName));
                else if (!mode.PickDirectory && item.Name.EndsWith(".sid", StringComparison.OrdinalIgnoreCase))
                    tunes.Add(new Entry(EntryKind.Sid, item.Name, item.FullName));
            }

            entries.AddRange(folders.OrderBy(e => e.Text, StringComparer.OrdinalIgnoreCase));
            entries.AddRange(tunes.OrderBy(e => e.Text, StringComparer.OrdinalIgnoreCase));
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException)
        {
            entries.Add(new Entry(EntryKind.Notice, $"<cannot read directory: {ex.Message}>", current));
        }

        return entries;
    }

    /// <summary>Asks for a path and decides what it means; says why when it means nothing.</summary>
    private static BrowseAction PromptForPath(string currentDirectory, BrowseMode mode)
    {
        string? path = PromptManualPath(currentDirectory, mode.ManualTitle);
        if (string.IsNullOrWhiteSpace(path))
            return new(ActionKind.Stay);

        (BrowseAction action, string? notice) = Typed(path, mode);
        if (notice is not null)
            ShowNotice(notice);
        return action;
    }

    /// <summary>
    /// What a typed full path does. Pure, so the checks pin it. A folder typed
    /// into the SID picker opens it, the quickest way into a deep HVSC folder, and
    /// a path that is not accepted is named. Both used to fall silently back to
    /// the listing, which looked as though the typing had been lost.
    /// </summary>
    internal static (BrowseAction Action, string? Notice) Typed(string path, BrowseMode mode)
    {
        if (mode.Accepts(path))
            return (new(ActionKind.Return, path), null);

        if (!mode.PickDirectory && System.IO.Directory.Exists(path))
            return (new(ActionKind.Navigate, path), null);

        string problem = mode.PickDirectory && File.Exists(path) ? "That is a file, not a folder" : "Not found";
        return (new(ActionKind.Stay), $"{problem}: {path}");
    }

    private static void ShowNotice(string message)
    {
        ConsoleTheme.WriteError(Screen.ClipToWidth(SidCharset.ForDisplay(message)));
        Console.WriteLine("Press any key.");
        Console.ReadKey(intercept: true);
    }

    private static string? PromptManualPath(string currentDirectory, string title)
    {
        Screen.Clear();
        ConsoleTheme.WriteHeader(title);
        Console.WriteLine("Enter a full path or a path relative to:");
        Console.WriteLine(Screen.ClipToWidth(SidCharset.ForDisplay(currentDirectory)));
        Console.WriteLine();
        Console.Write("> ");

        // The main screen hides the cursor, so without this the user types blind.
        bool cursorWasVisible = false;
        try
        {
            cursorWasVisible = OperatingSystem.IsWindows() && Console.CursorVisible;
            Console.CursorVisible = true;
        }
        catch (IOException)
        {
            // Some terminals refuse; typing still works.
        }

        string? raw;
        try
        {
            raw = Console.ReadLine();
        }
        finally
        {
            try { Console.CursorVisible = cursorWasVisible; } catch (IOException) { }
        }

        if (string.IsNullOrWhiteSpace(raw))
            return null;

        try
        {
            string literal = ResolveTyped(raw.Trim().Trim('"'), currentDirectory);

            // A path dropped or pasted into a Unix terminal arrives shell-quoted:
            // GNOME Terminal and the other VTE terminals wrap it in single quotes,
            // and a path copied from a shell carries backslash escapes. The
            // unquoted form is tried only when the literal one names nothing,
            // because quotes and backslashes are legal in Linux file names.
            if (!File.Exists(literal) && !System.IO.Directory.Exists(literal)
                && ShellUnquote(raw.Trim(), OperatingSystem.IsWindows()) is string unquoted)
            {
                string candidate = ResolveTyped(unquoted, currentDirectory);
                if (File.Exists(candidate) || System.IO.Directory.Exists(candidate))
                    return candidate;
            }

            return literal;
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            // A malformed path threw out of the browser entirely. Treat it as a
            // cancelled entry so the user stays where they were.
            ShowNotice($"That is not a usable path: {ex.Message}");
            return null;
        }
    }

    private static string ResolveTyped(string path, string currentDirectory) =>
        Path.GetFullPath(Path.IsPathRooted(path) ? path : Path.Combine(currentDirectory, path));

    /// <summary>
    /// <paramref name="text"/> with one layer of shell quoting removed: a matching
    /// pair of outer quotes, with g_shell_quote's '\'' inside single quotes, or
    /// backslash escapes outside Windows, where a backslash is a path separator.
    /// Null when there is no quoting to remove.
    /// </summary>
    internal static string? ShellUnquote(string text, bool isWindows)
    {
        if (text.Length >= 2 && (text[0] == '\'' || text[0] == '"') && text[^1] == text[0])
        {
            string inner = text[1..^1];
            return text[0] == '\'' ? inner.Replace("'\\''", "'", StringComparison.Ordinal) : inner;
        }

        if (!isWindows && text.Contains('\\'))
        {
            var unescaped = new System.Text.StringBuilder(text.Length);
            for (int i = 0; i < text.Length; i++)
            {
                if (text[i] == '\\' && i + 1 < text.Length)
                    i++;
                unescaped.Append(text[i]);
            }
            return unescaped.ToString();
        }

        return null;
    }
}
