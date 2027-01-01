using SidMe.App;
using SidMe.Hvsc;
using SidMe.Text;
using Avalonia.Threading;

namespace SidMe.Gui;

/// <summary>A folder or a tune in the library.</summary>
internal sealed class LibraryEntry(string name, string path, bool isFolder, string detail = "") : ViewModel
{
    private bool _isCurrent, _verified;
    private string _detail = detail, _facts = "";
    private TuneDetails? _details;

    public string Name => name;
    public string Path => path;
    public bool IsFolder => isFolder;
    public string Detail => _detail;
    /// <summary>A tune keeps the row before its details are read: rows growing later pushed the chosen one out of view.</summary>
    public bool HasDetail => !isFolder || _detail.Length > 0;

    /// <summary>At the right: the song's length, how many songs, and whether STIL knows it.</summary>
    public string Facts { get => _facts; private set => Set(ref _facts, value); }

    public void Verify(string facts)
    {
        _verified = true;
        Facts = facts;
    }

    public void ForgetVerification() => _verified = false;

    public void SetDetails(TuneDetails details)
    {
        _details = details;
        if (Set(ref _detail, details.Credits(name), nameof(Detail)))
            Raise(nameof(HasDetail));
        // A late folder batch may arrive after playback has already moved
        // on. Keep the facts verified while this row was current.
        if (!_verified)
            Facts = details.Facts;
    }

    // The title can be hidden when it resembles the file name.
    public bool Matches(WordFilter filter) => _details is null ? filter.Matches(Name, Detail)
        : filter.MatchesFields(Name, _details.Title, _details.Author, _details.Released);

    /// <summary>The tune that is loaded.</summary>
    public bool IsCurrent { get => _isCurrent; set => Set(ref _isCurrent, value); }
}

/// <summary>The left side of the window: a folder's tunes, and the search over HVSC.</summary>
internal sealed class LibraryViewModel(PlayerViewModel player) : ViewModel
{
    private const int MaxHits = 500;

    private string _folder = "", _pathText = "", _filter = "", _query = "", _hits = "";
    private IReadOnlyList<LibraryEntry> _all = [], _entries = [], _found = [];
    private IReadOnlyList<string>? _playlist;
    private string? _playing;
    private HvscTuneMetadata? _playingMetadata;
    private string? _playingFacts;
    private int _search;
    private HvscSearch? _activeSearch;
    private long _nextCheck;
    private bool _isHvsc;
    private CancellationTokenSource? _details;

    public string Folder { get => _folder; private set => Set(ref _folder, value); }

    private LibraryEntry? _selected;

    /// <summary>The entry chosen in the folder list, which scrolls to it.</summary>
    public LibraryEntry? Selected { get => _selected; set => Set(ref _selected, value); }

    private BrowseViews Views => player.Session.Views;

    /// <summary>The folder as shown and typed over: a path, or a place in HVSC.</summary>
    public string PathText { get => _pathText; set => Set(ref _pathText, value); }

    /// <summary>Which of the two views the list shows; one of the two buttons sets it.</summary>
    public bool IsHvsc { get => _isHvsc; private set { if (Set(ref _isHvsc, value)) { Raise(nameof(IsFiles)); Raise(nameof(ShowsHvscState)); } } }
    public bool IsFiles => !IsHvsc;

    private string _hvscState = "";
    private bool _isDownloading;
    private int _hvscGeneration;

    /// <summary>The collection's release, or how far its download has got.</summary>
    public string HvscState { get => _hvscState; private set => Set(ref _hvscState, value); }
    public bool IsDownloading { get => _isDownloading; private set { if (Set(ref _isDownloading, value)) Raise(nameof(ShowsHvscState)); } }
    public bool ShowsHvscState => IsHvsc || IsDownloading;

    public void WatchHvsc()
    {
        HvscDownload download = player.Session.HvscDownload;
        bool ended = IsDownloading && !download.Running;
        IsDownloading = download.Running;
        if (download.Note is string note)
            HvscState = note;
        else if (ended)
            ReadHvscState();

        if (_hvscGeneration != player.Session.HvscGeneration)
        {
            _hvscGeneration = player.Session.HvscGeneration;
            HvscRootChanged();
        }
    }

    private void ReadHvscState() =>
        HvscState = Views.Root is string root && HvscRelease.Installed(root) is int release ? $"HVSC release {release}" : "HVSC";

