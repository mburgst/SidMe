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

    private const int MaxShuffleDraws = 1000;
    private const int HistoryLimit = 100;

    // The tunes loaded, newest last, for PgUp in the shuffle orders and to keep a
    // whole-collection shuffle from repeating itself soon.
    private readonly List<string> _history = [];

    // The rest of the folder's shuffled round, and the folder it is of.
    private List<string> _round = [];
    private string? _lastDraw;
    private string? _roundFolder;

    /// <summary>The shuffle's dice; a seeded one in the checks.</summary>
    internal Random Dice { get; set; } = Random.Shared;

    /// <summary>
    /// The tunes dropped together, in order; empty while the folder is what plays.
    /// The play orders treat it as they do a folder. Loading any other tune ends it.
    /// </summary>
    public IReadOnlyList<string> Playlist { get; private set; } = [];

    public void SetPlaylist(IReadOnlyList<string> files)
    {
        Playlist = files;
        _round = [];
        _lastDraw = null;
        _roundFolder = null;
    }

    /// <summary>Notes a tune that has been loaded.</summary>
    public void Loaded(string file, bool goingBack = false)
    {
        if (Playlist.Count > 0 && Paths.IndexOf(Playlist, file) < 0)
            SetPlaylist([]);

        // A manual selection counts as a draw too. Check the last draw first so
        // normal playback still takes constant time to advance through the round.
        if (_round.Count > 0 && _lastDraw != file)
        {
            if (config.PlayOrder != PlayOrders.ShuffleFolder || !InRound(file))
                _round.Clear();
            else
            {
                int index = Paths.IndexOf(_round, file);
                if (index >= 0)
                    _round.RemoveAt(index);
            }
        }
        _lastDraw = null;

        if (goingBack)
            _history.RemoveAt(_history.Count - 1);
        if (_history.Count > 0 && _history[^1] == file)
            return;
        _history.Add(file);
        if (_history.Count > HistoryLimit)
            _history.RemoveAt(0);
    }

    /// <summary>
    /// Take the preceding tune. Keep the current one until a load succeeds,
    /// so a missing file cannot cost another step back through the history.
    /// </summary>
    public string? TakePrevious()
    {
        if (_history.Count < 2)
            return null;

        string previous = _history[^2];
        _history.RemoveAt(_history.Count - 2);
        return previous;
    }

    /// <summary>
    /// The next (+1) or previous (-1) file beside <paramref name="anchor"/>, wrapping
    /// at either end; null when there is no other.
    /// </summary>
    public string? Beside(string anchor, int delta)
    {
        IReadOnlyList<string> files = Neighbours(anchor);
        (int index, bool present) = Locate(files, anchor);
        if (files.Count == 0 || (files.Count == 1 && present))
            return null;

        // A file that has gone from the folder sits between its old neighbours:
        // index is where it would sort, so +1 goes to index and -1 to the one before.
        int target = present ? index + delta : (delta > 0 ? index : index - 1);
        return files[(target % files.Count + files.Count) % files.Count];
    }

    /// <summary>
    /// The candidates for the next file, in the play order, for auto-advance and PgDn.
    /// Only a looped folder ends with <paramref name="current"/> itself. The folder
    /// orders go on from its place in the folder, or from where it would sort when it
    /// has been deleted or renamed meanwhile.
    /// </summary>
    public IEnumerable<string> After(string current) => config.PlayOrder switch
    {
        PlayOrders.ShuffleFolder => ShuffledFolder(current),
        PlayOrders.ShuffleHvsc => ShuffledCollection(),
        _ => InFolder(current, loop: config.PlayOrder == PlayOrders.FolderLoop),
    };

    private IEnumerable<string> InFolder(string current, bool loop)
    {
        IReadOnlyList<string> files = Neighbours(current);
        (int index, bool present) = Locate(files, current);
        IEnumerable<string> rest = files.Skip(present ? index + 1 : index);

        // The tune itself last, so a folder of one loops as well.
        return loop ? rest.Concat(files.Take(present ? index + 1 : index)) : rest;
    }

    // A playlist has one round wherever its files are. SetPlaylist starts it anew.
    private bool InRound(string file) => Playlist.Count > 0 ||
        string.Equals(_roundFolder, Path.GetDirectoryName(Path.GetFullPath(file)), StringComparison.OrdinalIgnoreCase);

    private IEnumerable<string> ShuffledFolder(string current)
    {
        while (true)
        {
            if (_round.Count == 0 || !InRound(current))
            {
                _round = new List<string>(Neighbours(current));
                _roundFolder = Path.GetDirectoryName(Path.GetFullPath(current));
                int self = Paths.IndexOf(_round, current);
                if (self >= 0)
                    _round.RemoveAt(self);
                if (_round.Count == 0)
                    yield break;
            }

            // One Fisher-Yates step per draw, releasing the entry just heard.
            int index = Dice.Next(_round.Count);
            _lastDraw = _round[index];
            _round[index] = _round[^1];
            _round.RemoveAt(_round.Count - 1);
            yield return _lastDraw;
        }
    }

    private IEnumerable<string> ShuffledCollection()
    {
        if (HvscCollection.ConfiguredDatabases(config.HvscRootFolder).SongLengthsPath is not string songLengths)
            yield break;
        HvscPathList list = HvscDatabaseIndex.GetPathList(songLengths);
        if (list.Count == 0)
            yield break;

        // Bounded: with every tune listed already heard, or the rest missing from
        // the collection, no draw qualifies.
        for (int draws = 0; draws < MaxShuffleDraws; draws++)
        {
            string file = HvscCollection.FilePath(config.HvscRootFolder, list[Dice.Next(list.Count)]);
            if (File.Exists(file) && !_history.Contains(file))
                yield return file;
        }
    }

    /// <summary>The playlist the file is in, or the tunes in its folder.</summary>
    private IReadOnlyList<string> Neighbours(string file) =>
        Paths.IndexOf(Playlist, file) >= 0 ? Playlist : FolderListing.TunesBeside(file);

    /// <summary>
    /// Where <paramref name="file"/> is in the listing, or, when it is not there any
    /// more (deleted or renamed while it played), where it would sort, with
    /// Present false.
    /// </summary>
    private static (int Index, bool Present) Locate(IReadOnlyList<string> files, string file)
    {
        int index = Paths.IndexOf(files, file);
        if (index >= 0)
            return (index, true);

        string name = Path.GetFileName(file);
        return (files.Count(f => StringComparer.OrdinalIgnoreCase.Compare(Path.GetFileName(f), name) < 0), false);
    }

    /// <summary>The tunes among files and folders dropped together, folders with all their subfolders.</summary>
    public static List<string> Collect(IEnumerable<string> paths) =>
        [.. paths.SelectMany(path => Directory.Exists(path) ? TunesBelow(path) : [path]).Distinct().Take(PlaylistLimit)];

    private static IEnumerable<string> TunesBelow(string folder)
    {
        var options = new EnumerationOptions
        {
            MatchCasing = MatchCasing.CaseInsensitive,
            AttributesToSkip = 0,
            IgnoreInaccessible = true,
            RecurseSubdirectories = true,
        };
        return Directory.EnumerateFiles(folder, "*.sid", options).Take(PlaylistLimit)
            .OrderBy(Path.GetDirectoryName, StringComparer.OrdinalIgnoreCase)
            .ThenBy(Path.GetFileName, StringComparer.OrdinalIgnoreCase);
    }
}
