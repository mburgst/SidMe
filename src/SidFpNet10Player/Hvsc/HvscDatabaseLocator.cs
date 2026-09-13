namespace SidFpNet10Player.Hvsc;

public static class HvscDatabaseLocator
{
    public static string? FindSonglengthsDatabase(string? sidFilePath, string? hvscRootFolder) =>
        FindDatabaseFile(sidFilePath, hvscRootFolder, "Songlengths.md5");

    public static string? FindStilDatabase(string? sidFilePath, string? hvscRootFolder) =>
        FindDatabaseFile(sidFilePath, hvscRootFolder, "STIL.txt");

    public static string? FindHvscRelativePath(string sidFilePath, string? hvscRootFolder)
    {
        if (string.IsNullOrWhiteSpace(sidFilePath) || !File.Exists(sidFilePath))
            return null;

        string fullSidPath = Path.GetFullPath(sidFilePath);

        string? configuredRoot = NormalizeExistingDirectory(hvscRootFolder);
        if (configuredRoot is not null && IsBelowDirectory(fullSidPath, configuredRoot))
            return ToHvscRelativePath(configuredRoot, fullSidPath);

        DirectoryInfo? current = Directory.GetParent(fullSidPath);

        while (current is not null)
        {
            string documentsDir = Path.Combine(current.FullName, "DOCUMENTS");
            if (Directory.Exists(documentsDir))
                return ToHvscRelativePath(current.FullName, fullSidPath);

            if (string.Equals(current.Name, "C64Music", StringComparison.OrdinalIgnoreCase))
                return ToHvscRelativePath(current.FullName, fullSidPath);

            current = current.Parent;
        }

        return null;
    }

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

    private static string? FindDatabaseFile(string? sidFilePath, string? hvscRootFolder, string fileName)
    {
        foreach (string candidate in EnumerateHvscRootCandidates(hvscRootFolder, fileName))
        {
            if (File.Exists(candidate))
                return Path.GetFullPath(candidate);
        }

        // The tune's own tree comes before the copies next to the executable. With
        // the configured root cleared, which the UI offers, a stale database beside
        // the exe used to win over the DOCUMENTS folder of the collection actually
        // being browsed. STIL matches by path and songlengths by MD5, so the symptom
        // was missing entries rather than an error.
        if (!string.IsNullOrWhiteSpace(sidFilePath) && File.Exists(sidFilePath))
        {
            foreach (string candidate in EnumerateHvscRelativeCandidates(Path.GetFullPath(sidFilePath), fileName))
            {
                if (File.Exists(candidate))
                    return Path.GetFullPath(candidate);
            }
        }

        foreach (string candidate in EnumerateLocalDatabaseCandidates(fileName))
        {
            if (File.Exists(candidate))
                return Path.GetFullPath(candidate);
        }

        return null;
    }

    private static IEnumerable<string> EnumerateHvscRootCandidates(string? hvscRootFolder, string fileName)
    {
        string? root = NormalizeExistingDirectory(hvscRootFolder);
        if (root is null)
            yield break;

        yield return Path.Combine(root, "DOCUMENTS", fileName);
        yield return Path.Combine(root, "documents", fileName);
        yield return Path.Combine(root, fileName);
    }

    private static IEnumerable<string> EnumerateLocalDatabaseCandidates(string fileName)
    {
        string baseDir = AppContext.BaseDirectory;

        yield return Path.Combine(baseDir, "databases", fileName);
        yield return Path.Combine(baseDir, "documents", fileName);
        yield return Path.Combine(baseDir, "DOCUMENTS", fileName);
        yield return Path.Combine(baseDir, "hvsc", "DOCUMENTS", fileName);
        yield return Path.Combine(baseDir, fileName);
    }

    private static IEnumerable<string> EnumerateHvscRelativeCandidates(string sidFilePath, string fileName)
    {
        DirectoryInfo? current = Directory.GetParent(sidFilePath);

        while (current is not null)
        {
            string documentsDir = Path.Combine(current.FullName, "DOCUMENTS");
            yield return Path.Combine(documentsDir, fileName);

            // Stop where FindHvscRelativePath stops, so the path used to key STIL
            // lookups and the database the lookup runs against come from the same
            // collection root. The two walks used to disagree.
            if (Directory.Exists(documentsDir))
                yield break;

            if (string.Equals(current.Name, "C64Music", StringComparison.OrdinalIgnoreCase))
                yield break;

            current = current.Parent;
        }
    }

    private static bool IsBelowDirectory(string fullPath, string root)
    {
        string normalizedRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
        string normalizedPath = Path.GetFullPath(fullPath);

        string comparisonRoot = normalizedRoot.EndsWith(Path.DirectorySeparatorChar)
            ? normalizedRoot
            : normalizedRoot + Path.DirectorySeparatorChar;

        return normalizedPath.StartsWith(comparisonRoot, OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal)
            || string.Equals(normalizedPath, normalizedRoot, OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);
    }

    private static string ToHvscRelativePath(string hvscRoot, string sidFilePath)
    {
        string relative = Path.GetRelativePath(hvscRoot, sidFilePath)
            .Replace(Path.DirectorySeparatorChar, '/')
            .Replace(Path.AltDirectorySeparatorChar, '/');

        return relative.StartsWith('/') ? relative : "/" + relative;
    }
}
