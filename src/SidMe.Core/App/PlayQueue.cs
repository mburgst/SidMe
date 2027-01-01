using SidMe.Config;
using SidMe.Hvsc;

namespace SidMe.App;

/// <summary>
/// What plays before and after a tune: its folder, the playlist it is in, or all of
/// HVSC, in the configured play order. It only names files; the session loads them.
/// </summary>
internal sealed class PlayQueue(AppConfiguration config)
{
    /// <summary>A drop of more than this is cut: it is a collection, which the shuffle over HVSC is for.</summary>
    internal const int PlaylistLimit = 10_000;

    private const int HistoryLimit = 100;

    // The tunes loaded, newest last, for PgUp in the shuffle orders and to keep a
    // whole-collection shuffle from repeating itself soon.
    private readonly List<string> _history = [];
    private readonly Dictionary<string, int> _positions = new(StringComparer.OrdinalIgnoreCase);
    // Only keys with multiple spellings need more than a dictionary lookup.
    // The positions dictionary always gives the first entry in list order.
    private Dictionary<int, List<int>>? _spellings;
    private IReadOnlyList<string> _playlist = [];
    private HashSet<int>? _redundant;
    private (string Loaded, string Entry)? _alternateAnchor;

    // The rest of the folder's shuffled round, and the folder it is of.
    private List<string> _round = [];
    // Until the first draw, remember manual starts without enumerating
    // a potentially slow folder every time the user opens a tune.
    private readonly HashSet<string> _manual = new(Paths.FileNames);
    // Only failed draws with competing playlist spellings matter when a
    // reconnect leaves the other spelling in the unplayed part of the round.
    private HashSet<string>? _missed;
    private string? _lastDraw;
    private string? _roundFolder;

    /// <summary>The shuffle's dice; a seeded one in the checks.</summary>
    internal Random Dice { get; set; } = Random.Shared;

    /// <summary>
    /// The tunes dropped together, in order; empty while the folder is what plays.
    /// The play orders treat it as they do a folder. Loading any other tune ends it.
    /// </summary>
    public IReadOnlyList<string> Playlist
    {
        get
        {
            CompactPlaylist();
            return _playlist;
        }
    }

    public void SetPlaylist(IReadOnlyList<string> files)
    {
        // Choosing another favourite from the same list consumes a draw
        // in the existing round. Reordering the list starts a new round.
        CompactPlaylist();
        if (SamePlaylist(files))
            return;
        // A manual pick normalises the whole list. If the only change
        // was a reconnected alias, keep the current shuffled round.
        if (config.PlayOrder == PlayOrders.ShuffleFolder && _spellings is not null &&
            files.Count > 0 && files.Count < _playlist.Count)
        {
            string[] distinct = [.. Paths.UniqueFiles(_playlist)];
            if (distinct.SequenceEqual(files, Paths.ScannedFileNames(distinct)))
            {
                RetainPlaylist(distinct);
                return;
            }
        }
        _alternateAnchor = null;
        IndexPlaylist(files);
        ResetRound();
    }

    // A draw can pass many unusable files. Keep the original indices
    // while drawing and rebuild once when a new snapshot is needed.
    private void CompactPlaylist()
    {
        if (_redundant is not { } removed)
            return;
        var kept = new string[_playlist.Count - removed.Count];
        int next = 0;
        for (int i = 0; i < _playlist.Count; i++)
            if (!removed.Contains(i))
                kept[next++] = _playlist[i];
        RetainPlaylist(kept);
    }

    private void RetainPlaylist(string[] kept)
    {
        if (_round.Count > 0)
        {
            var remaining = kept.ToHashSet(StringComparer.Ordinal);
            if (_missed is { Count: > 0 })
            {
                var retained = new HashSet<string>(_missed.Where(remaining.Contains), Paths.ScannedFileNames(_missed));
                for (int i = 0; i < _round.Count; i++)
                {
                    if (!remaining.Contains(_round[i]) && retained.TryGetValue(_round[i], out string? first))
                    {
                        _round[i] = first;
                        _missed.Remove(first);
                        retained.Remove(first);
                    }
                }
            }
            _round.RemoveAll(file => !remaining.Contains(file));
        }
        IndexPlaylist(kept);
    }

    private void IndexPlaylist(IReadOnlyList<string> files)
    {
        _playlist = files;
        _redundant = null;
        _positions.Clear();
        _spellings = null;
        for (int i = 0; i < files.Count; i++)
        {
            string full = Path.GetFullPath(files[i]);
            if (!_positions.TryAdd(full, i))
            {
                int first = _positions[full];
                _spellings ??= [];
                if (!_spellings.TryGetValue(first, out var group))
                    _spellings[first] = group = [first];
                group.Add(i);
            }
        }
    }