    /// <summary>Changes the view. False when no collection is set, for the window to ask for one.</summary>
    public bool Show(bool hvsc)
    {
        if (Views.Switch(hvsc) is not string folder)
            return false;
        Open(folder);
        return true;
    }

    /// <summary>A click has flipped its own button; this puts both back in step with the view.</summary>
    public void ViewShown()
    {
        Raise(nameof(IsHvsc));
        Raise(nameof(IsFiles));
    }

    /// <summary>Goes to a typed folder, or plays a typed file.</summary>
    public void OpenTyped() => player.Run(() =>
    {
        string path = Views.Resolve(PathText, Directory.Exists(Folder) ? Folder : Views.Start());
        if (Directory.Exists(path))
        {
            Open(path);
            return null;
        }
        if (File.Exists(path))
            return player.Session.LoadTune(path);
        throw new InvalidOperationException($"There is no folder {path}.");
    });
    public IReadOnlyList<LibraryEntry> Entries { get => _entries; private set => Set(ref _entries, value); }
    public IReadOnlyList<LibraryEntry> Found { get => _found; private set => Set(ref _found, value); }
    public string Hits { get => _hits; private set => Set(ref _hits, value); }

    /// <summary>Every word typed must occur in a name, title, author or year.</summary>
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
        folder = Path.TrimEndingDirectorySeparator(folder);
        string before = Folder;
        LibraryEntry? kept = Selected;
        IReadOnlyList<LibraryEntry> tunes;
        try
        {
            FolderListing listing = FolderListing.Read(folder);
            tunes = [.. listing.Tunes.Select(tune => new LibraryEntry(tune.Name, tune.Path, isFolder: false))];
            _all = [.. listing.Folders.Select(item => new LibraryEntry(item.Name, item.Path, isFolder: true)), .. tunes];
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            player.Run(() => throw new InvalidOperationException($"Cannot open {folder}: {ex.Message}", ex));
            return;
        }

