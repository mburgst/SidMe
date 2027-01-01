using System.Buffers;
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
        internal SpellingChecks? StarSpellings;
        internal SpellingChecks? RecentSpellings;
        internal (int Length, byte[] Hash)? StarPrefix;

        internal bool PathsChanged() =>
            StarSpellings?.Changed() == true || RecentSpellings?.Changed() == true;

        internal Lists Share() => new()
        {
            Favourites = Favourites, Recent = Recent, StarPrefix = StarPrefix,
            StarSpellings = StarSpellings, RecentSpellings = RecentSpellings
        };

        internal void WriteTo(Stream destination) =>
            JsonSerializer.Serialize(destination, this, LibraryJson.Default.Lists);
    }

    // Understand older spellings. Rescue an unfamiliar schema with the same
    // backup path as damaged JSON instead of silently dropping its contents.
    [JsonSourceGenerationOptions(WriteIndented = true, PropertyNameCaseInsensitive = true,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow, AllowDuplicateProperties = false)]
    [JsonSerializable(typeof(Lists))]
    [JsonSerializable(typeof(List<LibraryTune>), TypeInfoPropertyName = "Tunes")]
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
                if (_lists is null || stamp != _stamp || revision != _revision || _lists.PathsChanged())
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
        return ChangeFavourite(tune, _lists is null ? null : IndexOf(_lists.Favourites, tune.Path) < 0, out _);
    }

    /// <summary>Apply the action offered when a context menu opened, even after a refresh.</summary>
    public bool SetFavourite(LibraryTune tune, bool desired) => ChangeFavourite(Canonical(tune), desired, out _);

    // Never report a removal if an offline spelling could no longer be
    // matched to the star shown when the menu opened.
    internal bool RemoveFavourite(string file)
    {
        ChangeFavourite(new LibraryTune(LibraryPath(file) ?? file, "", ""), false, out bool edited);
        return edited;
    }

    private bool ChangeFavourite(LibraryTune tune, bool? desired, out bool edited)
    {
        bool added = false, changed = false;
        Change((lists, shared) =>
        {
            int at = IndexOf(lists.Favourites, tune.Path, out bool stable);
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
            {
                // Older relative rows can be offline. Preserve their saved
                // credits when promoting one from the recent list.
                if (!IsAbsolute(tune))
                    tune = lists.Recent.Find(item => item.Path == tune.Path) ?? tune;
                lists.Favourites.Add(tune);
            }
            else
                RemoveMatches(lists.Favourites, tune.Path, at);
            changed = true;
            lists.StarPrefix = null;
            if (!stable || lists.StarSpellings is not null || !IsAbsolute(tune))
                Normalize(lists.Favourites, out lists.StarSpellings);
            return true;
        });
        edited = changed;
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
                int at = IndexOf(lists.Recent, tune.Path, out bool stable);
                RemoveMatches(lists.Recent, tune.Path, at);
                lists.Recent.Insert(0, tune);
                // Two spellings can become one again before the next write.
                // Coalesce them before they displace a distinct older tune.
                if (!stable || lists.RecentSpellings is not null || !IsAbsolute(tune))
                    Normalize(lists.Recent, out lists.RecentSpellings);
                if (lists.Recent.Count > RecentLimit)
                {
                    lists.Recent.RemoveRange(RecentLimit, lists.Recent.Count - RecentLimit);
                    if (lists.RecentSpellings is not null)
                        Normalize(lists.Recent, out lists.RecentSpellings);
                }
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
        bool reuse = same && _digest is not null && MatchesDigest(_digest) && !_lists!.PathsChanged();
        if (reuse && Unchanged(_lists))
            return;

        // A non-player edit can leave the revision, time and size untouched.
        // Share only byte-verified lists. The callback copies the list it
        // changes before mutating it so a failed write cannot affect the UI.
        byte[]? digest = null;
        Lists lists = reuse ? _lists!.Share() : Read(out digest, locked: true);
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
            // Only passive readers may share an existing list. A writer needs
            // private copies when it reads a file it did not just verify.
            long size = stream.Length;
            if (!locked && size is >= 32768 and <= 8 * 1024 * 1024)
                return ReadLarge(stream, (int)size, out digest);
            using var hash = SHA256.Create();
            using var reader = new CryptoStream(stream, hash, CryptoStreamMode.Read);
            Lists? lists = JsonSerializer.Deserialize(reader, LibraryJson.Default.Lists);
            if (lists is { Favourites: not null, Recent: not null })
            {
                lists.NeedsRepair = Normalize(lists.Favourites, out lists.StarSpellings, observing: !locked);
                lists.NeedsRepair |= Normalize(lists.Recent, out lists.RecentSpellings, observing: !locked);
                if (CanVerify(lists))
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

    private static bool CanVerify(Lists lists) => !lists.NeedsRepair &&
        (lists.StarPrefix is not null || lists.Favourites.TrueForAll(IsAbsolute)) && lists.Recent.TrueForAll(IsAbsolute);

    // A second player may only have changed Recent. Verify the complete
    // Favourites prefix before reusing its objects. Bound the scratch buffer
    // and keep the streaming path for small and very large documents.
    private Lists ReadLarge(FileStream stream, int size, out byte[]? digest)
    {
        byte[] buffer = ArrayPool<byte>.Shared.Rent(size);
        try
        {
            ReadOnlySpan<byte> bytes = buffer.AsSpan(0, size);
            stream.ReadExactly(buffer.AsSpan(0, size));
            if (stream.Length != size)
                throw new IOException("The library changed while it was being read.");
            ReadOnlySpan<byte> json = bytes.StartsWith("\uFEFF"u8) ? bytes[3..] : bytes;
            Lists lists;
            if (_lists is { StarPrefix: { } prefix } previous
                && json.Length > prefix.Length && SHA256.HashData(json[..prefix.Length]).AsSpan().SequenceEqual(prefix.Hash)
                && previous.StarSpellings?.Changed() != true)
            {
                // The verified prefix ends just after the colon of Recent.
                // Require a single array and the closing brace, so new fields,
                // duplicate keys and trailing garbage still trigger recovery.
                ReadOnlySpan<byte> tail = json[prefix.Length..];
                while (!tail.IsEmpty && tail[^1] is 9 or 10 or 13 or 32)
                    tail = tail[..^1];
                if (tail.IsEmpty || tail[^1] != (byte)'}')
                    throw new JsonException();
                lists = new Lists
                {
                    Favourites = previous.Favourites, StarPrefix = prefix, StarSpellings = previous.StarSpellings,
                    Recent = JsonSerializer.Deserialize(tail[..^1], LibraryJson.Default.Tunes) ?? throw new JsonException()
                };
            }
            else
            {
                lists = JsonSerializer.Deserialize(json, LibraryJson.Default.Lists) ?? throw new JsonException();
                if (lists.Favourites is null || lists.Recent is null)
                    throw new JsonException();
                lists.NeedsRepair = Normalize(lists.Favourites, out lists.StarSpellings, observing: true);
                if (!lists.NeedsRepair && lists.Favourites.TrueForAll(IsAbsolute))
                    lists.StarPrefix = VerifiedPrefix(json);
            }
            lists.NeedsRepair |= Normalize(lists.Recent, out lists.RecentSpellings, observing: true);
            digest = CanVerify(lists) ? SHA256.HashData(bytes) : null;
            return lists;
        }
        finally { ArrayPool<byte>.Shared.Return(buffer); }
    }

    private static (int, byte[])? VerifiedPrefix(ReadOnlySpan<byte> json)
    {
        // Only the order emitted by WriteTo is eligible. All other layouts
        // remain readable through the ordinary source-generated deserializer.
        var reader = new Utf8JsonReader(json);
        if (!reader.Read() || reader.TokenType != JsonTokenType.StartObject ||
            !reader.Read() || reader.TokenType != JsonTokenType.PropertyName || !reader.ValueTextEquals("Favourites"u8))
            return null;
        reader.Skip();
        if (!reader.Read() || reader.TokenType != JsonTokenType.PropertyName || !reader.ValueTextEquals("Recent"u8))
            return null;
        int length = (int)reader.BytesConsumed;
        return (length, SHA256.HashData(json[..length]));
    }

    // Resolve a relative legacy entry only if it can be verified here.
    // An offline relative path has no reliable base directory.
    private static string? LibraryPath(string? path) => Paths.FullPath(path) is not string full ? null
        : Path.IsPathFullyQualified(path!) || File.Exists(full) ? full : path;

    private static LibraryTune Canonical(LibraryTune tune) => LibraryPath(tune.Path) is string path && path != tune.Path
        ? tune with { Path = path } : tune;

    // A reader may have coalesced two rows that still exist on disk. Watch
    // those decisions in both directions. Writers persist the coalesced rows
    // and only need to keep track of spellings that remain distinct.
    internal sealed class SpellingChecks
    {
        private readonly Dictionary<string, List<(string Left, string Right, bool Same)>> _pairs = new(StringComparer.Ordinal);
        private readonly Dictionary<string, string> _relative = new(StringComparer.Ordinal);

        internal void Relative(string name, string resolved) => _relative[name] = resolved;

        internal void Pair(string a, string b, bool same)
        {
            string? parent = Path.GetDirectoryName(a);
            string group = parent is not null && parent == Path.GetDirectoryName(b) ? parent : "";
            if (!_pairs.TryGetValue(group, out var pairs))
                _pairs.Add(group, pairs = []);
            pairs.Add((a, b, same));
        }

        internal bool Changed() => Changed(out _);

        internal bool Changed(out (int Scans, int Comparisons) work)
        {
            work = default;
            foreach (var (name, resolved) in _relative)
                if (LibraryPath(name) != resolved)
                    return true;
            foreach (var (parent, pairs) in _pairs)
            {
                // Skip hundreds of negative File.Exists calls in the same
                // folder. A possible match still needs both exact path probes,
                // particularly on case-sensitive drives. Don't scan a large
                // directory eagerly for isolated or cross-directory pairs.
                if (parent.Length > 0 && pairs.Count >= 8)
                {
                    work.Scans++;
                    try
                    {
                        var scan = Paths.NameScan.ForNames(parent, pairs.Select(static p => Path.GetFileName(p.Left)));
                        foreach (var (a, b, same) in pairs)
                        {
                            bool candidate = scan.IsUnique(parent, Path.GetFileName(a));
                            if (candidate) work.Comparisons++;
                            if ((candidate && Paths.SameFile(a, b, scan)) != same)
                                return true;
                        }
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                    {
                        // An unreadable directory cannot prove any alias.
                        if (pairs.Exists(static p => p.Same))
                            return true;
                    }
                    continue;
                }
                foreach (var (a, b, same) in pairs)
                {
                    work.Comparisons++;
                    if (Paths.SameFile(a, b) != same)
                        return true;
                }
            }
            return false;
        }
    }

    private static bool Normalize(List<LibraryTune> tunes, out SpellingChecks? unresolved, bool observing = false)
    {
        // A library from an older player can contain several spellings of
        // the same tune. Keep the first (most recent) occurrence and its text.
        SpellingChecks? pending = null;
        bool hasRelative = false;
        Paths.NameScan? scan = null;
        bool Same(string? a, string? b)
        {
            if (a == b) return true;
            if (a is null || b is null || !a.Equals(b, StringComparison.OrdinalIgnoreCase)) return false;
            bool same = Paths.SameFile(a, b, scan ??= new());
            if (observing || !same)
                (pending ??= new()).Pair(a, b, same);
            return same;
        }
        var seen = new HashSet<string>(tunes.Count, EqualityComparer<string>.Create(Same, StringComparer.OrdinalIgnoreCase.GetHashCode));
        int kept = 0;
        bool changed = false;
        for (int i = 0; i < tunes.Count; i++)
        {
            LibraryTune tune = tunes[i];
            if (tune is null || LibraryPath(tune.Path) is not string path)
                continue;
            if (observing && !IsAbsolute(tune) && path != tune.Path)
                (pending ??= new()).Relative(tune.Path, path);
            if (!seen.Add(path))
                continue;
            hasRelative |= !Path.IsPathFullyQualified(path);
            if (path != tune.Path || tune.Title is null || tune.Author is null)
            {
                tune = tune with { Path = path, Title = tune.Title ?? "", Author = tune.Author ?? "" };
                changed = true;
            }
            tunes[kept++] = tune;
        }
        changed |= kept != tunes.Count;
        tunes.RemoveRange(kept, tunes.Count - kept);
        // A lone offline relative entry is resolved on demand by IndexOf.
        // Poll only possible duplicates, never the entire legacy library.
        if (hasRelative && kept > 1)
        {
            var fullNames = new Dictionary<string, string>(kept, StringComparer.OrdinalIgnoreCase);
            foreach (var tune in tunes)
            {
                if (Paths.FullPath(tune.Path) is not string full || fullNames.TryAdd(full, tune.Path))
                    continue;
                string other = fullNames[full];
                if (!Path.IsPathFullyQualified(other))
                    (pending ??= new()).Relative(other, other);
                if (!IsAbsolute(tune))
                    (pending ??= new()).Relative(tune.Path, tune.Path);
            }
        }
        unresolved = pending;
        return changed;
    }
}
