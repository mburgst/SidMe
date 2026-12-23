using SidMe.App;
using SidMe.Hvsc;
using Avalonia.Threading;

namespace SidMe.Gui;

/// <summary>A folder or a tune in the library.</summary>
internal sealed class LibraryEntry(string name, string path, bool isFolder, string detail = "") : ViewModel
{
    private bool _isCurrent;

    public string Name => name;
    public string Path => path;
    public bool IsFolder => isFolder;
    public string Detail => detail;
    public bool HasDetail => detail.Length > 0;

    /// <summary>The tune that is loaded.</summary>
    public bool IsCurrent { get => _isCurrent; set => Set(ref _isCurrent, value); }
}

/// <summary>The left side of the window: a folder's tunes, and the search over HVSC.</summary>
internal sealed class LibraryViewModel(PlayerViewModel player) : ViewModel
{
    private const int MaxHits = 500;

    private string _folder = "", _filter = "", _query = "", _hits = "";
    private IReadOnlyList<LibraryEntry> _all = [], _entries = [], _found = [];
    private string? _playing;
    private int _search;

    public string Folder { get => _folder; private set => Set(ref _folder, value); }
    public IReadOnlyList<LibraryEntry> Entries { get => _entries; private set => Set(ref _entries, value); }
    public IReadOnlyList<LibraryEntry> Found { get => _found; private set => Set(ref _found, value); }
    public string Hits { get => _hits; private set => Set(ref _hits, value); }

    /// <summary>Every word typed must occur in a name.</summary>
    public string Filter
    {
        get => _filter;
        set { if (Set(ref _filter, value)) ApplyFilter(); }
    }

    public string Query
    {
        get => _query;
        set { if (Set(ref _query, value)) _ = SearchAsync(); }
    }

    public void Open(string folder)
    {
        try
        {
            var found = new List<LibraryEntry>();
            foreach (DirectoryInfo item in new DirectoryInfo(folder).EnumerateDirectories())
            {
                if ((item.Attributes & (FileAttributes.Hidden | FileAttributes.System)) == 0)
                    found.Add(new LibraryEntry(item.Name, item.FullName, isFolder: true));
            }
            found.Sort((a, b) => string.Compare(a.Name, b.Name, StringComparison.OrdinalIgnoreCase));

            var tunes = Directory.EnumerateFiles(folder, "*.sid", Paths.SidFiles)
                .Select(file => new LibraryEntry(Path.GetFileName(file), file, isFolder: false))
                .OrderBy(entry => entry.Name, StringComparer.OrdinalIgnoreCase);
            _all = [.. found, .. tunes];
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            player.Run(() => throw new InvalidOperationException($"Cannot open {folder}: {ex.Message}", ex));
            return;
        }

        Folder = folder;
        if (Filter.Length > 0)
            Filter = "";
        else
            ApplyFilter();
        Mark();
    }

    /// <summary>The tunes dropped together, in place of a folder's. Up leads to the playing tune's folder.</summary>
    public void ShowPlaylist(IReadOnlyList<string> files)
    {
        _all = [.. files.Select(file => new LibraryEntry(Path.GetFileName(file), file, isFolder: false))];
        Folder = PlaylistName;
        if (Filter.Length > 0)
            Filter = "";
        else
            ApplyFilter();
        Mark();
    }

    private const string PlaylistName = "Playlist";

    private IReadOnlyList<LibraryEntry> _favourites = [], _recent = [];
    private int _listsVersion = -1;

    public IReadOnlyList<LibraryEntry> Favourites { get => _favourites; private set => Set(ref _favourites, value); }
    public IReadOnlyList<LibraryEntry> Recent { get => _recent; private set => Set(ref _recent, value); }

    public void RefreshLists()
    {
        UserLibrary library = player.Session.Library;
        if (_listsVersion == library.Version)
            return;
        _listsVersion = library.Version;
        Favourites = Entries(library.Favourites);
        Recent = Entries(library.Recent);
        Mark();

        static IReadOnlyList<LibraryEntry> Entries(IReadOnlyList<LibraryTune> tunes) =>
            [.. tunes.Select(tune => new LibraryEntry(tune.Title.Length > 0 ? tune.Title : Path.GetFileName(tune.Path), tune.Path, isFolder: false, tune.Author))];
    }

    public void Up()
    {
        if (Folder == PlaylistName)
        {
            Open(player.Session.SidBrowserStart);
            return;
        }

        if (Path.GetDirectoryName(Path.TrimEndingDirectorySeparator(Folder)) is { Length: > 0 } parent)
            Open(parent);
    }

    /// <summary>Opens a folder, plays a tune.</summary>
    public void Activate(LibraryEntry entry)
    {
        if (entry.IsFolder)
            Open(entry.Path);
        else if (!File.Exists(entry.Path))
            player.Run(() => $"There is no file {entry.Path}.");
        else if (Favourites.Contains(entry))
            player.PlayFromList([.. Favourites.Select(tune => tune.Path)], entry.Path);
        else
            player.Play(entry.Path);
    }

    public void MarkPlaying(string? file)
    {
        if (_playing == file)
            return;
        _playing = file;
        Mark();
    }

    public void HvscRootChanged() => _ = SearchAsync();

    private void Mark()
    {
        foreach (LibraryEntry entry in _all.Concat(Found).Concat(Favourites).Concat(Recent))
            entry.IsCurrent = !entry.IsFolder && string.Equals(entry.Path, _playing, StringComparison.OrdinalIgnoreCase);
    }

    private void ApplyFilter()
    {
        string[] words = Filter.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        Entries = words.Length == 0
            ? _all
            : [.. _all.Where(entry => words.All(word => entry.Name.Contains(word, StringComparison.OrdinalIgnoreCase)))];
    }

    private async Task SearchAsync()
    {
        int search = ++_search;
        string query = Query.Trim();
        if (query.Length == 0)
        {
            Found = [];
            Hits = "";
            return;
        }

        if (player.Session.Search is not HvscSearch hvsc)
        {
            Found = [];
            Hits = "Set the HVSC folder first.";
            return;
        }

        try
        {
            (List<FoundTune> shown, int total) = await Task.Run(() => hvsc.Find(query, MaxHits));
            if (search != _search)
                return;

            Found = [.. shown.Select(tune =>
            {
                int slash = tune.Path.LastIndexOf('/');
                string folder = tune.Path[..Math.Max(slash, 0)].TrimStart('/');
                return new LibraryEntry(tune.Title.Length > 0 ? tune.Title : tune.Path[(slash + 1)..], player.Session.HvscFilePath(tune.Path), isFolder: false,
                    tune.Credits.Length > 0 ? tune.Credits : folder);
            })];
            Hits = (total > shown.Count ? $"{shown.Count} of {total:N0} tunes" : $"{total:N0} {(total == 1 ? "tune" : "tunes")}")
                + (hvsc.IsComplete ? "" : $", {hvsc.Note}");
            Mark();

            // The first search of a collection answers from the names; ask again
            // while the titles are being read, and once more when they are there.
            if (!hvsc.IsComplete && !hvsc.Failed)
                DispatcherTimer.RunOnce(() => { if (search == _search) _ = SearchAsync(); }, TimeSpan.FromSeconds(1));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            if (search == _search)
                Hits = ex.Message;
        }
    }
}
