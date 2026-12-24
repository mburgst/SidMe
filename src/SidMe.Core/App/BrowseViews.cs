using SidMe.Config;
using SidMe.Hvsc;

namespace SidMe.App;

/// <summary>
/// The two views of the file browser: any folder of the computer, and the HVSC
/// collection from its root down. Each keeps its own place, so switching over and
/// back loses nothing. What is shown about a tune depends on where its folder
/// lies, not on the view.
/// </summary>
internal sealed class BrowseViews(PlayerSession session)
{
    private AppConfiguration Config => session.Config;

    /// <summary>The configured collection's folder, null while there is none.</summary>
    public string? Root => HvscDatabaseLocator.NormalizeExistingDirectory(Config.HvscRootFolder);

    public bool IsHvsc => Config.BrowseHvsc && Root is not null;

    /// <summary>Where the browser opens: at the tune loaded when the view can show it, else where the view was last.</summary>
    public string Start()
    {
        string? tune = Paths.DirectoryOf(session.CurrentFile);
        return tune is not null && Directory.Exists(tune) && Shows(tune) ? tune : Last();
    }

    /// <summary>Changes the view and returns its folder, or null when there is no collection to change to.</summary>
    public string? Switch(bool hvsc)
    {
        if (hvsc && Root is null)
            return null;
        Config.BrowseHvsc = hvsc;
        session.BrowserMoved();
        return Last();
    }

    /// <summary>Notes the folder being shown. One outside the collection belongs to the other view, which it changes to.</summary>
    public void Opened(string folder)
    {
        if (IsHvsc && !Shows(folder))
            Config.BrowseHvsc = false;
        if (IsHvsc)
            Config.HvscFolder = folder;
        else
            Config.FilesFolder = folder;
        session.BrowserMoved();
    }

    /// <summary>The folder above, null at the top of the view.</summary>
    public string? Above(string folder) =>
        IsHvsc && IsRoot(folder) ? null : Directory.GetParent(Path.TrimEndingDirectorySeparator(folder))?.FullName;

    public bool IsRoot(string folder) =>
        Root is string root && HvscDatabaseLocator.IsBelowDirectory(folder, root) && HvscDatabaseLocator.IsBelowDirectory(root, folder);

    /// <summary>The folder as the view names it: its path, or its place in the collection, "/MUSICIANS/H/Hubbard_Rob".</summary>
    public string Name(string folder) =>
        !IsHvsc || Root is not string root ? folder
        : IsRoot(folder) ? "/"
        : HvscDatabaseLocator.ToHvscRelativePath(root, folder);

    /// <summary>What a typed path means: in the collection's view, one from its root too.</summary>
    public string Resolve(string typed, string current)
    {
        string path = typed.Trim().Trim('"');
        if (IsHvsc && Root is string root && path.StartsWith('/') )
        {
            string inside = Path.Combine(root, path.TrimStart('/').Replace('/', Path.DirectorySeparatorChar));
            if (Directory.Exists(inside) || File.Exists(inside))
                return Path.GetFullPath(inside);
        }
        if (path.StartsWith('~'))
            path = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile) + path[1..];
        return Path.GetFullPath(path, current);
    }

    private bool Shows(string folder) => !IsHvsc || HvscDatabaseLocator.IsBelowDirectory(folder, Root!);

    private string Last() => IsHvsc
        ? new[] { Config.HvscFolder, Paths.DirectoryOf(session.CurrentFile) }
            .FirstOrDefault(folder => folder is not null && Directory.Exists(folder) && Shows(folder)) ?? Root!
        : Paths.FirstExistingDirectory(Config.FilesFolder, session.SidBrowserStart);
}
