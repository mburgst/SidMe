using SidFpNet10Player.Text;

namespace SidFpNet10Player.Tui;

public static class FileBrowser
{
    private sealed record Entry(
        string Text,
        string Path,
        bool IsDirectory,
        bool IsParent,
        bool IsManual,
        bool IsSelectCurrent,
        bool IsClear);

    public static string? BrowseForSid(string startDirectory)
    {
        string current = NormalizeStartDirectory(startDirectory);
        int selected = 0;
        int scroll = 0;

        while (true)
        {
            List<Entry> entries = BuildSidEntries(current);
            if (entries.Count == 0)
                entries.Add(new Entry("<empty>", current, true, false, false, false, false));

            selected = Math.Clamp(selected, 0, entries.Count - 1);
            int maxRows = Math.Max(8, Console.WindowHeight - 8);
            if (selected < scroll) scroll = selected;
            if (selected >= scroll + maxRows) scroll = selected - maxRows + 1;

            Console.Clear();
            ConsoleTheme.WriteHeader("SID file browser");
            Console.WriteLine(current);
            ConsoleTheme.WriteDim("↑/↓ select  Enter open/load  Backspace parent  M manual path  Esc cancel");
            Console.WriteLine();

            DrawEntries(entries, selected, scroll, maxRows);

            ConsoleKeyInfo key = Console.ReadKey(intercept: true);
            switch (key.Key)
            {
                case ConsoleKey.UpArrow:
                    selected = Math.Max(0, selected - 1);
                    break;

                case ConsoleKey.DownArrow:
                    selected = Math.Min(entries.Count - 1, selected + 1);
                    break;

                case ConsoleKey.PageUp:
                    selected = Math.Max(0, selected - maxRows);
                    break;

                case ConsoleKey.PageDown:
                    selected = Math.Min(entries.Count - 1, selected + maxRows);
                    break;

                case ConsoleKey.Home:
                    selected = 0;
                    break;

                case ConsoleKey.End:
                    selected = entries.Count - 1;
                    break;

                case ConsoleKey.Backspace:
                    current = Directory.GetParent(current)?.FullName ?? current;
                    selected = 0;
                    scroll = 0;
                    break;

                case ConsoleKey.M:
                    string? manual = PromptManualPath(current, expectDirectory: false);
                    if (!string.IsNullOrWhiteSpace(manual) && File.Exists(manual))
                        return manual;
                    break;

                case ConsoleKey.Enter:
                    Entry chosen = entries[selected];
                    if (chosen.IsManual)
                    {
                        string? path = PromptManualPath(current, expectDirectory: false);
                        if (!string.IsNullOrWhiteSpace(path) && File.Exists(path))
                            return path;
                    }
                    else if (chosen.IsDirectory || chosen.IsParent)
                    {
                        current = chosen.Path;
                        selected = 0;
                        scroll = 0;
                    }
                    else
                    {
                        return chosen.Path;
                    }
                    break;

                case ConsoleKey.Escape:
                    return null;
            }
        }
    }

