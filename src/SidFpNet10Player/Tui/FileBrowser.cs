using SidFpNet10Player.Text;

namespace SidFpNet10Player.Tui;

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
            "↑/↓ select  Enter open/load  Backspace parent  M manual path  Esc cancel",
            "↑/↓ Enter open/load  Bksp parent  M manual  Esc cancel",
            PickDirectory: false,
            AllowClear: false);

        public static BrowseMode Folder(string title, bool allowClear) => new(
            title,
            "Manual folder path",
            allowClear
                ? "↑/↓ select  Enter open/use  Space/S select highlighted  Backspace parent  M manual  C clear  Esc cancel"
                : "↑/↓ select  Enter open/use  Space/S select highlighted  Backspace parent  M manual  Esc cancel",
            allowClear
                ? "↑/↓ Enter open/use  Space/S select  Bksp parent  M manual  C clear  Esc cancel"
                : "↑/↓ Enter open/use  Space/S select  Bksp parent  M manual  Esc cancel",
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

    private const int FirstEntryRow = 4;

    // One enumeration that matches .sid in any case. The old pair of "*.sid" and
    // "*.SID" calls missed "Tune.Sid" on case-sensitive file systems, and on Windows
    // simply listed every file twice. The other options keep what the plain
    // overload does: hidden files listed, unreadable folders reported.
    internal static readonly EnumerationOptions SidFiles = new()
    {
        MatchCasing = MatchCasing.CaseInsensitive,
        MatchType = MatchType.Win32,
        AttributesToSkip = 0,
        IgnoreInaccessible = false,
        RecurseSubdirectories = false,
    };

    public static string? BrowseForSid(string startDirectory) =>
        Browse(startDirectory, BrowseMode.Sid());

    /// <returns>The chosen folder, an empty string when the user cleared it, or null when cancelled.</returns>
    public static string? BrowseForDirectory(string startDirectory, string title = "Folder selector", bool allowClear = false) =>
        Browse(startDirectory, BrowseMode.Folder(title, allowClear));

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

    private static string? Browse(string startDirectory, BrowseMode mode)
    {
        string current = NormalizeStartDirectory(startDirectory);
        // Listed once per folder, not once per key: re-reading and re-sorting on
        // every arrow press was slow on large HVSC folders and network drives.
        List<Entry> entries = BuildEntries(current, mode);
        int selected = 0;
        int scroll = 0;
        bool clear = true;
        ResizeTracker resize = ResizeTracker.Start();

        void Navigate(string directory)
        {
            // A typed "C:\C64\C64Music\" kept its separator, and its [..] entry
            // then pointed at the folder itself. Roots keep theirs.
            current = Path.TrimEndingDirectorySeparator(directory);
            entries = BuildEntries(current, mode);
            selected = 0;
            scroll = 0;
            clear = true;
        }

        while (true)
        {
            // Never more rows than fit below the header: a floor above that put the
            // highlight off screen on a short window, where Enter then acted on an
            // entry nobody could see.
            int pageRows = Math.Max(1, Console.WindowHeight - FirstEntryRow - 1);
            selected = Math.Clamp(selected, 0, entries.Count - 1);
            if (selected < scroll) scroll = selected;
            if (selected >= scroll + pageRows) scroll = selected - pageRows + 1;

            if (resize.Changed())
                clear = true;
            if (clear)
            {
                Console.Clear();
                clear = false;
            }

            Draw(mode, current, entries, selected, scroll, pageRows);

            ConsoleKey key = Console.ReadKey(intercept: true).Key;
            switch (key)
            {
                case ConsoleKey.UpArrow: selected--; continue;
                case ConsoleKey.DownArrow: selected++; continue;
                case ConsoleKey.PageUp: selected -= pageRows; continue;
                case ConsoleKey.PageDown: selected += pageRows; continue;
                case ConsoleKey.Home: selected = 0; continue;
                case ConsoleKey.End: selected = entries.Count - 1; continue;
            }

            BrowseAction action = Activate(key, entries[selected], mode, current);
            switch (action.Kind)
            {
                case ActionKind.Return:
                    return action.Path;

                case ActionKind.Navigate:
                    Navigate(action.Path!);
                    break;

                case ActionKind.Prompt:
                    BrowseAction typed = PromptForPath(current, mode);
                    if (typed.Kind == ActionKind.Return)
                        return typed.Path;
                    if (typed.Kind == ActionKind.Navigate)
                        Navigate(typed.Path!);
                    clear = true;
                    break;
            }
        }
    }

    private static void Draw(BrowseMode mode, string current, List<Entry> entries, int selected, int scroll, int pageRows)
    {
        Screen.WriteAt(0, mode.Title, ConsoleColor.Cyan);
        // Through WriteAt like every other row: the folder name comes from the file
        // system, and on Linux it can contain control characters that would
        // otherwise reach the terminal, or be long enough to wrap and push the
        // list out of line with the selection.
        Screen.WriteAt(1, current, ConsoleColor.Gray);
        Screen.WriteAt(2, Console.WindowWidth > mode.LongHelp.Length ? mode.LongHelp : mode.ShortHelp, ConsoleTheme.Dim);
        Screen.WriteAt(3, string.Empty, ConsoleColor.Gray);

        int row = FirstEntryRow;
        int maxWidth = Math.Max(10, Console.WindowWidth - 1);
        foreach (Entry entry in entries.Skip(scroll).Take(pageRows))
        {
            bool isSelected = row - FirstEntryRow + scroll == selected;
            string line = $"{Prefix(entry.Kind),-5} {entry.Text}";
            if (TextColumns.Width(line) > maxWidth)
                line = TextColumns.Clip(line, maxWidth - 1) + "…";

            // Every row on a bar, black or the white highlight, as the picker has
            // always drawn it; on a light terminal theme the bar is what keeps the
            // yellow and gray entries readable.
            Screen.WriteAt(row++, line,
                isSelected ? ConsoleColor.Black : Colour(entry.Kind),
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

    internal static List<Entry> BuildEntries(string current, BrowseMode mode)
    {
        var entries = new List<Entry>();
        if (mode.PickDirectory)
            entries.Add(new Entry(EntryKind.UseCurrent, $"use this folder: {current}", current));

        entries.Add(new Entry(EntryKind.Manual, mode.PickDirectory ? "type/paste full folder path..." : "type/paste full SID path...", current));

        if (mode.AllowClear)
            entries.Add(new Entry(EntryKind.Clear, "clear configured folder", string.Empty));

        DirectoryInfo? parent = System.IO.Directory.GetParent(current);
        if (parent is not null)
            entries.Add(new Entry(EntryKind.Parent, parent.FullName, parent.FullName));

        if (OperatingSystem.IsWindows())
        {
            foreach (string drive in System.IO.Directory.GetLogicalDrives().OrderBy(d => d, StringComparer.OrdinalIgnoreCase))
            {
                if (!string.Equals(Path.GetPathRoot(current), drive, StringComparison.OrdinalIgnoreCase))
                    entries.Add(new Entry(EntryKind.Directory, drive, drive));
            }
        }

        try
        {
            entries.AddRange(
                System.IO.Directory.EnumerateDirectories(current)
                    .OrderBy(Path.GetFileName, StringComparer.OrdinalIgnoreCase)
                    .Select(path => new Entry(EntryKind.Directory, Path.GetFileName(path) ?? path, path)));

            if (!mode.PickDirectory)
            {
                entries.AddRange(
                    System.IO.Directory.EnumerateFiles(current, "*.sid", SidFiles)
                        .OrderBy(Path.GetFileName, StringComparer.OrdinalIgnoreCase)
                        .Select(path => new Entry(EntryKind.Sid, Path.GetFileName(path) ?? path, path)));
            }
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
        Console.Clear();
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
