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

    private readonly string _path = path ?? Path.Combine(AppConfigStore.ConfigDirectory, "library.json");
    private Lists? _lists;

    private Lists Current
    {
        get
        {
            try
            {
                return _lists ??= Read();
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return _lists = new Lists();   // shown empty; a change still refuses to replace it
            }
        }
    }

    /// <summary>In the order they were marked.</summary>
    public IReadOnlyList<LibraryTune> Favourites => Current.Favourites;

    /// <summary>The latest first.</summary>
    public IReadOnlyList<LibraryTune> Recent => Current.Recent;

    /// <summary>Moves with every change, for a list on screen.</summary>
    public int Version { get; private set; }

    public bool IsFavourite(string? file) => file is not null && IndexOf(Current.Favourites, file) >= 0;

    /// <summary>Whether the tune is a favourite now. Throws an IOException when that cannot be saved.</summary>
    public bool ToggleFavourite(LibraryTune tune)
    {
        bool added = false;
        Change(lists =>
        {
            int at = IndexOf(lists.Favourites, tune.Path);
            added = at < 0;
            if (added)
                lists.Favourites.Add(tune);
            else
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
        tunes.FindIndex(tune => string.Equals(tune.Path, file, StringComparison.OrdinalIgnoreCase));

    private void Change(Action<Lists> change)
    {
        using var guard = LockLibrary();
        Lists lists = Read(locked: true);
        change(lists);
        AtomicFile.WriteText(_path, JsonSerializer.Serialize(lists, LibraryJson.Default.Lists));
        _lists = lists;
        Version++;
    }

    private FileStream LockLibrary()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
        // Keep the lock file in place. Deleting it would allow a second lock
        // on a new file while the first one was still held on Unix.
        for (int attempt = 0; ; attempt++)
        {
            try
            {
                return new FileStream(_path + ".lock", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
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
            if (!File.Exists(_path))
                return new Lists();
            using var stream = new FileStream(_path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            Lists? lists = JsonSerializer.Deserialize(stream, LibraryJson.Default.Lists);
            if (lists is { Favourites: not null, Recent: not null })
            {
                lists.Favourites.RemoveAll(tune => tune?.Path is null);
                lists.Recent.RemoveAll(tune => tune?.Path is null);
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
        File.Move(_path, _path + ".bad", overwrite: true);
        return new Lists();
    }
}