    // At drop time an offline file and its alternate spelling cannot be
    // distinguished from two different files. Check only the requested
    // name, including when a third spelling is opened before the first step.
    private int ResolveSpelling(string file, List<int> group)
    {
        int first = -1;
        // A single pair needs only the streaming directory comparison.
        var scan = group.Count > 2 ? new Paths.NameScan([file]) : null;
        foreach (int index in group)
        {
            if (_redundant?.Contains(index) == true || !Paths.SameFile(Path.GetFullPath(_playlist[index]), file, scan))
                continue;
            if (first < 0)
                first = index;
            else
                (_redundant ??= []).Add(index);
        }
        return first;
    }

    // A traversal may still be reading the old, immutable list. Even after
    // a merge, only offer the spelling retained in the current playlist.
    private bool Retained(string file)
    {
        int index = PlaylistIndex(file);
        return index >= 0 && _playlist[index] == file;
    }

    private bool SamePlaylist(IReadOnlyList<string> files)
    {
        if (_playlist.Count != files.Count)
            return false;
        Paths.NameScan? scan = null;
        bool compared = false;
        for (int i = 0; i < files.Count; i++)
        {
            if (_playlist[i] == files[i])
                continue;
            if (compared)
                scan ??= new Paths.NameScan(_playlist.Where((path, j) => path != files[j]).Select(Path.GetFullPath));
            if (!Paths.SameFile(Path.GetFullPath(_playlist[i]), Path.GetFullPath(files[i]), scan))
                return false;
            compared = true;
        }
        return true;
    }

    private void ResetRound()
    {
        _round.Clear();
        _manual.Clear();
        _missed = null;
        _lastDraw = null;
        _roundFolder = null;
    }

    /// <summary>Notes a tune that has been loaded.</summary>
    public void Loaded(string file, bool goingBack = false, bool deferHistory = false)
    {
        file = Path.GetFullPath(file);
        _alternateAnchor = null;
        int index = PlaylistIndex(file);
        if (index >= 0)
        {
            // Remember the verified position if the file disappears while
            // playing. A later load always checks identity afresh.
            if (_playlist[index] != file)
                _alternateAnchor = (file, _playlist[index]);
            CompactPlaylist();
        }
        else if (_playlist.Count > 0)
            SetPlaylist([]);

        // A manual selection counts as a draw too. Check the last draw first so
        // normal playback still takes constant time to advance through the round.
        if (_lastDraw != file)
        {
            if (config.PlayOrder != PlayOrders.ShuffleFolder || !InRound(file))
                ResetRound();
            if (config.PlayOrder == PlayOrders.ShuffleFolder)
            {
                _roundFolder = Path.GetDirectoryName(file);
                if (_round.Count == 0)
                    _manual.Add(_alternateAnchor?.Entry ?? file);
                else
                    _round.RemoveAll(candidate => Paths.SameFile(candidate, file));
            }
        }
        _lastDraw = null;
        _missed?.Remove(_alternateAnchor?.Entry ?? file);

        if (deferHistory)
            HistoryPending = true;
        else
            Heard(file, goingBack);
    }

    // Automatic selections count towards the shuffled draw on load, but
    // only belong in the listener's history once live or PCM playback starts.
    public bool HistoryPending { get; private set; }

    public void Heard(string file, bool goingBack = false)
    {
        file = Path.GetFullPath(file);
        if (goingBack && !HistoryPending)
            _history.RemoveAt(_history.Count - 1);
        HistoryPending = false;
        if (_history.Count > 0 && Paths.SameFile(_history[^1], file))
            return;
        _history.Add(file);
        if (_history.Count > HistoryLimit)
            _history.RemoveAt(0);
    }

    /// <summary>
    /// Take the preceding tune. Keep the current one until a load succeeds,
    /// so a missing file cannot cost another step back through the history.
    /// </summary>
    public IEnumerable<string?> Previous(string? current)
    {
        // A failed live start or an engine rejection after unloading the
        // old file leaves the newest heard tune available. Decide once
        // for the whole walk, including its eventual commit in Heard.
        if (current is null)
            HistoryPending = true;
        int fromEnd = HistoryPending ? 1 : 2;
        while (_history.Count >= fromEnd)
        {
            string previous = _history[^fromEnd];
            _history.RemoveAt(_history.Count - fromEnd);
            yield return current is not null && Paths.SameFile(previous, current) ? null : previous;
        }
    }

