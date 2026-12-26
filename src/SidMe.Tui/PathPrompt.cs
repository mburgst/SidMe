using System.Text;
using SidMe.Text;

namespace SidMe.Tui;

/// <summary>The line on which a path is typed or pasted, for the file browser.</summary>
internal static class PathPrompt
{
    /// <summary>Asks for a path and decides what it means; says why when it means nothing.</summary>
    public static FileBrowser.BrowseAction Ask(string currentDirectory, FileBrowser.BrowseMode mode)
    {
        string? path = ReadPath(currentDirectory, mode.ManualTitle);
        if (string.IsNullOrWhiteSpace(path))
            return new(FileBrowser.ActionKind.Stay);

        (FileBrowser.BrowseAction action, string? notice) = Typed(path, mode);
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
    internal static (FileBrowser.BrowseAction Action, string? Notice) Typed(string path, FileBrowser.BrowseMode mode)
    {
        if (mode.Accepts(path))
            return (new(FileBrowser.ActionKind.Return, path), null);

        if (!mode.PickDirectory && Directory.Exists(path))
            return (new(FileBrowser.ActionKind.Navigate, path), null);

        string problem = mode.PickDirectory && File.Exists(path) ? "That is a file, not a folder" : "Not found";
        return (new(FileBrowser.ActionKind.Stay), $"{problem}: {path}");
    }

    private static void ShowNotice(string message)
    {
        ConsoleTheme.WriteError(Screen.ClipToWidth(SidCharset.ForDisplay(message)));
        Console.WriteLine("Press any key.");
        Console.ReadKey(intercept: true);
    }

    private static string? ReadPath(string currentDirectory, string title)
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
            if (!File.Exists(literal) && !Directory.Exists(literal)
                && ShellUnquote(raw.Trim(), OperatingSystem.IsWindows()) is string unquoted)
            {
                string candidate = ResolveTyped(unquoted, currentDirectory);
                if (File.Exists(candidate) || Directory.Exists(candidate))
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
            var unescaped = new StringBuilder(text.Length);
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
