namespace SidFpNet10Player.App;

internal static class Paths
{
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
}
