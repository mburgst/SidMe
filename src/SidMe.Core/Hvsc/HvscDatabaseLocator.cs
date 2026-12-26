namespace SidMe.Hvsc;

/// <summary>
/// Where a tune sits in an HVSC collection, and which databases describe it.
/// </summary>
/// <param name="Root">The collection folder the tune belongs to, or null when it belongs to none.</param>
/// <param name="RelativePath">The tune's HVSC path, "/MUSICIANS/H/Hubbard_Rob/Commando.sid", or null without a root.</param>
/// <param name="SongLengthsPath">The Songlengths.md5 to look the tune up in, or null when there is none.</param>
/// <param name="StilPath">The STIL.txt to look the tune up in, or null when there is none.</param>
public sealed record HvscCollection(string? Root, string? RelativePath, string? SongLengthsPath, string? StilPath)
{
    public static HvscCollection None { get; } = new(null, null, null, null);

    /// <summary>
    /// The databases of the configured root, or beside the executable: what a
    /// tune under that root, or one with no collection of its own, is looked up in.
    /// </summary>
    public static (string? SongLengthsPath, string? StilPath) ConfiguredDatabases(string? configuredRoot)
    {
        string? configured = HvscDatabaseLocator.NormalizeExistingDirectory(configuredRoot);
        return (FindDatabase(configured, configured, "Songlengths.md5"), FindDatabase(configured, configured, "STIL.txt"));
    }

    /// <summary>The file for an HVSC path such as /MUSICIANS/H/Hubbard_Rob/Commando.sid in a collection.</summary>
    internal static string FilePath(string? root, string hvscPath) =>
        Path.Combine(root ?? string.Empty, hvscPath.TrimStart('/').Replace('/', Path.DirectorySeparatorChar));

    /// <summary>
    /// Resolves the tune's collection once, and derives the STIL key and both
    /// database paths from that one root.
    /// </summary>
    /// <remarks>
    /// The key and the databases used to be found by separate searches, and they
    /// disagreed in two real cases. With the configured root set to the folder
    /// above C64Music, the key came out as "/C64Music/MUSICIANS/..." while the
    /// database came from C64Music/DOCUMENTS, so no STIL entry ever matched. With
    /// a tune from a second collection, the key came from that collection but the
    /// databases from the configured one. Now one root is chosen, in this order:
    /// <list type="number">
    /// <item>the configured root, when it is a collection and holds the tune;</item>
    /// <item>the nearest collection above the tune;</item>
    /// <item>the configured root, when it holds the tune;</item>
    /// <item>the nearest folder named C64Music above the tune.</item>
    /// </list>
    /// A tune in none of these has no HVSC path, and only the databases of the
    /// configured root or beside the executable can still match it, by MD5.
    /// </remarks>
    public static HvscCollection Resolve(string sidFilePath, string? configuredRoot)
    {
        string? configured = HvscDatabaseLocator.NormalizeExistingDirectory(configuredRoot);

        // A tune whose file has gone (a moved file, an unplugged stick) still has
        // the configured databases; saying "not found" there blamed the root.
        if (string.IsNullOrWhiteSpace(sidFilePath) || !File.Exists(sidFilePath))
            return new HvscCollection(null, null, FindDatabase(null, configured, "Songlengths.md5"), FindDatabase(null, configured, "STIL.txt"));

        string fullSidPath = Path.GetFullPath(sidFilePath);
        bool holdsTune = configured is not null && HvscDatabaseLocator.IsBelowDirectory(fullSidPath, configured);

        string? root = holdsTune && HasDatabases(configured!)
            ? configured
            : FindAbove(fullSidPath, HasDatabases)
              ?? (holdsTune ? configured : null)
              ?? FindAbove(fullSidPath, IsNamedC64Music);

        return new HvscCollection(
            root,
            root is null ? null : HvscDatabaseLocator.ToHvscRelativePath(root, fullSidPath),
            FindDatabase(root, configured, "Songlengths.md5"),
            FindDatabase(root, configured, "STIL.txt"));
    }

