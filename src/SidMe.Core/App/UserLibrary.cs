using System.Text.Json;
using System.Text.Json.Serialization;
using SidMe.Config;

namespace SidMe.App;

/// <summary>A tune the user marked or heard. The title is kept so a list needs no file.</summary>
public sealed record LibraryTune(string Path, string Title, string Author);

/// <summary>
/// The favourites and the tunes played last, in library.json beside the settings.
/// A separate lock file covers the read, change and replacement, so the GUI and
/// terminal cannot both start from the same old list and lose an edit.
/// </summary>
internal sealed partial class UserLibrary(string? path = null)
{
    internal const int RecentLimit = 200;

    internal sealed class Lists
    {
        public List<LibraryTune> Favourites { get; set; } = [];
        public List<LibraryTune> Recent { get; set; } = [];
    }

    [JsonSourceGenerationOptions(WriteIndented = true)]
    [JsonSerializable(typeof(Lists))]
    private sealed partial class LibraryJson : JsonSerializerContext;

    private readonly FileInfo _file = new(path ?? Path.Combine(AppConfigStore.ConfigDirectory, "library.json"));
    private string FilePath => _file.FullName;
    private Lists? _lists;
    private (long Size, DateTime Written) _stamp;
    private int _version;

    private (long Size, DateTime Written) Stamp()
    {
        _file.Refresh();
        return _file.Exists ? (_file.Length, _file.LastWriteTimeUtc) : (-1L, default);
    }

    private Lists Current
    {
        get
        {
            try
            {
                // Sample before reading. A concurrent atomic replacement
                // will be noticed at the next refresh, even if it races Read.
                var stamp = Stamp();
                if (_lists is null || stamp != _stamp)
                {
                    _lists = Read();
                    _stamp = stamp;
                    _version++;
                }
                return _lists;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return _lists ?? new Lists();   // keep the last good view, retry next time
            }
        }
    }

    /// <summary>In the order they were marked.</summary>
    public IReadOnlyList<LibraryTune> Favourites => Current.Favourites;

    /// <summary>The latest first.</summary>
    public IReadOnlyList<LibraryTune> Recent => Current.Recent;

    /// <summary>Moves with every change, for a list on screen.</summary>
    public int Version { get { _ = Current; return _version; } }

    public bool IsFavourite(string? file) => file is not null && IndexOf(Current.Favourites, file) >= 0;

    /// <summary>Whether the tune is a favourite now. Throws an IOException when that cannot be saved.</summary>
    public bool ToggleFavourite(LibraryTune tune)
    {
        // Keep the intent of the displayed star if the other player
        // changed it between the last refresh and this click.
        bool? desired = _lists is null ? null : IndexOf(_lists.Favourites, tune.Path) < 0;
        bool added = false;
        Change(lists =>
        {
            int at = IndexOf(lists.Favourites, tune.Path);
            added = desired ?? (at < 0);
            if (added && at < 0)
                lists.Favourites.Add(tune);
            else if (!added && at >= 0)
                lists.Favourites.RemoveAt(at);
        });
        return added;
    }

    /// <summary>Puts the tune on top of the recent ones. A list that cannot be saved is no reason to stop the music.</summary>
    public void Played(LibraryTune tune)
    {
        try
        {
            Change(lists =>
            {
                int at = IndexOf(lists.Recent, tune.Path);
                if (at >= 0)
                    lists.Recent.RemoveAt(at);
                lists.Recent.Insert(0, tune);
                if (lists.Recent.Count > RecentLimit)
                    lists.Recent.RemoveRange(RecentLimit, lists.Recent.Count - RecentLimit);
            });
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }

    private static int IndexOf(List<LibraryTune> tunes, string file) =>
        tunes.FindIndex(tune => Paths.SameFile(tune.Path, file));

    private void Change(Action<Lists> change)
    {
        using var guard = LockLibrary();
        Lists lists = Read(locked: true);
        change(lists);
        AtomicFile.WriteText(FilePath, JsonSerializer.Serialize(lists, LibraryJson.Default.Lists));
        _lists = lists;
        _stamp = Stamp();
        _version++;
    }

    private FileStream LockLibrary()
    {
        Directory.CreateDirectory(_file.DirectoryName!);
        // Keep the lock file in place. Deleting it would allow a second lock
        // on a new file while the first one was still held on Unix.
        for (int attempt = 0; ; attempt++)
        {
            try
            {
                return new FileStream(FilePath + ".lock", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            }
            catch (IOException) when (attempt < 50)
            {
                Thread.Sleep(10);
            }
        }
    }

    /// <summary>
    /// The lists on disk. A damaged file is moved aside, not written over. One that
    /// cannot be read throws, which keeps a change from replacing it.
    /// </summary>
    private Lists Read(bool locked = false)
    {
        try
        {
            if (!File.Exists(FilePath))
                return new Lists();
            using var stream = new FileStream(FilePath, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            Lists? lists = JsonSerializer.Deserialize(stream, LibraryJson.Default.Lists);
            if (lists is { Favourites: not null, Recent: not null })
            {
                Normalize(lists.Favourites);
                Normalize(lists.Recent);
                return lists;
            }
        }
        catch (JsonException)
        {
        }

        if (!locked)
        {
            // A writer may have repaired the file while we were reading it.
            using var guard = LockLibrary();
            return Read(locked: true);
        }
        string backup = FilePath + ".bad";
        if (File.Exists(backup))
            backup += "." + Guid.NewGuid().ToString("N");
        File.Move(FilePath, backup);
        return new Lists();
    }

    private static void Normalize(List<LibraryTune> tunes)
    {
        // A library from an older player can contain several spellings of
        // the same tune. Keep the first (most recent) occurrence and its text.
        var seen = new HashSet<string>(tunes.Count, Paths.FileNames);
        int kept = 0;
        for (int i = 0; i < tunes.Count; i++)
        {
            LibraryTune tune = tunes[i];
            if (tune is null || Paths.FullPath(tune.Path) is not string full || !seen.Add(full))
                continue;
            string path = Path.IsPathFullyQualified(tune.Path) ? full : tune.Path;
            tunes[kept++] = path == tune.Path && tune.Title is not null && tune.Author is not null
                ? tune : tune with { Path = path, Title = tune.Title ?? "", Author = tune.Author ?? "" };
        }
        tunes.RemoveRange(kept, tunes.Count - kept);
    }
}