        Views.Opened(folder);
        _playlist = null;
        ShowEntries(folder, Views.Name(folder));
        // Coming up, on the folder left; opening the same one again, where it was;
        // else on the tune that is loaded.
        Selected = EntryAt(before) ?? (before == folder && kept is not null ? EntryAt(kept.Path) : null) ?? _all.FirstOrDefault(entry => entry.IsCurrent);
        _ = ReadDetailsAsync(tunes);
    }

    private LibraryEntry? EntryAt(string path) =>
        _all.FirstOrDefault(entry => Paths.SameFile(Path.TrimEndingDirectorySeparator(entry.Path), path));

    /// <summary>Goes to the folder of a tune and chooses it there.</summary>
    public void ShowInFolder(string file)
    {
        if (Paths.DirectoryOf(file) is not string folder)
            return;
        Open(folder);
        Selected = EntryAt(file) ?? Selected;
    }

    private void ShowEntries(string folder, string name)
    {
        _details?.Cancel();
        if (Views.IsHvsc && !IsHvsc && !IsDownloading)
            ReadHvscState();
        IsHvsc = Views.IsHvsc;
        Folder = folder;
        PathText = name;
        if (Filter.Length > 0)
            Filter = "";
        else
            ApplyFilter();
        Mark();
    }

    /// <summary>Titles, authors and HVSC's facts follow the names: the list does not wait for a slow disk.</summary>
    private async Task ReadDetailsAsync(IReadOnlyList<LibraryEntry> tunes)
    {
        using var cancel = _details = new CancellationTokenSource();
        try
        {
            var displayed = _all;
            CancellationToken token = cancel.Token;
            string[] files = [.. tunes.Select(tune => tune.Path)];
            bool wholeFolder = Folder != PlaylistName;
            string? root = player.Session.Config.HvscRootFolder;
            string? current = player.Session.CurrentFile;
            await Task.Run(() =>
            {
                int next = 0;
                foreach (IReadOnlyList<TuneDetails> batch in FolderDetails.Read(files, root, token, current, wholeFolder))
                {
                    int first = next;
                    next += batch.Count;
                    Dispatcher.UIThread.Post(() =>
                    {
                        if (token.IsCancellationRequested || _all != displayed)
                            return;
                        for (int i = 0; i < batch.Count; i++)
                            tunes[first + i].SetDetails(batch[i]);
                        // A filter entered while reading must see the final batch too.
                        if (first + batch.Count == tunes.Count && Filter.Length > 0)
                            ApplyFilter();
                    });
                }
            }, token);
        }
        catch (OperationCanceledException)
        {
        }
        finally
        {
            if (_details == cancel)
                _details = null;
        }
    }

    /// <summary>The tunes dropped together, in place of a folder's. Up leads to the playing tune's folder.</summary>
    public void ShowPlaylist(IReadOnlyList<string> files)
    {
        _playlist = files;
        _all = [.. files.Select(file => new LibraryEntry(Path.GetFileName(file), file, isFolder: false))];
        ShowEntries(PlaylistName, PlaylistName);
        _ = ReadDetailsAsync(_all);
    }

    // The queue can merge alternate spellings when a drive returns. Trim
    // just those rows. A different list chosen in another tab must not take
    // over the folder view, and the current filter and selection survive.
    private void RefreshPlaylist(IReadOnlyList<string> files)
    {
        if (_playlist is null || ReferenceEquals(_playlist, files))
            return;
        _playlist = files;
        if (files.Count == 0 || files.Count >= _all.Count)
            return;

        LibraryEntry[]? kept = MergedPlaylist(_all, files);
        if (kept is null)
            return;
        LibraryEntry? selected = Selected;
        _details?.Cancel();
        _all = kept;
        ApplyFilter();
        if (selected is not null && Selected is null)
            Selected = Entries.FirstOrDefault(entry => Paths.SameFile(entry.Path, selected.Path));
        _ = ReadDetailsAsync(kept);
    }

    // The remaining rows must be an exact subsequence. Check only the
    // omitted names in a second pass, sharing case checks across the batch.
    internal static LibraryEntry[]? MergedPlaylist(IReadOnlyList<LibraryEntry> rows, IReadOnlyList<string> files)
    {
        if (files.Count > rows.Count)
            return null;
        var kept = new LibraryEntry[files.Count];
        var omitted = new List<string>(rows.Count - files.Count);
        int next = 0;
        foreach (LibraryEntry entry in rows)
        {
            if (next < files.Count && files[next] == entry.Path)
                kept[next++] = entry;
            else
                omitted.Add(entry.Path);
        }
        if (next != files.Count)
            return null;
        // A single missing row needs no name table. SameFile checks
        // just its spelling directly in the directory buffer.
        if (omitted.Count == 1)
        {
            foreach (string file in files)
                if (Paths.SameFile(file, omitted[0]))
                    return kept;
            return null;
        }
        var unmatched = new HashSet<string>(omitted, Paths.ScannedFileNames(omitted));
        unmatched.ExceptWith(files);
        return unmatched.Count == 0 ? kept : null;
    }

    private const string PlaylistName = "Playlist";
    private const string DrivesName = "Drives";

    private IReadOnlyList<LibraryEntry> _favourites = [], _recent = [];
    private IReadOnlyList<LibraryTune> _shownFavourites = [], _shownRecent = [];
    private LibraryEntry? _selectedFavourite, _selectedRecent;
    private int _listsVersion = -1;
    private string? _markedFile;
    private readonly List<LibraryEntry> _possibleAliases = [];

    public IReadOnlyList<LibraryEntry> Favourites { get => _favourites; private set => Set(ref _favourites, value); }
    public IReadOnlyList<LibraryEntry> Recent { get => _recent; private set => Set(ref _recent, value); }
    public LibraryEntry? SelectedFavourite { get => _selectedFavourite; set => Set(ref _selectedFavourite, value); }
    public LibraryEntry? SelectedRecent { get => _selectedRecent; set => Set(ref _selectedRecent, value); }

    public bool RefreshLists(string? file = null)
    {
        var (version, favourites, recent, markedPath) = player.Session.Library.Snapshot(file);
        if (_listsVersion == version)
        {
            MarkSavedRows(file ?? _playing, markedPath);
            return markedPath is not null;
        }
        if (!_shownFavourites.SequenceEqual(favourites))
        {
            string? path = SelectedFavourite?.Path;
            Favourites = Entries(favourites, _shownFavourites, Favourites);
            SelectedFavourite = Find(Favourites, path);
        }
        if (!_shownRecent.SequenceEqual(recent))
        {
            string? path = SelectedRecent?.Path;
            Recent = Entries(recent, _shownRecent, Recent);
            SelectedRecent = Find(Recent, path);
        }
        _shownFavourites = favourites;
        _shownRecent = recent;
        _listsVersion = version;
        MarkSavedRows(file ?? _playing, markedPath, listsChanged: true);
        return markedPath is not null;

        IReadOnlyList<LibraryEntry> Entries(IReadOnlyList<LibraryTune> tunes,
            IReadOnlyList<LibraryTune> before, IReadOnlyList<LibraryEntry> rows)
        {
            // A star edit usually inserts or removes one row. Reuse the
            // unchanged prefix and suffix without indexing the whole list.
            var result = new LibraryEntry[tunes.Count];
            int first = 0, end = tunes.Count, oldEnd = before.Count;
            while (first < end && first < oldEnd && tunes[first] == before[first])
            {
                result[first] = rows[first];
                first++;
            }
            while (end > first && oldEnd > first && tunes[end - 1] == before[oldEnd - 1])
                result[--end] = rows[--oldEnd];

            Dictionary<LibraryTune, LibraryEntry>? moved = null;
            if (first < end && first < oldEnd)
            {
                moved = new(oldEnd - first);
                for (int i = first; i < oldEnd; i++)
                    moved[before[i]] = rows[i];
            }
            for (int i = first; i < end; i++)
            {
                LibraryTune tune = tunes[i];
                result[i] = moved?.GetValueOrDefault(tune)
                    ?? new LibraryEntry(tune.Title.Length > 0 ? tune.Title : Path.GetFileName(tune.Path),
                        tune.Path, isFolder: false, tune.Author);
            }
            return result;
        }

        static LibraryEntry? Find(IReadOnlyList<LibraryEntry> entries, string? path)
        {
            if (path is null)
                return null;
            return entries.FirstOrDefault(entry => entry.Path == path)
                ?? entries.FirstOrDefault(entry => UserLibrary.CouldBeAlias(path, entry.Path)
                    && UserLibrary.MatchesAlias(path, entry.Path));
        }
    }

    // A drive can reconnect without a change to library.json or the tune.
    // On an idle tick only ambiguous rows need another look.
    private void MarkSavedRows(string? file, string? markedPath, bool listsChanged = false)
    {
        if (listsChanged || _markedFile != file)
        {
            _markedFile = file;
            _possibleAliases.Clear();
            MarkList(Favourites);
            MarkList(Recent);
        }
        if (file is not null)
            foreach (LibraryEntry row in _possibleAliases)
                row.IsCurrent = row.Path == markedPath || UserLibrary.MatchesAlias(row.Path, file);

        void MarkList(IReadOnlyList<LibraryEntry> list)
        {
            foreach (LibraryEntry row in list)
            {
                if (file is not null && file != row.Path && UserLibrary.CouldBeAlias(row.Path, file))
                    _possibleAliases.Add(row);
                else
                    row.IsCurrent = row.Path == file;
            }
        }
    }

    public void Up()
    {
        if (Folder == PlaylistName)
        {
            if (player.Session.CurrentFile is string file && Directory.Exists(Paths.DirectoryOf(file)))
                ShowInFolder(file);
            else
                Open(Views.Start());
            return;
        }

        if (Folder == DrivesName)
            return;
        if (Views.Above(Folder) is string parent)
            Open(parent);
        else if (!Views.IsHvsc && OperatingSystem.IsWindows())
            ShowDrives();
    }

    /// <summary>Above a drive's root there are the other drives.</summary>
    private void ShowDrives()
    {
        string before = Folder;
        _all = [.. DriveInfo.GetDrives().Select(drive => new LibraryEntry(drive.Name, drive.Name, isFolder: true))];
        ShowEntries(DrivesName, DrivesName);
        Selected = EntryAt(Path.TrimEndingDirectorySeparator(before));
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
        else if (Recent.Contains(entry))
            player.PlayFromList([], entry.Path);
        else if (Folder == PlaylistName && _all.Contains(entry))
            player.PlayFromList([.. _all.Select(tune => tune.Path)], entry.Path);
        else
            player.Play(entry.Path);
    }

    public void MarkPlaying(string? file)
    {
        PlayerSession session = player.Session;
        RefreshPlaylist(session.Playlist);
        if (_playing == file && ReferenceEquals(_playingMetadata, session.Hvsc))
            return;
        bool sameFile = _playing == file;
        _playing = file;
        _playingMetadata = session.Hvsc;
        string? facts = file is not null && file == session.CurrentFile ? session.PlayingDetails().Facts : null;
        if (sameFile && _playingFacts == facts)
            return;
        _playingFacts = facts;
        LibraryEntry? before = Entries.FirstOrDefault(entry => entry.IsCurrent);
        Mark();
        // The list goes along with the player, unless the user is somewhere else in it.
        if ((Selected is null || Selected == before) && Entries.FirstOrDefault(entry => entry.IsCurrent) is LibraryEntry now)
            Selected = now;
    }

    private void HvscRootChanged()
    {
        _activeSearch = null;
        Found = [];
        Hits = "";
        _ = SearchAsync();
        if (!IsDownloading)
            ReadHvscState();
        // Opening the old collection's folder under the new root would turn
        // the old folder into the remembered Files location.
        if (Folder == PlaylistName)
        {
            _details?.Cancel();
            foreach (LibraryEntry entry in _all)
                if (!entry.IsCurrent)
                    entry.ForgetVerification();
            _ = ReadDetailsAsync(_all);
        }
        else if (IsHvsc)
            Show(hvsc: Views.Root is not null);
        else if (Directory.Exists(Folder))
            Open(Folder);   // its tunes may belong to the collection now, or no longer
    }

    private void Mark()
    {
        foreach (LibraryEntry entry in _all)
        {
            entry.IsCurrent = !entry.IsFolder && _playing is not null && Paths.SameFile(entry.Path, _playing);
            if (entry.IsCurrent && _playingFacts is not null)
                entry.Verify(_playingFacts);
        }
        foreach (LibraryEntry entry in Found)
            entry.IsCurrent = !entry.IsFolder && _playing is not null && Paths.SameFile(entry.Path, _playing);
        if (_markedFile != _playing)
            MarkSavedRows(_playing, null);
    }

    private void ApplyFilter()
    {
        LibraryEntry? selected = Selected;
        var filter = new WordFilter(Filter);
        Entries = filter.IsEmpty
            ? _all
            : [.. _all.Where(entry => entry.Matches(filter))];
        // A new list has let go of the choice.
        Selected = selected is not null && Entries.Contains(selected) ? selected : null;
    }

    private async Task SearchAsync(HvscSearch? refreshing = null)
    {
        int search = ++_search;
        string query = Query.Trim();
        if (query.Length == 0)
        {
            _activeSearch = null;
            Found = [];
            Hits = "";
            return;
        }

        // A timer observes its build. A burst of keystrokes shares the same
        // catalogue check. Recheck after a pause or when starting a new query.
        if (refreshing is null && (_activeSearch is null || Environment.TickCount64 >= _nextCheck))
        {
            _activeSearch = player.Session.Search;
            _nextCheck = Environment.TickCount64 + 1000;
        }
        if ((refreshing ?? _activeSearch) is not HvscSearch hvsc)
        {
            Found = [];
            Hits = "No HVSC yet: the button above asks for it.";
            return;
        }

        try
        {
            var (shown, total, note, refresh, technical) = await Task.Run(() => hvsc.Find(query, MaxHits));
            if (search != _search)
                return;

            Found = [.. shown.Select(tune =>
            {
                int slash = tune.Path.LastIndexOf('/');
                string details = technical && tune.Facts is not null ? tune.Facts.Describe() : tune.Credits;
                if (details.Length == 0 && slash > 0)
                    details = tune.Path.AsSpan(0, slash).TrimStart('/').ToString();
                return new LibraryEntry(tune.Title.Length > 0 ? tune.Title : tune.Path[(slash + 1)..], player.Session.HvscFilePath(tune.Path), isFolder: false,
                    details);
            })];
            Hits = (total > shown.Count ? $"{shown.Count} of {total:N0} tunes" : $"{total:N0} {(total == 1 ? "tune" : "tunes")}")
                + (note.Length == 0 ? "" : $", {note}");
            Mark();

            // The first search of a collection answers from the names; ask again
            // while the titles are being read, and once more when they are there.
            if (refresh)
                DispatcherTimer.RunOnce(() => { if (search == _search) _ = SearchAsync(hvsc); }, TimeSpan.FromSeconds(1));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            if (search == _search)
                Hits = ex.Message;
        }
    }
}
