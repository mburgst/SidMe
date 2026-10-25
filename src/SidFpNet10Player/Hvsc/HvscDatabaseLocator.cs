namespace SidFpNet10Player.Hvsc;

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
    /// Resolves the tune's collection once, and derives the STIL key and both
    /// database paths from that one root.
    /// </summary>
    /// <remarks>
    /// The key and the databases used to be found by separate searches, and they
    /// disagreed in two real cases. With the configured root set to the folder
    /// above C64Music, the key came out as "/C64Music/MUSICIANS/..." while the
    /// database came from C64Music/DOCUMENTS, so no STIL entry ever matched. With
    /// a tune from a second collection, the key came from that collection but the
    /// databases from the configured one. Now: the configured root is used when
    /// it is itself a collection and holds the tune; otherwise the tune's own
    /// collection, found by walking up from it; otherwise, for a tune in no
    /// collection, nothing gives it an HVSC path, and only the databases of the
    /// configured root or beside the executable can still match it by MD5.
    /// </remarks>
    public static HvscCollection Resolve(string sidFilePath, string? configuredRoot)
    {
        if (string.IsNullOrWhiteSpace(sidFilePath) || !File.Exists(sidFilePath))
            return None;

        string fullSidPath = Path.GetFullPath(sidFilePath);
        string? configured = HvscDatabaseLocator.NormalizeExistingDirectory(configuredRoot);

        string? root = configured is not null && IsCollectionRoot(configured) && HvscDatabaseLocator.IsBelowDirectory(fullSidPath, configured)
            ? configured
            : FindEnclosingCollection(fullSidPath)
              ?? (configured is not null && HvscDatabaseLocator.IsBelowDirectory(fullSidPath, configured) ? configured : null);

        return new HvscCollection(
            root,
            root is null ? null : HvscDatabaseLocator.ToHvscRelativePath(root, fullSidPath),
            FindDatabase(root, configured, "Songlengths.md5"),
            FindDatabase(root, configured, "STIL.txt"));
    }

    /// <summary>A folder holding a DOCUMENTS folder, or one named C64Music, the way HVSC ships.</summary>
    private static bool IsCollectionRoot(string directory) =>
        Directory.Exists(Path.Combine(directory, "DOCUMENTS"))
        || string.Equals(Path.GetFileName(Path.TrimEndingDirectorySeparator(directory)), "C64Music", StringComparison.OrdinalIgnoreCase);

    /// <summary>The nearest folder above the tune that is a collection root.</summary>
    private static string? FindEnclosingCollection(string fullSidPath)
    {
        for (DirectoryInfo? current = Directory.GetParent(fullSidPath); current is not null; current = current.Parent)
        {
            if (IsCollectionRoot(current.FullName))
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