    /// <summary>
    /// A collection is a folder whose DOCUMENTS folder holds one of the databases.
    /// A DOCUMENTS folder alone is not enough: a Windows, macOS or WSL user profile
    /// has a Documents folder, and on a case-insensitive file system that made the
    /// whole home folder a collection, so every STIL key came out as
    /// "/Music/HVSC/MUSICIANS/..." and nothing matched.
    /// </summary>
    private static bool HasDatabases(string directory) =>
        InCollection(directory, "STIL.txt").Concat(InCollection(directory, "Songlengths.md5"))
            .Where(path => !string.Equals(Path.GetDirectoryName(path), directory, StringComparison.Ordinal))
            .Any(File.Exists);

    /// <summary>Whether a folder is a collection itself: it holds the databases, or has HVSC's name for its folder.</summary>
    internal static bool IsCollection(string directory) => HasDatabases(directory) || IsNamedC64Music(directory);

    /// <summary>
    /// The way HVSC ships its music folder. Only a last resort, for a collection
    /// whose databases live beside the executable rather than in DOCUMENTS.
    /// </summary>
    private static bool IsNamedC64Music(string directory) =>
        string.Equals(Path.GetFileName(Path.TrimEndingDirectorySeparator(directory)), "C64Music", StringComparison.OrdinalIgnoreCase);

    /// <summary>The nearest folder above the tune that satisfies <paramref name="test"/>.</summary>
    private static string? FindAbove(string fullSidPath, Func<string, bool> test)
    {
        for (DirectoryInfo? current = Directory.GetParent(fullSidPath); current is not null; current = current.Parent)
        {
            if (test(current.FullName))
                return current.FullName;
        }

        return null;
    }

    /// <summary>The tune's own collection first, then the configured root, then the copies beside the executable.</summary>
    private static string? FindDatabase(string? root, string? configured, string fileName)
    {
        IEnumerable<string> candidates = InCollection(root, fileName);
        if (configured is not null && !string.Equals(configured, root, StringComparison.Ordinal))
            candidates = candidates.Concat(InCollection(configured, fileName));
        candidates = candidates.Concat(BesideExecutable(fileName));

        foreach (string candidate in candidates)
        {
            if (File.Exists(candidate))
                return Path.GetFullPath(candidate);
        }

        return null;
    }

    private static IEnumerable<string> InCollection(string? root, string fileName)
    {
        if (root is null)
            yield break;

        yield return Path.Combine(root, "DOCUMENTS", fileName);
        yield return Path.Combine(root, "documents", fileName);
        yield return Path.Combine(root, fileName);
    }

    private static IEnumerable<string> BesideExecutable(string fileName)
    {
        string baseDir = AppContext.BaseDirectory;

        yield return Path.Combine(baseDir, "databases", fileName);
        yield return Path.Combine(baseDir, "documents", fileName);
        yield return Path.Combine(baseDir, "DOCUMENTS", fileName);
        yield return Path.Combine(baseDir, "hvsc", "DOCUMENTS", fileName);
        yield return Path.Combine(baseDir, fileName);
    }
}

public static class HvscDatabaseLocator
{
    public static string? NormalizeExistingDirectory(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
            return null;

        try
        {
            string full = Path.GetFullPath(path.Trim());
            return Directory.Exists(full) ? Path.TrimEndingDirectorySeparator(full) : null;
        }
        catch
        {
            return null;
        }
    }

    internal static bool IsBelowDirectory(string fullPath, string root)
    {
        StringComparison comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        string normalizedRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
        string normalizedPath = Path.GetFullPath(fullPath);

        string comparisonRoot = normalizedRoot.EndsWith(Path.DirectorySeparatorChar)
            ? normalizedRoot
            : normalizedRoot + Path.DirectorySeparatorChar;

        return normalizedPath.StartsWith(comparisonRoot, comparison)
            || string.Equals(normalizedPath, normalizedRoot, comparison);
    }

    internal static string ToHvscRelativePath(string hvscRoot, string sidFilePath)
    {
        string relative = Path.GetRelativePath(hvscRoot, sidFilePath)
            .Replace(Path.DirectorySeparatorChar, '/')
            .Replace(Path.AltDirectorySeparatorChar, '/');

        return relative.StartsWith('/') ? relative : "/" + relative;
    }
}