    /// <summary>
    /// The next (+1) or previous (-1) file beside <paramref name="anchor"/>, wrapping
    /// at either end; null when there is no other.
    /// </summary>
    public string? Beside(string anchor, int delta)
    {
        var (files, index, present) = Neighbours(anchor);
        // A file that has gone from the folder sits between its old neighbours:
        // index is where it would sort, so +1 goes to index and -1 to the one before.
        int target = present ? index + delta : (delta > 0 ? index : index - 1);
        for (int i = 0; i < files.Count; i++, target += delta)
        {
            int position = (target % files.Count + files.Count) % files.Count;
            if (present && position == index)
                return null;
            string candidate = files[position];
            if (_spellings is null || !ReferenceEquals(_playlist, files) || Retained(candidate))
                return candidate;
        }
        return null;
    }

    /// <summary>
    /// The candidates for the next file, in the play order, for auto-advance and PgDn.
    /// Only a looped folder ends with <paramref name="current"/> itself. The folder
    /// orders go on from its place in the folder, or from where it would sort when it
    /// has been deleted or renamed meanwhile.
    /// </summary>
    public IEnumerable<string> After(string current) => CandidatesAfter(current).OfType<string>();

    // A null step still consumed a catalogue lookup. Expose it to the session
    // so that even a largely offline collection yields between batches.
    internal IEnumerable<string?> CandidatesAfter(string current) => config.PlayOrder switch
    {
        PlayOrders.ShuffleFolder => ShuffledFolder(current),
        PlayOrders.ShuffleHvsc => ShuffledCollection(current),
        _ => InFolder(current, loop: config.PlayOrder == PlayOrders.FolderLoop),
    };

    private IEnumerable<string?> InFolder(string current, bool loop)
    {
        var (files, index, present) = Neighbours(current);
        IEnumerable<string> rest = files.Skip(present ? index + 1 : index);

        // The tune itself last, so a folder of one loops as well.
        if (loop)
            rest = rest.Concat(files.Take(present ? index + 1 : index));
        return _spellings is not null && ReferenceEquals(_playlist, files)
            ? rest.Select(file => Retained(file) ? file : null) : rest;
    }

    // A playlist has one round wherever its files are.
    private bool InRound(string file) => _playlist.Count > 0 ||
        (_roundFolder is not null && Path.GetDirectoryName(Path.GetFullPath(file)) is string folder && Paths.SameFile(_roundFolder, folder));

    private IEnumerable<string?> ShuffledFolder(string current)
    {
        HashSet<string>? attempted = null;
        bool fullRound = false;
        if (!InRound(current))
            ResetRound();
        while (true)
        {
            if (_round.Count == 0)
            {
                if (fullRound)
                    yield break;
                var (files, self, present) = Neighbours(current);
                _round = new List<string>(files);
                _missed = null;
                _roundFolder = Path.GetDirectoryName(Path.GetFullPath(current));
                if (present)
                    _round.RemoveAt(self);
                // A failed load may bring us into the next round. Try
                // any previously heard neighbours then, but no file twice.
                // A new scan for each draw, never retained across folder
                // edits. One manual selection cannot cause repeated scans.
                var manual = _manual.Count > 1 ? new HashSet<string>(_manual, Paths.ScannedFileNames(_manual)) : _manual;
                fullRound = manual.Count == 0 || _round.RemoveAll(manual.Contains) == 0;
                _manual.Clear();
                if (attempted is not null)
                    _round.RemoveAll(attempted.Contains);
                if (_round.Count == 0)
                    continue;
            }

            // One Fisher-Yates step per draw, releasing the entry just heard.
            int index = Dice.Next(_round.Count);
            string next = _round[index];
            _round[index] = _round[^1];
            _round.RemoveAt(_round.Count - 1);
            if (_spellings is not null)
            {
                int position = PlaylistIndex(next);
                if (position < 0 || (_playlist[position] != next &&
                    (_missed?.Remove(_playlist[position]) != true || attempted?.Contains(_playlist[position]) == true)))
                {
                    yield return null;
                    continue;
                }
                next = _playlist[position];
            }
            _lastDraw = next;
            yield return next;
            // Only reached when the caller needs another candidate.
            (attempted ??= new(Paths.FileNames)).Add(next);
            MissedDraw();
        }
    }

    // At a batch boundary a manual pick may replace the iterator before
    // its next MoveNext. Remember that last failure while both names exist.
    public void MissedDraw()
    {
        if (_lastDraw is not string next)
            return;
        _lastDraw = null;
        if (_spellings is not null && _positions.TryGetValue(Path.GetFullPath(next), out int group) &&
            _spellings.ContainsKey(group))
            (_missed ??= new(StringComparer.Ordinal)).Add(next);
    }