    public static string? BrowseForDirectory(string startDirectory, string title = "Folder selector", bool allowClear = false)
    {
        string current = NormalizeStartDirectory(startDirectory);
        int selected = 0;
        int scroll = 0;

        while (true)
        {
            List<Entry> entries = BuildDirectoryEntries(current, allowClear);
            if (entries.Count == 0)
                entries.Add(new Entry("<empty>", current, true, false, false, false, false));

            selected = Math.Clamp(selected, 0, entries.Count - 1);
            int maxRows = Math.Max(8, Console.WindowHeight - 8);
            if (selected < scroll) scroll = selected;
            if (selected >= scroll + maxRows) scroll = selected - maxRows + 1;

            Console.Clear();
            ConsoleTheme.WriteHeader(title);
            Console.WriteLine(current);
            ConsoleTheme.WriteDim(allowClear
                ? "↑/↓ select  Enter open/use  Space/S select highlighted  Backspace parent  M manual  C clear  Esc cancel"
                : "↑/↓ select  Enter open/use  Space/S select highlighted  Backspace parent  M manual  Esc cancel");
            Console.WriteLine();

            DrawEntries(entries, selected, scroll, maxRows);

            ConsoleKeyInfo key = Console.ReadKey(intercept: true);
            switch (key.Key)
            {
                case ConsoleKey.UpArrow:
                    selected = Math.Max(0, selected - 1);
                    break;

                case ConsoleKey.DownArrow:
                    selected = Math.Min(entries.Count - 1, selected + 1);
                    break;

                case ConsoleKey.PageUp:
                    selected = Math.Max(0, selected - maxRows);
                    break;

                case ConsoleKey.PageDown:
                    selected = Math.Min(entries.Count - 1, selected + maxRows);
                    break;

                case ConsoleKey.Home:
                    selected = 0;
                    break;

                case ConsoleKey.End:
                    selected = entries.Count - 1;
                    break;

                case ConsoleKey.Backspace:
                    current = Directory.GetParent(current)?.FullName ?? current;
                    selected = 0;
                    scroll = 0;
                    break;

                case ConsoleKey.C when allowClear:
                    return string.Empty;

                case ConsoleKey.M:
                    string? manual = PromptManualPath(current, expectDirectory: true);
                    if (!string.IsNullOrWhiteSpace(manual) && Directory.Exists(manual))
                        return manual;
                    break;

                case ConsoleKey.Spacebar:
                case ConsoleKey.S:
                    Entry selectedEntry = entries[selected];
                    if (selectedEntry.IsClear)
                        return string.Empty;
                    if (selectedEntry.IsManual)
                    {
                        string? path = PromptManualPath(current, expectDirectory: true);
                        if (!string.IsNullOrWhiteSpace(path) && Directory.Exists(path))
                            return path;
                    }
                    else if (selectedEntry.IsSelectCurrent || selectedEntry.IsDirectory || selectedEntry.IsParent)
                    {
                        return selectedEntry.Path;
                    }
                    break;

                case ConsoleKey.Enter:
                    Entry chosen = entries[selected];
                    if (chosen.IsClear)
                    {
                        return string.Empty;
                    }
                    else if (chosen.IsSelectCurrent)
                    {
                        return current;
                    }
                    else if (chosen.IsManual)
                    {
                        string? path = PromptManualPath(current, expectDirectory: true);
                        if (!string.IsNullOrWhiteSpace(path) && Directory.Exists(path))
                            return path;
                    }
                    else if (chosen.IsDirectory || chosen.IsParent)
                    {
                        current = chosen.Path;
                        selected = 0;
                        scroll = 0;
                    }
                    break;

                case ConsoleKey.Escape:
                    return null;
            }
        }
    }

    private static string NormalizeStartDirectory(string startDirectory)
    {
        if (Directory.Exists(startDirectory))
            return Path.GetFullPath(startDirectory);

        return Environment.CurrentDirectory;
    }

    private static List<Entry> BuildSidEntries(string current)
    {
        var entries = new List<Entry>
        {
            new("type/paste full SID path...", current, false, false, true, false, false)
        };

        AddParentAndDrives(entries, current);

        try
        {
            entries.AddRange(
                Directory.EnumerateDirectories(current)
                    .OrderBy(Path.GetFileName, StringComparer.OrdinalIgnoreCase)
                    .Select(path => new Entry(Path.GetFileName(path) ?? path, path, true, false, false, false, false)));

            entries.AddRange(
                Directory.EnumerateFiles(current, "*.sid")
                    .Concat(Directory.EnumerateFiles(current, "*.SID"))
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .OrderBy(Path.GetFileName, StringComparer.OrdinalIgnoreCase)
                    .Select(path => new Entry(Path.GetFileName(path) ?? path, path, false, false, false, false, false)));
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException)
        {
            entries.Add(new Entry($"<cannot read directory: {ex.Message}>", current, true, false, false, false, false));
        }

        return entries;
    }

