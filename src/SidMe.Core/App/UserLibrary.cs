using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Win32.SafeHandles;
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
    // Inside a process there is one shared library. Queue local updates
    // before acquiring the cross-process lock, so a burst of writes cannot
    // repeatedly take the file away from another waiting thread.
    private static readonly Lock Writers = new();

    internal sealed class Lists
    {
        public List<LibraryTune> Favourites { get; set; } = [];
        public List<LibraryTune> Recent { get; set; } = [];
        internal bool NeedsRepair { get; set; }

        internal void WriteTo(Stream destination) =>
            JsonSerializer.Serialize(destination, this, LibraryJson.Default.Lists);
    }

    // Understand older spellings. Rescue an unfamiliar schema with the same
    // backup path as damaged JSON instead of silently dropping its contents.
    [JsonSourceGenerationOptions(WriteIndented = true, PropertyNameCaseInsensitive = true,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow, AllowDuplicateProperties = false)]
    [JsonSerializable(typeof(Lists))]
    private sealed partial class LibraryJson : JsonSerializerContext;

    private readonly FileInfo _file = new(path ?? Path.Combine(AppConfigStore.ConfigDirectory, "library.json"));
    private string FilePath => _file.FullName;
    private Lists? _lists;
    private (long Size, DateTime Written) _stamp;
    private Guid _revision;
    private byte[]? _digest;
    private int _version;
    private (int Version, string? Path, int Index) _lastStar;

    private (long Size, DateTime Written) Stamp()
    {
        _file.Refresh();
        return _file.Exists ? (_file.Length, _file.LastWriteTimeUtc) : (-1L, default);
    }

    private static Guid ReadRevision(SafeFileHandle handle)
    {
        Span<byte> token = stackalloc byte[16];
        return RandomAccess.Read(handle, token, 0) == token.Length ? new Guid(token) : Guid.Empty;
    }

    // No writer retries here. A busy lock leaves the last good view on screen
    // until the next refresh. Older libraries may not have a revision yet.
    private Guid CurrentRevision()
    {
        try
        {
            using var handle = File.OpenHandle(FilePath + ".lock", FileMode.Open, FileAccess.Read, FileShare.Read);
            return ReadRevision(handle);
        }
        catch (FileNotFoundException) { return Guid.Empty; }
        catch (DirectoryNotFoundException) { return Guid.Empty; }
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
                Guid revision = stamp.Size < 0 ? Guid.Empty : CurrentRevision();
                if (_lists is null || stamp != _stamp || revision != _revision)
                {
                    _lists = Read(out var digest);
                    _digest = digest;
                    _revision = revision;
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

    public bool IsFavourite(string? file) => LibraryPath(file) is string path && IndexOf(Current.Favourites, path) >= 0;

    internal readonly record struct LibrarySnapshot(int Version, IReadOnlyList<LibraryTune> Favourites,
        IReadOnlyList<LibraryTune> Recent, string? MarkedPath)
    {
        public bool IsFavourite => MarkedPath is not null;
    }

    // Return the matching spelling so the star and the row can share one
    // filesystem check even if a drive went offline since the last refresh.
    public LibrarySnapshot Snapshot(string? file)
    {
        Lists view = Current;
        int index = -1;
        if (LibraryPath(file) is string path)
        {
            if (_lastStar.Version == _version && _lastStar.Path == path)
                index = _lastStar.Index;
            else
            {
                index = IndexOf(view.Favourites, path, out bool stable);
                if (stable)
                    _lastStar = (_version, path, index);
            }
        }
        return new(_version, view.Favourites, view.Recent, index < 0 ? null : view.Favourites[index].Path);
    }

    /// <summary>Whether the tune is a favourite now. Throws an IOException when that cannot be saved.</summary>
    public bool ToggleFavourite(LibraryTune tune)
    {
        tune = Canonical(tune);
        // Keep the intent of the displayed star if the other player
        // changed it between the last refresh and this click.
        return ChangeFavourite(tune, _lists is null ? null : IndexOf(_lists.Favourites, tune.Path) < 0);
    }

    /// <summary>Apply the action offered when a context menu opened, even after a refresh.</summary>
    public bool SetFavourite(LibraryTune tune, bool desired) => ChangeFavourite(Canonical(tune), desired);

    private bool ChangeFavourite(LibraryTune tune, bool? desired)
    {
        bool added = false;
        Change((lists, shared) =>
        {
            int at = IndexOf(lists.Favourites, tune.Path);
            added = desired ?? (at < 0);
            bool insert = added && at < 0;
            // Offline spellings can become aliases without a byte of the
            // library changing. Keep the oldest star when asked to add it.
            if (added && at >= 0)
                at = IndexOf(lists.Favourites, tune.Path, out _, at + 1);
            if (!insert && at < 0)
                return false;
            if (shared)
            {
                var copy = new List<LibraryTune>(lists.Favourites.Count + (insert ? 1 : 0));
                copy.AddRange(lists.Favourites);
                lists.Favourites = copy;
            }
            if (insert)
                lists.Favourites.Add(tune);
            else
                RemoveMatches(lists.Favourites, tune.Path, at);
            return true;
        });
        return added;
    }

    /// <summary>Puts the tune on top of the recent ones. A list that cannot be saved is no reason to stop the music.</summary>
    public void Played(LibraryTune tune)
    {
        try
        {
            tune = Canonical(tune);
            Change((lists, shared) =>
            {
                if (shared)
                    lists.Recent = new List<LibraryTune>(lists.Recent);
                RemoveMatches(lists.Recent, tune.Path, IndexOf(lists.Recent, tune.Path));
                lists.Recent.Insert(0, tune);
                if (lists.Recent.Count > RecentLimit)
                    lists.Recent.RemoveRange(RecentLimit, lists.Recent.Count - RecentLimit);
                return true;
            }, played: tune);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }

    private static int IndexOf(List<LibraryTune> tunes, string file) => IndexOf(tunes, file, out _);

    private static void RemoveMatches(List<LibraryTune> tunes, string file, int at)
    {
        while (at >= 0)
        {
            tunes.RemoveAt(at);
            at = IndexOf(tunes, file, out _, at);
        }
    }

    // A case alias or a relative path can appear or disappear without an
    // edit to the list. Only remember a result independent of the filesystem.
    private static int IndexOf(List<LibraryTune> tunes, string file, out bool stable, int start = 0)
    {
        stable = true;
        for (int i = start; i < tunes.Count; i++)
        {
            string path = tunes[i].Path;
            if (path == file)
                return i;
            if (CouldBeAlias(path, file))
            {
                stable = false;
                if (MatchesAlias(path, file))
                    return i;
            }
        }
        return -1;
    }

    internal static bool CouldBeAlias(string path, string file) =>
        string.Equals(path, file, StringComparison.OrdinalIgnoreCase) ||
        (!Path.IsPathFullyQualified(path) && Path.GetFileName(path.AsSpan())
            .Equals(Path.GetFileName(file.AsSpan()), StringComparison.OrdinalIgnoreCase));

    internal static bool MatchesAlias(string path, string file) =>
        Path.IsPathFullyQualified(path) ? Paths.SameFile(path, file)
            : LibraryPath(path) is string resolved && Paths.SameFile(resolved, file);

    private void Change(Func<Lists, bool, bool> change, LibraryTune? played = null)
    {
        lock (Writers)
            ChangeUnderLock(change, played);
    }

    private void ChangeUnderLock(Func<Lists, bool, bool> change, LibraryTune? played)
    {
        using var guard = LockLibrary();
        // Restarting the same tune is common. Check under the writer lock.
        bool Unchanged(Lists? view) => played is not null
            && view is { NeedsRepair: false, Recent.Count: > 0 and <= RecentLimit } && view.Recent[0] == played
            && IndexOf(view.Recent, played.Path, out _, 1) < 0;
        // Moving an existing tune to the top changes no file size and can
        // fall in the same filesystem clock tick. Cooperating writers leave
        // a revision in the existing lock file so a replay still sees it.
        Guid revision = ReadRevision(guard.SafeFileHandle);
        bool same = _lists is not null && _revision == revision && _stamp == Stamp();
        bool reuse = same && _digest is not null && MatchesDigest(_digest);
        if (reuse && Unchanged(_lists))
            return;

        // A non-player edit can leave the revision, time and size untouched.
        // Share only byte-verified lists. The callback copies the list it
        // changes before mutating it so a failed write cannot affect the UI.
        byte[]? digest = null;
        Lists lists = reuse
            ? new Lists { Favourites = _lists!.Favourites, Recent = _lists.Recent }
            : Read(out digest, locked: true);
        bool changed = !Unchanged(lists) && change(lists, reuse);
        if (reuse && !changed)
            return;
        if (changed || lists.NeedsRepair)
        {
            // Publish the revision first. An interrupted write costs only an
            // extra read, and a successful replace remains the final operation.
            revision = Guid.NewGuid();
            Span<byte> token = stackalloc byte[16];
            revision.TryWriteBytes(token);
            RandomAccess.Write(guard.SafeFileHandle, token, 0);
            if (((reuse && played is not null) || lists.Favourites.TrueForAll(IsAbsolute)) && lists.Recent.TrueForAll(IsAbsolute))
                AtomicFile.Write(FilePath, stream => digest = WriteWithDigest(lists, stream));
            else
            {
                AtomicFile.Write(FilePath, lists.WriteTo);
                digest = null;
            }
            lists.NeedsRepair = false;
        }
        _lists = lists;
        _digest = digest;
        _revision = revision;
        _stamp = Stamp();
        _version++;
    }

    // A relative offline entry must be normalized again when it comes online.
    private static bool IsAbsolute(LibraryTune tune) => Path.IsPathFullyQualified(tune.Path);

    private bool MatchesDigest(byte[] digest)
    {
        using var stream = new FileStream(FilePath, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
        return SHA256.HashData(stream).AsSpan().SequenceEqual(digest);
    }

    private static byte[] WriteWithDigest(Lists lists, Stream stream)
    {
        using var hash = SHA256.Create();
        using var writer = new CryptoStream(stream, hash, CryptoStreamMode.Write, leaveOpen: true);
        lists.WriteTo(writer);
        writer.FlushFinalBlock();
        return hash.Hash!;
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
    private Lists Read(out byte[]? digest, bool locked = false)
    {
        digest = null;
        try
        {
            if (!File.Exists(FilePath))
                return new Lists();
            using var stream = new FileStream(FilePath, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            // Even the first replay from a newly opened, small library must
            // detect an external reorder that preserves size, time and revision.
            using var hash = SHA256.Create();
            using var reader = new CryptoStream(stream, hash, CryptoStreamMode.Read);
            Lists? lists = JsonSerializer.Deserialize(reader, LibraryJson.Default.Lists);
            if (lists is { Favourites: not null, Recent: not null })
            {
                lists.NeedsRepair = Normalize(lists.Favourites);
                lists.NeedsRepair |= Normalize(lists.Recent);
                if (!lists.NeedsRepair && lists.Favourites.TrueForAll(IsAbsolute) && lists.Recent.TrueForAll(IsAbsolute))
                    digest = hash.Hash;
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
            return Read(out digest, locked: true);
        }
        string backup = FilePath + ".bad";
        if (File.Exists(backup))
            backup += "." + Guid.NewGuid().ToString("N");
        File.Move(FilePath, backup);
        return new Lists();
    }

    // Resolve a relative legacy entry only if it can be verified here.
    // An offline relative path has no reliable base directory.
    private static string? LibraryPath(string? path) => Paths.FullPath(path) is not string full ? null
        : Path.IsPathFullyQualified(path!) || File.Exists(full) ? full : path;

    private static LibraryTune Canonical(LibraryTune tune) => LibraryPath(tune.Path) is string path && path != tune.Path
        ? tune with { Path = path } : tune;

    private static bool Normalize(List<LibraryTune> tunes)
    {
        // A library from an older player can contain several spellings of
        // the same tune. Keep the first (most recent) occurrence and its text.
        var seen = new HashSet<string>(tunes.Count, Paths.ScannedFileNames());
        int kept = 0;
        bool changed = false;
        for (int i = 0; i < tunes.Count; i++)
        {
            LibraryTune tune = tunes[i];
            if (tune is null || LibraryPath(tune.Path) is not string path || !seen.Add(path))
                continue;
            if (path != tune.Path || tune.Title is null || tune.Author is null)
            {
                tune = tune with { Path = path, Title = tune.Title ?? "", Author = tune.Author ?? "" };
                changed = true;
            }
            tunes[kept++] = tune;
        }
        changed |= kept != tunes.Count;
        tunes.RemoveRange(kept, tunes.Count - kept);
        return changed;
    }
}
