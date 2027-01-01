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

    // A fallback catalogue can describe a copied file, but its relative paths
    // are meaningful only in that catalogue. Keep STIL paired with the length
    // database that can prove the identity of a file in its own collection.
    private enum Source { Local, Configured, BesideApp }
    internal bool LocalLengths { get; private init; }
    internal bool LocalStil { get; private init; }
    internal string? StilLengthsPath { get; private init; }

    /// <summary>
    /// The databases of the configured root, or beside the executable: what a
    /// tune under that root, or one with no collection of its own, is looked up in.
    /// </summary>
    public static (string? SongLengthsPath, string? StilPath) ConfiguredDatabases(string? configuredRoot)
    {
        string? configured = HvscDatabaseLocator.NormalizeExistingDirectory(configuredRoot);
        return (FindDatabase(configured, configured, "Songlengths.md5", File.Exists).Path,
            FindDatabase(configured, configured, "STIL.txt", File.Exists).Path);
    }

    internal static bool IsLocalStil(string root, string stil) =>
        InCollection(root, "STIL.txt").Contains(stil, StringComparer.Ordinal);

    // Keep the search on the same origin and precedence as Locate. A local
    // STIL without local lengths names the files in this root directly.
    internal static string? StilCatalogue(string root, string lengths, string stil, Func<string, bool>? exists = null)
    {
        exists ??= File.Exists;
        if (IsLocalStil(root, stil))
            return InCollection(root, "Songlengths.md5").Contains(lengths, StringComparer.Ordinal) ? lengths : null;
        if (BesideExecutable("STIL.txt").Contains(stil, StringComparer.Ordinal))
            return BesideExecutable("Songlengths.md5").FirstOrDefault(exists);
        if (Path.GetDirectoryName(stil) == Path.GetDirectoryName(lengths))
            return lengths;

        string beside = Path.Combine(Path.GetDirectoryName(stil) ?? string.Empty, "Songlengths.md5");
        return exists(beside) ? beside : null;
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
    public static HvscCollection Resolve(string sidFilePath, string? configuredRoot) =>
        Resolve(sidFilePath, HvscDatabaseLocator.NormalizeExistingDirectory(configuredRoot), File.Exists);

    // Let a listing remember exactly which higher-priority locations did
    // not exist. Keep the candidate order identical to the player's.
    internal static HvscCollection Resolve(string sidFilePath, string? configured, Func<string, bool> exists)
    {
        // A tune whose file has gone (a moved file, an unplugged stick) still has
        // the configured databases; saying "not found" there blamed the root.
        if (string.IsNullOrWhiteSpace(sidFilePath) || !File.Exists(sidFilePath))
            return Locate(null, null, configured, exists);

        string fullSidPath = Path.GetFullPath(sidFilePath);
        bool holdsTune = configured is not null && HvscDatabaseLocator.IsBelowDirectory(fullSidPath, configured);

        bool CollectionAt(string folder) => HasDatabases(folder, exists);
        string? root = holdsTune && CollectionAt(configured!)
            ? configured
            : FindAbove(fullSidPath, CollectionAt)
              ?? (holdsTune ? configured : null)
              ?? FindAbove(fullSidPath, IsNamedC64Music);

        return Locate(root, root is null ? null : HvscDatabaseLocator.ToHvscRelativePath(root, fullSidPath), configured, exists);
    }

    private static HvscCollection Locate(string? root, string? relative, string? configured, Func<string, bool> exists)
    {
        var lengths = FindDatabase(root, configured, "Songlengths.md5", exists);
        var stil = FindDatabase(root, configured, "STIL.txt", exists);
        return new HvscCollection(root, relative, lengths.Path, stil.Path)
        {
            LocalLengths = lengths.Origin == Source.Local,
            LocalStil = stil.Origin == Source.Local,
            StilLengthsPath = stil.Path is null ? null : stil.Origin == lengths.Origin ? lengths.Path : stil.Origin switch
            {
                Source.Configured => InCollection(configured, "Songlengths.md5").FirstOrDefault(exists),
                Source.BesideApp => BesideExecutable("Songlengths.md5").FirstOrDefault(exists),
                _ => null
            }
        };
    }

    /// <summary>
    /// A collection is a folder whose DOCUMENTS folder holds one of the databases.
    /// A DOCUMENTS folder alone is not enough: a Windows, macOS or WSL user profile
    /// has a Documents folder, and on a case-insensitive file system that made the
    /// whole home folder a collection, so every STIL key came out as
    /// "/Music/HVSC/MUSICIANS/..." and nothing matched.
    /// </summary>
    private static bool HasDatabases(string directory, Func<string, bool> exists) =>
        InCollection(directory, "STIL.txt").Concat(InCollection(directory, "Songlengths.md5"))
            .Where(path => !string.Equals(Path.GetDirectoryName(path), directory, StringComparison.Ordinal))
            .Any(exists);

    /// <summary>Whether a folder is a collection itself: it holds the databases, or has HVSC's name for its folder.</summary>
    internal static bool IsCollection(string directory) => HasDatabases(directory, File.Exists) || IsNamedC64Music(directory);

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
    private static (string? Path, Source Origin) FindDatabase(string? root, string? configured, string fileName,
        Func<string, bool> exists)
    {
        if (InCollection(root, fileName).FirstOrDefault(exists) is string own)
            return (own, Source.Local);
        if (configured != root && InCollection(configured, fileName).FirstOrDefault(exists) is string other)
            return (other, Source.Configured);
        return (BesideExecutable(fileName).FirstOrDefault(exists), Source.BesideApp);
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
