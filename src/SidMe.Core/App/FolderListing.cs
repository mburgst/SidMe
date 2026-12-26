namespace SidMe.App;

/// <summary>
/// The folders and the .sid files in a folder, each by name, as both browsers list
/// them and as the tunes follow one another. Hidden and system folders are left out.
/// </summary>
internal sealed record FolderListing(IReadOnlyList<FolderListing.Item> Folders, IReadOnlyList<FolderListing.Item> Tunes)
{
    internal readonly record struct Item(string Name, string Path);

    private static readonly EnumerationOptions Everything = new() { AttributesToSkip = 0, IgnoreInaccessible = false };

    /// <summary>
    /// Reads the folder in one pass: a second one doubles the wait on a network share.
    /// Throws when it cannot be read.
    /// </summary>
    public static FolderListing Read(string folder)
    {
        var folders = new List<Item>();
        var tunes = new List<Item>();
        foreach (FileSystemInfo item in new DirectoryInfo(folder).EnumerateFileSystemInfos("*", Everything))
        {
            // A link to a folder is a DirectoryInfo too.
            if (item is DirectoryInfo)
            {
                if ((item.Attributes & (FileAttributes.Hidden | FileAttributes.System)) == 0)
                    folders.Add(new Item(item.Name, item.FullName));
            }
            else if (item.Name.EndsWith(".sid", StringComparison.OrdinalIgnoreCase))
            {
                tunes.Add(new Item(item.Name, item.FullName));
            }
        }
        return new FolderListing(ByName(folders), ByName(tunes));
    }

    /// <summary>The paths of the tunes in the file's folder; none when that is gone or cannot be read.</summary>
    public static IReadOnlyList<string> TunesBeside(string file) => TunesIn(Path.Combine(file, ".."));

    /// <inheritdoc cref="TunesBeside"/>
    public static IReadOnlyList<string> TunesIn(string folder)
    {
        try
        {
            folder = Path.GetFullPath(folder);
            return Directory.Exists(folder) ? [.. Read(folder).Tunes.Select(tune => tune.Path)] : [];
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return [];
        }
    }

    private static List<Item> ByName(List<Item> items) => [.. items.OrderBy(item => item.Name, StringComparer.OrdinalIgnoreCase)];
}
