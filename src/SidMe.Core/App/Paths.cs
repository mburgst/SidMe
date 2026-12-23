namespace SidMe.App;

internal static class Paths
{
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

    /// <summary>
    /// The first candidate that names an existing directory, as given, or the
    /// current directory when none does. Blank candidates are skipped.
    /// </summary>
    public static string FirstExistingDirectory(params string?[] candidates)
    {
        foreach (string? candidate in candidates)
        {
            if (!string.IsNullOrWhiteSpace(candidate) && Directory.Exists(candidate))
                return candidate;
        }

        return Environment.CurrentDirectory;
    }

    /// <summary>The folder a file is in, or null for a blank or rootless path.</summary>
    public static string? DirectoryOf(string? file) =>
        string.IsNullOrWhiteSpace(file) ? null : Path.GetDirectoryName(file);

    /// <summary>
    /// Where <paramref name="path"/> is in <paramref name="paths"/>, -1 when it is
    /// not. An exact match first; then, because macOS and many mounted volumes
    /// ignore letter case, the one entry that differs only in case. A tune opened
    /// as commando.sid on such a volume is listed as Commando.sid, and auto-advance
    /// then thought it had reached the end of the folder. Blank entries are skipped.
    /// </summary>
    public static int IndexOf(IReadOnlyList<string?> paths, string path)
    {
        string full = Path.GetFullPath(path);
        int caseless = -1;
        for (int i = 0; i < paths.Count; i++)
        {
            if (string.IsNullOrEmpty(paths[i]))
                continue;

            string candidate = Path.GetFullPath(paths[i]!);
            if (string.Equals(candidate, full, StringComparison.Ordinal))
                return i;
            if (caseless < 0 && string.Equals(candidate, full, StringComparison.OrdinalIgnoreCase))
                caseless = i;
        }

        return caseless;
    }
}