    private static List<Entry> BuildDirectoryEntries(string current, bool allowClear)
    {
        var entries = new List<Entry>
        {
            new($"use this folder: {current}", current, true, false, false, true, false),
            new("type/paste full folder path...", current, false, false, true, false, false)
        };

        if (allowClear)
            entries.Add(new Entry("clear configured folder", string.Empty, false, false, false, false, true));

        AddParentAndDrives(entries, current);

        try
        {
            entries.AddRange(
                Directory.EnumerateDirectories(current)
                    .OrderBy(Path.GetFileName, StringComparer.OrdinalIgnoreCase)
                    .Select(path => new Entry(Path.GetFileName(path) ?? path, path, true, false, false, false, false)));
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException)
        {
            entries.Add(new Entry($"<cannot read directory: {ex.Message}>", current, true, false, false, false, false));
        }

        return entries;
    }

    private static void AddParentAndDrives(List<Entry> entries, string current)
    {
        DirectoryInfo? parent = Directory.GetParent(current);
        if (parent is not null)
            entries.Add(new Entry(parent.FullName, parent.FullName, true, true, false, false, false));

        if (OperatingSystem.IsWindows())
        {
            foreach (string drive in Directory.GetLogicalDrives().OrderBy(d => d, StringComparer.OrdinalIgnoreCase))
            {
                if (string.Equals(Path.GetPathRoot(current), drive, StringComparison.OrdinalIgnoreCase))
                    continue;

                entries.Add(new Entry(drive, drive, true, false, false, false, false));
            }
        }
    }

    private static void DrawEntries(List<Entry> entries, int selected, int scroll, int maxRows)
    {
        foreach ((Entry entry, int absoluteIndex) in entries.Skip(scroll).Take(maxRows).Select((entry, i) => (entry, i + scroll)))
        {
            bool isSelected = absoluteIndex == selected;
            Console.ForegroundColor = isSelected
                ? ConsoleColor.Black
                : entry.IsClear
                    ? ConsoleColor.Red
                    : entry.IsSelectCurrent
                        ? ConsoleColor.Green
                        : entry.IsDirectory
                            ? ConsoleColor.Yellow
                            : ConsoleColor.Gray;
            Console.BackgroundColor = isSelected ? ConsoleColor.White : ConsoleColor.Black;

            string prefix = entry.IsClear
                ? "[C]"
                : entry.IsSelectCurrent
                    ? "[OK]"
                    : entry.IsManual
                        ? "[M]"
                        : entry.IsParent
                            ? "[..]"
                            : entry.IsDirectory
                                ? "[D]"
                                : "[SID]";

            // Clip rather than let a long path wrap: a wrapped line pushes the
            // header off the top and the list stops lining up with the cursor.
            string line = SidCharset.ForDisplay($"{prefix,-5} {entry.Text}");
            int maxWidth = Math.Max(10, Console.WindowWidth - 1);
            if (line.Length > maxWidth)
                line = line[..(maxWidth - 1)] + "…";

            Console.WriteLine(line);
            Console.ResetColor();
        }
    }

    private static string? PromptManualPath(string currentDirectory, bool expectDirectory)
    {
        Console.Clear();
        ConsoleTheme.WriteHeader(expectDirectory ? "Manual folder path" : "Manual SID path");
        Console.WriteLine("Enter a full path or a path relative to:");
        Console.WriteLine(currentDirectory);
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

        string path = raw.Trim().Trim('"');
        try
        {
            if (!Path.IsPathRooted(path))
                path = Path.Combine(currentDirectory, path);

            return Path.GetFullPath(path);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            // A malformed path threw out of the browser entirely. Treat it as a
            // cancelled entry so the user stays where they were.
            ConsoleTheme.WriteError($"That is not a usable path: {ex.Message}");
            Console.WriteLine("Press any key.");
            Console.ReadKey(intercept: true);
            return null;
        }
    }
}