    internal sealed class CatalogueReadException(IOException error) : IOException(error.Message, error);

    private IEnumerable<string?> ShuffledCollection(string current)
    {
        // A metadata-only database beside the player cannot supply files.
        if (HvscDatabaseLocator.NormalizeExistingDirectory(config.HvscRootFolder) is not string root
            || HvscCollection.ConfiguredDatabases(root).SongLengthsPath is not string songLengths)
            yield break;
        HvscPathList list;
        try { list = HvscDatabaseIndex.CurrentPaths(songLengths); }
        catch (IOException error) { throw new CatalogueReadException(error); }
        if (list.Count == 0)
            yield break;

        current = Path.GetFullPath(current);
        // A sparse Fisher-Yates shuffle: a normal lookup visits one or two
        // tunes without copying the entire catalogue. Never probe an index
        // twice, even if all the files are missing or in the history.
        var moved = new Dictionary<int, int>();
        var seen = new HashSet<string>(Paths.FileNames);
        List<(int Rank, string File)>? recent = null;
        for (int left = list.Count; left > 0; left--)
        {
            int draw = Dice.Next(left);
            int index = moved.GetValueOrDefault(draw, draw);
            moved[draw] = moved.GetValueOrDefault(left - 1, left - 1);
            moved.Remove(left - 1);
            string file = HvscCollection.FilePath(root, list[index]);
            if (Paths.SameFile(current, file) || !File.Exists(file) || !seen.Add(file))
            {
                yield return null;
                continue;
            }
            int rank = _history.FindLastIndex(item => Paths.SameFile(item, file));
            if (rank < 0)
                yield return file;
            else
            {
                (recent ??= []).Add((rank, file));
                yield return null;
            }
        }

        // A small collection can fit entirely in the history. Let the
        // oldest tune play again without consuming the user's PgUp history.
        if (recent is not null)
            foreach (var item in recent.OrderBy(item => item.Rank))
                yield return item.File;
    }

    private int PlaylistIndex(string file)
    {
        if (_positions.Count == 0)
            return -1;
        string full = Path.GetFullPath(file);
        if (!_positions.TryGetValue(full, out int index))
            return -1;
        if (_spellings is not null && _spellings.TryGetValue(index, out var group))
            return ResolveSpelling(full, group);
        return Paths.SameFile(Path.GetFullPath(_playlist[index]), full) ? index : -1;
    }

    /// <summary>
    /// Where <paramref name="file"/> is in the listing, or, when it is not there any
    /// more (deleted or renamed while it played), where it would sort, with
    /// Present false.
    /// </summary>
    private (IReadOnlyList<string> Files, int Index, bool Present) Neighbours(string file)
    {
        CompactPlaylist();
        if (_alternateAnchor is { } anchor && anchor.Loaded == Path.GetFullPath(file))
            file = anchor.Entry;
        int index = PlaylistIndex(file);
        if (index >= 0)
            return (Playlist, index, true);

        IReadOnlyList<string> files = FolderListing.TunesBeside(file);
        index = Paths.IndexOf(files, file);
        if (index >= 0)
            return (files, index, true);

        string name = Path.GetFileName(file);
        return (files, files.Count(f => StringComparer.OrdinalIgnoreCase.Compare(Path.GetFileName(f), name) < 0), false);
    }

    /// <summary>The tunes among files and folders dropped together, folders with all their subfolders.</summary>
    public static List<string> Collect(IEnumerable<string> paths)
    {
        var files = paths.SelectMany(path => Directory.Exists(path) ? TunesBelow(path) : [path])
            .Where(file => file.EndsWith(".sid", StringComparison.OrdinalIgnoreCase));
        return [.. Paths.UniqueFiles(files, PlaylistLimit)];
    }

    private static IEnumerable<string> TunesBelow(string folder)
    {
        var options = new EnumerationOptions
        {
            MatchCasing = MatchCasing.CaseInsensitive,
            AttributesToSkip = FileAttributes.ReparsePoint,
            IgnoreInaccessible = true,
            RecurseSubdirectories = true,
        };
        return Directory.EnumerateFiles(folder, "*.sid", options).Take(PlaylistLimit)
            .OrderBy(Path.GetDirectoryName, StringComparer.OrdinalIgnoreCase)
            .ThenBy(Path.GetFileName, StringComparer.OrdinalIgnoreCase);
    }
}
