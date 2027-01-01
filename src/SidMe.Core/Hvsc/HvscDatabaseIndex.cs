using System.Buffers;
using System.Buffers.Binary;
using System.Globalization;
using System.Security.Cryptography;
using SidMe.Text;

namespace SidMe.Hvsc;

/// <summary>
/// Byte offsets into the two HVSC databases, built once per file version.
/// </summary>
/// <remarks>
/// Every tune load used to scan Songlengths.md5 and STIL.txt from the top, several
/// megabytes each, on the UI thread: 6-80 ms on a local disk, and 0.5-1.2 s per
/// load with HVSC on a WSL /mnt mount or a network share. The first lookup in a
/// database now reads it once to record where every entry starts; later lookups
/// seek straight to the entry. Only offsets are kept, about 5 MB for a full HVSC,
/// not the files. An index is rebuilt when its file's size or timestamp changes.
///
/// Lines are split exactly as StreamReader.ReadLine splits them (CR, LF or CRLF),
/// so a lookup sees the same lines the old scan did. The databases are ISO-8859-1,
/// one byte per character, so byte offsets are character offsets.
/// </remarks>
internal static class HvscDatabaseIndex
{
    private readonly record struct FileStamp(long Length, DateTime LastWriteUtc)
    {
        public static FileStamp Of(string path)
        {
            var info = new FileInfo(path);
            return new FileStamp(info.Length, info.LastWriteTimeUtc);
        }
    }

    /// <param name="Line">Offset of the "md5=lengths" line.</param>
    /// <param name="PathComment">Offset of the "; /HVSC/path.sid" comment before it, or -1.</param>
    private readonly record struct SongLengthEntry(int Line, int PathComment, int Ordinal);

    private sealed record Cached<T>(string Path, FileStamp Stamp, T Value, Sample Edges);

    /// <summary>
    /// Keep the current database and one other (a second collection in a
    /// playlist). A reader may safely finish using a value after eviction.
    /// No file I/O under CacheGate, so a change of folder never waits on it.
    /// </summary>
    private sealed class PerFile<T>(Func<byte[], CancellationToken, T> build) where T : class
    {
        private Cached<T>? _current;
        private Cached<T>? _other;

        public T Get(string path, CancellationToken cancel = default, int? generation = null) =>
            GetEntry(path, cancel, generation).Value;

        public Cached<T> GetEntry(string path, CancellationToken cancel, int? generation = null)
        {
            cancel.ThrowIfCancellationRequested();
            int version = generation ?? Volatile.Read(ref _generation);
            if (Built(path, FileStamp.Of(path)) is { } ready)
                return ready;

            lock (BuildGate)
            {
                cancel.ThrowIfCancellationRequested();
                FileStamp stamp = FileStamp.Of(path);
                if (Built(path, stamp) is { } meanwhile)
                    return meanwhile;

                // If a file is replaced during the read, do not publish its
                // offsets under the stamp of the previous version.
                for (int attempt = 0; ; attempt++)
                {
                    cancel.ThrowIfCancellationRequested();
                    byte[] data = File.ReadAllBytes(path);
                    var entry = new Cached<T>(path, stamp, build(data, cancel), Sample.From(data));
                    cancel.ThrowIfCancellationRequested();
                    FileStamp after = FileStamp.Of(path);
                    if (stamp != after || data.LongLength != after.Length)
                    {
                        if (attempt != 0)
                            throw new IOException("The HVSC database changed while it was being indexed.");
                        stamp = after;
                        continue;
                    }
                    lock (CacheGate)
                    {
                        if (version == _generation)
                        {
                            if (_current?.Path != path)
                                _other = _current;
                            _current = entry;
                        }
                    }
                    return entry;
                }
            }
        }

        public bool IsBuilt(string path) => Built(path, FileStamp.Of(path)) is not null;

        public void Clear() => _current = _other = null;

        private Cached<T>? Built(string path, FileStamp stamp)
        {
            lock (CacheGate)
            {
                if (_current?.Path == path && _current.Stamp == stamp)
                    return _current;
                if (_other?.Path != path || _other.Stamp != stamp)
                    return null;
                (_current, _other) = (_other, _current);
                return _current;
            }
        }
    }

    private readonly record struct FileRange(int Start, int Length, int Count);
    private sealed record SongIndex(Dictionary<UInt128, SongLengthEntry> ByMd5, Dictionary<string, List<FileRange>> ByFolder,
        bool[] HasKey, Dictionary<UInt128, List<SongLengthEntry>> Duplicates, string CatalogueId)
    {
        // The first entry supplies the length. If it has no path, take
        // the first named copy for STIL, as the search's path join does.
        // Duplicates retain the first entry and only named rows after it.
        public int FirstPath(UInt128 key, SongLengthEntry first) =>
            first.Ordinal < 0 && Duplicates.TryGetValue(key, out var copies) ? copies[1].Ordinal : first.Ordinal;
    }
    private static readonly Lock BuildGate = new();
    private static readonly Lock CacheGate = new();
    private static int _generation;
    private static readonly PerFile<SongIndex> SongLengths = new(IndexSongLengths);
    private static readonly PerFile<HvscPathMap<long>> StilHeaders = new(IndexStil);
    private static readonly PerFile<HvscPathList> PathLists = new(ListPaths);

    /// <summary>Also forget unchanged timestamps on an explicit rescan.</summary>
    public static void Invalidate()
    {
        lock (CacheGate)
        {
            _generation++;
            SongLengths.Clear();
            StilHeaders.Clear();
            PathLists.Clear();
        }
    }

    /// <summary>
    /// Builds the indexes of the databases a tune under <paramref name="configuredRoot"/>
    /// would be looked up in, on a thread-pool thread, so the first load does not
    /// wait for them. Never throws: the load that needs them reports a failure.
    /// </summary>
    public static void PrewarmInBackground(string? configuredRoot)
    {
        if (string.IsNullOrWhiteSpace(configuredRoot))
            return;

        int generation = Volatile.Read(ref _generation);
        _ = Task.Run(() =>
        {
            try
            {
                (string? songLengths, string? stil) = HvscCollection.ConfiguredDatabases(configuredRoot);
                if (songLengths is not null && generation == Volatile.Read(ref _generation))
                    SongLengths.Get(songLengths, generation: generation);
                if (stil is not null && generation == Volatile.Read(ref _generation))
                    StilHeaders.Get(stil, generation: generation);
            }
            catch (Exception)
            {
                // Optional: the load that needs the metadata tries again and says why.
            }
        });
    }

    /// <summary>
    /// Whether <see cref="GetPathList"/> would have to read the file: the search
    /// says "Indexing" first, because over WSL's /mnt that takes seconds.
    /// </summary>
    public static bool PathListIsBuilt(string songLengthsPath) => PathLists.IsBuilt(songLengthsPath);

    /// <summary>
    /// Every tune's HVSC path, from the "; /path.sid" comments of Songlengths.md5.
    /// Built on first use and not before, about 6 MB: whoever never searches pays
    /// nothing. Rebuilt when the file's size or timestamp changes, like the indexes.
    /// </summary>
    public static HvscPathList GetPathList(string songLengthsPath, CancellationToken cancel = default) =>
        PathLists.Get(songLengthsPath, cancel);

    // Opening the full index may be the first operation on an entirely
    // new search. Its own previous sample cannot detect a stale path list.
    internal static HvscPathList CurrentPaths(string database, CancellationToken cancel = default)
    {
        var cached = PathLists.GetEntry(database, cancel);
        if (cached.Edges.Matches(database))
            return cached.Value;
        Invalidate();
        return PathLists.Get(database, cancel);
    }

    private static SongIndex ForPaths(string database, HvscPathList paths, CancellationToken cancel)
    {
        SongIndex index = SongLengths.Get(database, cancel);
        if (index.CatalogueId != paths.CatalogueId)
        {
            // The path list and byte offsets may have been built separately.
            Invalidate();
            index = SongLengths.Get(database, cancel);
            if (index.CatalogueId != paths.CatalogueId)
                throw new IOException("Songlengths.md5 changed while the search was loading.");
        }
        return index;
    }

    // Reading a SID for the index already brings all its bytes into memory.
    // Reconcile changed titles with the catalogue without opening it per row.
    // A foreign STIL catalogue may know a key missing from the local one.
    internal readonly record struct Redirect(string? Path, UInt128? Key, bool PreferLocal = false);

    // Both the player and search prefer an exact copy, then a single
    // case-insensitive alias. Ambiguous spellings keep the first hit.
    private struct PreferredCopy(string path)
    {
        private int? _alias;
        private string? _spelling;
        private bool _ambiguous;
        public readonly int? Choice => _ambiguous ? null : _alias;

        public bool Consider(string candidate, int position)
        {
            if (!candidate.Equals(path, StringComparison.OrdinalIgnoreCase))
                return false;
            if (candidate == path)
            {
                _alias = position;
                _ambiguous = false;
                return true;
            }
            // Repeating a line does not introduce another spelling. Keep
            // the first duration for this copy, just as for an exact match.
            if (_spelling is null)
            {
                _spelling = candidate;
                _alias = position;
            }
            else if (_spelling != candidate)
                _ambiguous = true;
            return false;
        }
    }

    private static SongLengthEntry Preferred(HvscPathList paths, List<SongLengthEntry> copies, string path)
    {
        var choice = new PreferredCopy(path);
        for (int i = 0; i < copies.Count; i++)
            if (copies[i].Ordinal >= 0 && choice.Consider(paths[copies[i].Ordinal], i))
                break;
        return copies[choice.Choice ?? 0];
    }

    // DeclaresPath checks the player against the other valid declarations
    // of this path. Keep just those aliases for unkeyed search rows, in
    // catalogue order, without opening the catalogue once per exception.
    private static Dictionary<string, List<int>?>? Declarations(HvscPathList paths, CancellationToken cancel)
    {
        if (paths.Unkeyed.Length == 0 || paths.Unkeyed.Length == paths.Count)
            return null;
        var aliases = new Dictionary<string, List<int>?>(StringComparer.OrdinalIgnoreCase);
        foreach (int missing in paths.Unkeyed)
            aliases.TryAdd(paths[missing], null);
        int next = 0;
        for (int i = 0; i < paths.Count; i++)
        {
            cancel.ThrowIfCancellationRequested();
            if (next < paths.Unkeyed.Length && paths.Unkeyed[next] == i)
                next++;
            else if (aliases.TryGetValue(paths[i], out var rows))
                (rows ?? (aliases[paths[i]] = [])).Add(i);
        }
        return aliases;
    }

    internal static Func<int, byte[], Redirect?> VerifyPaths(string database, HvscPathList paths, CancellationToken cancel,
        bool unkeyedOnly = false)
    {
        UInt128[]? keys = unkeyedOnly ? paths.NamedKeys : null;
        SongIndex? index = keys is null ? ForPaths(database, paths, cancel) : null;
        var declarations = Declarations(paths, cancel);
        bool Matches(int row, UInt128 key)
        {
            if (keys is not null)
                return keys[row] == key;
            if (!index!.ByMd5.TryGetValue(key, out var first))
                return false;
            if (first.Ordinal == row)
                return true;
            if (index.Duplicates.TryGetValue(key, out var copies))
                foreach (var copy in copies)
                    if (copy.Ordinal == row)
                        return true;
            return false;
        }
        Redirect Unkeyed(int ordinal, UInt128 key, int original)
        {
            string path = paths[ordinal];
            string? matched = original < 0 ? null : paths[original];
            if (matched is not null && !path.Equals(matched, StringComparison.OrdinalIgnoreCase))
                return new Redirect(matched, key);
            if (declarations?[path] is { } rows)
                foreach (int row in rows)
                    if (!Matches(row, key))
                        return new Redirect(matched, key);
            return new Redirect(matched ?? path, key, PreferLocal: matched is not null);
        }
        return (ordinal, bytes) =>
        {
            Span<byte> digest = stackalloc byte[16];
            try { MD5.HashData(bytes, digest); }
            catch (Exception ex) when (ex is CryptographicException or PlatformNotSupportedException) { return null; }
            UInt128 key = BinaryPrimitives.ReadUInt128BigEndian(digest);
            if (index is null)
            {
                // Skip undeclared rows even for the valid all-zero key.
                var choice = new PreferredCopy(paths[ordinal]);
                int match = -1;
                for (int row = Array.IndexOf(keys!, key); row >= 0; row = Array.IndexOf(keys!, key, row + 1))
                {
                    if (key == 0 && Array.BinarySearch(paths.Unkeyed, row) >= 0)
                        continue;
                    if (match < 0)
                        match = row;
                    if (choice.Consider(paths[row], row))
                        break;
                }
                return Unkeyed(ordinal, key, choice.Choice ?? match);
            }
            bool declared = index.HasKey[ordinal];
            if (!index.ByMd5.TryGetValue(key, out var first))
                return declared ? new Redirect(null, key) : Unkeyed(ordinal, key, -1);
            if (first.Ordinal == ordinal)
                return null;
            if (index.Duplicates.TryGetValue(key, out var copies))
                first = Preferred(paths, copies, paths[ordinal]);
            if (first.Ordinal == ordinal)
                return null;
            int original = index.FirstPath(key, first);
            if (!declared)
                return Unkeyed(ordinal, key, original);
            return new Redirect(original < 0 ? null : paths[original], key);
        };
    }

    // With an actual digest, report only conflicting declarations. A pathless
    // hit cannot override a different file explicitly listed at this path.
    internal static bool DeclaresPath(string database, string path, string? exceptKey = null)
    {
        string folder = path[..(path.LastIndexOf('/') + 1)];
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { path[folder.Length..] };
        bool exact = false, conflict = false;
        foreach (var row in SongLengthsIn(database, folder, selectNames: _ => names))
        {
            int at = row.Line.IndexOf('=');
            if (at <= 0 || !row.Path.Equals(path, StringComparison.OrdinalIgnoreCase))
                continue;
            string key = row.Line[..at].Trim();
            if (!SongLengthDatabase.IsMd5(key))
                continue;
            bool different = !key.Equals(exceptKey, StringComparison.OrdinalIgnoreCase);
            if (row.Path == path)
            {
                if (different)
                    return true;
                exact = true;
            }
            conflict |= different;
        }
        return !exact && conflict;
    }

    // Reuse the indexed comments and hashes for STIL joins. Walk in document
    // order, including duplicates. Never decode all the duration lines again.
    internal static IEnumerable<(int Row, string Path, UInt128? Key)> Identities(string database, CancellationToken cancel,
        HvscPathList? paths = null)
    {
        paths ??= CurrentPaths(database, cancel);
        SongIndex index = ForPaths(database, paths, cancel);
        UInt128[] keys = ArrayPool<UInt128>.Shared.Rent(paths.Count);
        try
        {
            foreach (var (key, entry) in index.ByMd5)
            {
                cancel.ThrowIfCancellationRequested();
                if (entry.Ordinal >= 0)
                    keys[entry.Ordinal] = key;
            }
            foreach (var (key, copies) in index.Duplicates)
            {
                foreach (var copy in copies)
                {
                    cancel.ThrowIfCancellationRequested();
                    if (copy.Ordinal >= 0)
                        keys[copy.Ordinal] = key;
                }
            }
            for (int i = 0; i < paths.Count; i++)
            {
                cancel.ThrowIfCancellationRequested();
                yield return (i, paths[i], index.HasKey[i] ? keys[i] : null);
            }
        }
        finally
        {
            ArrayPool<UInt128>.Shared.Return(keys);
        }
    }

    // Share one immutable snapshot per catalogue pair for a large listing.
    // Probe its offsets in memory without copying all matching hashes into
    // a separate set (or reopening a database for every row).
    internal static Func<UInt128, bool> StilIdentities(string database, HvscPathMap<long> headers, CancellationToken cancel)
    {
        HvscPathList paths = CurrentPaths(database, cancel);
        SongIndex index = ForPaths(database, paths, cancel);
        return hash => index.ByMd5.TryGetValue(hash, out var row)
            && index.FirstPath(hash, row) is >= 0 and var ordinal
            && headers.TryGetValue(paths[ordinal], out _, out string? matched)
            && paths.Names?.Allows(paths[ordinal], matched, hash) != false;
    }

    private static HvscPathList ListPaths(byte[] bytes, CancellationToken cancel)
    {
        var paths = new List<string>(bytes.Length / 85);
        List<int>? unkeyed = null;
        int pending = -1;
        foreach ((int start, int length) in Lines(bytes))
        {
            cancel.ThrowIfCancellationRequested();
            ReadOnlySpan<byte> line = TrimLatin1(bytes.AsSpan(start, length));
            if (line.IsEmpty)
                continue;
            if (line[0] == (byte)';')
            {
                ReadOnlySpan<byte> comment = TrimLatin1(line[1..]);
                if (comment is not [(byte)'/', ..])
                    continue;
                if (pending >= 0)
                    (unkeyed ??= []).Add(pending);
                pending = paths.Count;
                paths.Add(SidCharset.HvscDocuments.GetString(comment));
            }
            else if (pending >= 0)
            {
                if (!TryKey(line, out _))
                    (unkeyed ??= []).Add(pending);
                pending = -1;
            }
        }
        if (pending >= 0)
            (unkeyed ??= []).Add(pending);
        var seen = new HashSet<string>(paths.Count, StringComparer.OrdinalIgnoreCase);
        HashSet<string>? repeated = null;
        foreach (string path in paths)
            if (!seen.Add(path))
                (repeated ??= new(StringComparer.OrdinalIgnoreCase)).Add(path);
        int[] missing = unkeyed?.ToArray() ?? [];
        UInt128[]? keys = missing.Length is > 0 and <= 64 ? NamedKeys(bytes, paths.Count, cancel) : null;
        HvscPathList.Collisions? names = null;
        if (repeated is not null)
        {
            var declared = keys ?? NamedKeys(bytes, paths.Count, cancel);
            var keyed = new Dictionary<string, UInt128?>(StringComparer.Ordinal);
            var exact = new HashSet<string>(StringComparer.Ordinal);
            List<int> extra = [];
            for (int i = 0; i < paths.Count; i++)
            {
                if (!repeated.Contains(paths[i]))
                    continue;
                if (!exact.Add(paths[i]))
                    extra.Add(i);
                if (Array.BinarySearch(missing, i) < 0 && !keyed.TryAdd(paths[i], declared[i])
                    && keyed[paths[i]] != declared[i])
                    keyed[paths[i]] = null; // No one key can confirm a differently spelled STIL header.
            }
            names = new(keyed);
            foreach (int i in extra)
            {
                names.Repeated.Add(paths[i]);
                names.ExtraRows.Add(i);
            }
        }
        return new HvscPathList([.. paths])
        {
            CatalogueId = Convert.ToHexString(SHA256.HashData(bytes)),
            Unkeyed = missing,
            NamedKeys = keys,
            Names = names
        };
    }

    // Only with sparse missing declarations or repeated names. Use these same
    // bytes, retaining neither the file nor the offsets of all the lengths.
    private static UInt128[] NamedKeys(byte[] bytes, int count, CancellationToken cancel)
    {
        var keys = new UInt128[count];
        int ordinal = -1;
        bool pending = false;
        foreach ((int start, int length) in Lines(bytes))
        {
            cancel.ThrowIfCancellationRequested();
            ReadOnlySpan<byte> line = TrimLatin1(bytes.AsSpan(start, length));
            if (line.IsEmpty)
                continue;
            if (line[0] == (byte)';')
            {
                if (TrimLatin1(line[1..]) is [(byte)'/', ..])
                {
                    ordinal++;
                    pending = true;
                }
            }
            else if (pending)
            {
                if (TryKey(line, out UInt128 key))
                    keys[ordinal] = key;
                pending = false;
            }
        }
        return keys;
    }

    private static bool TryKey(ReadOnlySpan<byte> line, out UInt128 value)
    {
        value = 0;
        int separator = line.IndexOf((byte)'=');
        if (separator <= 0)
            return false;
        ReadOnlySpan<byte> key = TrimLatin1(line[..separator]);
        return key.Length == 32
            && UInt128.TryParse(key, NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out value);
    }

    // A listing may look up a hundred foreign identities in parallel. Sample
    // once per immutable index and block. An invalidation replaces the sample
    // object even when the new catalogue has the same size and timestamp.
    internal sealed class LookupBatch
    {
        private readonly Dictionary<string, Sample> _checked = new(StringComparer.Ordinal);

        internal bool Matches(string path, Sample sample)
        {
            lock (_checked)
            {
                if (_checked.TryGetValue(path, out var previous) && ReferenceEquals(previous, sample))
                    return true;
                if (!sample.Matches(path))
                    return false;
                _checked[path] = sample;
                return true;
            }
        }
    }

    /// <summary>
    /// The entry for whichever of <paramref name="md5Keys"/> comes first in the file,
    /// as the line, the matched key and the HVSC path from the comment before it.
    /// </summary>
    public static (string Line, string? HvscPath)? FindSongLengthLine(string databasePath, IEnumerable<string> md5Keys,
        string? preferredPath = null, LookupBatch? batch = null)
    {
        // The input can be a single-pass enumerable. Retain the requested keys
        // across the one retry allowed if the file changed under our offsets.
        string[] keys = md5Keys as string[] ?? [.. md5Keys];
        for (int attempt = 0; attempt < 2; attempt++)
        {
            var cached = SongLengths.GetEntry(databasePath, default);
            var index = cached.Value.ByMd5;
            SongLengthEntry? first = null;
            string? expected = null;
            UInt128 selected = default;
            foreach (string key in keys)
            {
                if (key.Length == 32 && UInt128.TryParse(key, NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out UInt128 value)
                    && index.TryGetValue(value, out SongLengthEntry entry)
                    && (first is null || entry.Line < first.Value.Line))
                {
                    first = entry;
                    expected = key;
                    selected = value;
                }
            }
            if (first is not SongLengthEntry found)
            {
                if (attempt != 0 || (batch?.Matches(databasePath, cached.Edges) ?? cached.Edges.Matches(databasePath)))
                    return null;
                Invalidate();
                continue;
            }

            // Preserve first-match semantics for ordinary lookups and
            // renamed copies. A duplicate with its own local row takes
            // precedence for a file actually at that catalogue path.
            string? fallbackPath = null;
            if ((preferredPath is not null || found.Ordinal < 0) && cached.Value.Duplicates.TryGetValue(selected, out var copies))
            {
                HvscPathList paths = CurrentPaths(databasePath);
                if (paths.CatalogueId != cached.Value.CatalogueId)
                {
                    Invalidate();
                    continue;
                }
                fallbackPath = paths[cached.Value.FirstPath(selected, found)];
                if (preferredPath is not null)
                    found = Preferred(paths, copies, preferredPath);
            }
            // A new preferred copy can leave the old hit intact at its
            // original offset, even with unchanged size and timestamp.
            if (ReadSongLength(databasePath, found, expected!) is { } hit
                && ((preferredPath is not null && preferredPath == hit.HvscPath)
                    || (batch?.Matches(databasePath, cached.Edges) ?? cached.Edges.Matches(databasePath))))
                return (hit.Line, hit.HvscPath ?? fallbackPath);
            Invalidate();
        }
        return null;
    }

    private static (string Line, string? HvscPath)? ReadSongLength(string path, SongLengthEntry entry, string expected)
    {
        // Read comment and data in one pass on one handle. Two opens can
        // straddle a replacement, even one keeping the same size and timestamp.
        using var reader = OpenAt(path, entry.PathComment >= 0 ? entry.PathComment : entry.Line);
        string? hvscPath = null;
        if (entry.PathComment >= 0)
        {
            if (reader.ReadLine()?.Trim() is not [';', ..] comment)
                return null;
            hvscPath = comment[1..].Trim();
            if (!hvscPath.StartsWith('/'))
                return null;
        }

        string? line;
        do
        {
            line = reader.ReadLine()?.Trim();
            if (line is [';', ..] && line.AsSpan(1).TrimStart().StartsWith('/'))
                return null; // a different path now occupies this range
        }
        while (line is "" or [';', ..]);
        int separator = line?.IndexOf('=') ?? -1;
        if (line is null || separator <= 0
            || !line.AsSpan(0, separator).Trim().Equals(expected, StringComparison.OrdinalIgnoreCase))
            return null;
        return (line, hvscPath);
    }

    /// <summary>
    /// The lines of the STIL entry headed <paramref name="header"/>, header line
    /// included, without the blank lines that separate entries. Empty when there
    /// is no such entry.
    /// </summary>
    public static List<string> FindStilEntry(string stilPath, string header)
    {
        for (int attempt = 0; attempt < 2; attempt++)
        {
            if (header.Length == 0)
                break;
            var index = StilHeaders.GetEntry(stilPath, default);
            if (!index.Value.TryGetValue(header, out long offset, out string? matched))
            {
                if (attempt != 0 || index.Edges.Matches(stilPath))
                    break;
                Invalidate();
                continue;
            }

            using var reader = OpenAt(stilPath, offset);
            string? first = reader.ReadLine();
            if (first is null || first.TrimEnd() != matched
                || (header != matched && !index.Edges.Matches(stilPath)))
            {
                Invalidate();
                continue;
            }
            List<string> lines = [first];
            while (reader.ReadLine() is string line && !IsStilEntryBoundary(line))
                lines.Add(line);
            TrimTrailingBlankLines(lines);
            return lines;
        }
        return [];
    }

    /// <summary>Whether STIL has an entry headed <paramref name="header"/>, a tune's HVSC path.</summary>
    public static bool HasStilEntry(string stilPath, string header) => GetStilHeaders(stilPath, default).TryGetValue(header, out _);

    internal static HvscPathMap<long> GetStilHeaders(string stilPath, CancellationToken cancel)
    {
        var index = StilHeaders.GetEntry(stilPath, cancel);
        if (index.Edges.Matches(stilPath))
            return index.Value;
        Invalidate();
        return StilHeaders.Get(stilPath, cancel);
    }

    /// <summary>
    /// Read just the runs of a folder's entries. Some folders recur later in
    /// the file. Keep their original order, including case-only variations.
    /// </summary>
    public static List<(string Path, string Line)> SongLengthsIn(string songLengthsPath, string folder,
        CancellationToken cancel = default, Func<int, HashSet<string>?>? selectNames = null)
    {
        cancel.ThrowIfCancellationRequested();
        Cached<SongIndex> index = SongLengths.GetEntry(songLengthsPath, cancel);
        var found = new List<(string Path, string Line)>();
        // A replacement may move the end of a run without changing size
        // or time. Check this very handle before trusting even an absent folder.
        using var file = new FileStream(songLengthsPath, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete, bufferSize: 0);
        if (file.Length == index.Stamp.Length && index.Edges.Matches(file))
        {
            if (!index.Value.ByFolder.TryGetValue(folder, out var runs))
                return found;
            var wantedNames = selectNames?.Invoke(runs.Sum(run => run.Count));
            bool complete = true;
            // Catalogues can interleave directories line by line. Group nearby
            // runs into one read, but parse only the indexed slices, in order.
            for (int first = 0; first < runs.Count;)
            {
                cancel.ThrowIfCancellationRequested();
                int start = runs[first].Start;
                int end = start + runs[first].Length;
                int next = first + 1;
                while (next < runs.Count && runs[next].Start - end <= 4096
                    && runs[next].Start + runs[next].Length - start <= 64 * 1024)
                {
                    end = runs[next].Start + runs[next].Length;
                    next++;
                }
                file.Position = start;
                int length = end - start;
                byte[] bytes = ArrayPool<byte>.Shared.Rent(length);
                try
                {
                    if (file.ReadAtLeast(bytes.AsSpan(0, length), length, throwOnEndOfStream: false) != length)
                    {
                        complete = false;
                        break;
                    }
                    while (first < next)
                    {
                        FileRange run = runs[first++];
                        AddFolder(bytes.AsSpan(run.Start - start, run.Length), folder, wantedNames, found, cancel);
                    }
                }
                finally
                {
                    ArrayPool<byte>.Shared.Return(bytes);
                }
            }
            if (complete && FileStamp.Of(songLengthsPath) == index.Stamp && file.Length == index.Stamp.Length)
                return found;
        }

        // A replacement may have moved every offset while the file was opening.
        cancel.ThrowIfCancellationRequested();
        Invalidate();
        found.Clear();
        byte[] all = File.ReadAllBytes(songLengthsPath);
        AddFolder(all, folder, selectNames?.Invoke(int.MaxValue), found, cancel);
        return found;
    }

    private static void AddFolder(ReadOnlySpan<byte> bytes, string folder, HashSet<string>? wantedNames,
        List<(string Path, string Line)> found, CancellationToken cancel)
    {
        // A single unlisted file used to allocate both strings for every
        // neighbour. Filter on the Latin-1 text before retaining any strings.
        Span<char> name = stackalloc char[256];
        string? path = null;
        // Avoid allocating an iterator for every short run. Empty lines,
        // including the second half of a CRLF, are ignored below.
        foreach (Range range in bytes.SplitAny("\r\n"u8))
        {
            cancel.ThrowIfCancellationRequested();
            ReadOnlySpan<byte> line = TrimLatin1(bytes[range]);
            if (line.IsEmpty)
                continue;
            if (line[0] == (byte)';')
            {
                ReadOnlySpan<byte> comment = TrimLatin1(line[1..]);
                if (comment is not [(byte)'/', ..])
                    continue;
                path = null;
                if (comment.Length > folder.Length && comment.LastIndexOf((byte)'/') == folder.Length - 1)
                {
                    if (wantedNames is not null)
                    {
                        ReadOnlySpan<byte> leaf = comment[folder.Length..];
                        if (leaf.Length <= name.Length)
                        {
                            int n = SidCharset.HvscDocuments.GetChars(leaf, name);
                            if (!wantedNames.GetAlternateLookup<ReadOnlySpan<char>>().Contains(name[..n]))
                                continue;
                        }
                        else if (!wantedNames.Contains(SidCharset.HvscDocuments.GetString(leaf)))
                            continue;
                    }
                    string candidate = SidCharset.HvscDocuments.GetString(comment);
                    if (candidate.StartsWith(folder, StringComparison.OrdinalIgnoreCase))
                        path = candidate;
                }
            }
            else if (path is not null)
            {
                if (line.Contains((byte)'='))
                    found.Add((path, SidCharset.HvscDocuments.GetString(line)));
                path = null;
            }
        }
    }

    /// <summary>Every tune's HVSC path and "md5=lengths" line.</summary>
    public static IEnumerable<(string Path, string Line)> SongLengthsIn(byte[] songLengths)
    {
        string? path = null;
        foreach ((int start, int length) in Lines(songLengths))
        {
            string line = SidCharset.HvscDocuments.GetString(TrimLatin1(songLengths.AsSpan(start, length)));
            if (line.StartsWith(';'))
            {
                string comment = line[1..].Trim();
                if (comment.StartsWith('/'))
                    path = comment;
            }
            else if (path is not null && line.Length > 0)
            {
                if (line.Contains('='))
                    yield return (path, line);
                path = null;
            }
        }
    }

    /// <summary>
    /// Whether a STIL line ends the entry before it: the next entry's header, or
    /// a section banner such as "### /DEMOS/A-F ####". Only those start with '/'
    /// or '#' in column 0; fields and their continuations are indented or start
    /// with a field name, and subtune blocks with "(#". Stopping at headers alone
    /// read the next folder's banner into the last tune of every folder, 1528
    /// tunes in STIL v85, and the info screen showed it as part of their text.
    /// </summary>
    internal static bool IsStilEntryBoundary(string line) => line.StartsWith('/') || line.StartsWith('#');

    internal static void TrimTrailingBlankLines(List<string> lines)
    {
        while (lines.Count > 1 && string.IsNullOrWhiteSpace(lines[^1]))
            lines.RemoveAt(lines.Count - 1);
    }

    private static StreamReader OpenAt(string path, long offset)
    {
        var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete, bufferSize: 4096);
        stream.Seek(offset, SeekOrigin.Begin);
        return new StreamReader(stream, SidCharset.HvscDocuments, detectEncodingFromByteOrderMarks: false);
    }

    private static SongIndex IndexSongLengths(byte[] bytes, CancellationToken cancel)
    {
        // The bytes are scanned in place, ISO-8859-1 being one byte per character:
        // decoding every line first, and a substring per path comment, allocates
        // about 40 MB to keep 4. Sized for about one entry per 85 bytes, path
        // comments included, instead of fourteen doublings.
        var entries = new Dictionary<UInt128, SongLengthEntry>(bytes.Length / 85);
        var folders = new Dictionary<string, List<FileRange>>(StringComparer.OrdinalIgnoreCase);
        List<FileRange>? ranges = null;
        ReadOnlySpan<byte> previous = default;
        int runStart = 0, firstPath = 0;
        int pathComment = -1;
        var hasKey = new List<bool>(bytes.Length / 85);
        var duplicates = new Dictionary<UInt128, List<SongLengthEntry>>();
        foreach ((int start, int length) in Lines(bytes))
        {
            cancel.ThrowIfCancellationRequested();
            ReadOnlySpan<byte> line = TrimLatin1(bytes.AsSpan(start, length));
            if (line.IsEmpty)
                continue;

            // Notes can intervene. Only a new path or a non-comment line
            // consumes the previous path, even if the data is malformed.
            if (line[0] == (byte)';')
            {
                ReadOnlySpan<byte> comment = TrimLatin1(line[1..]);
                if (comment is [(byte)'/', ..])
                {
                    pathComment = start;
                    hasKey.Add(false);
                    ReadOnlySpan<byte> folder = comment[..(comment.LastIndexOf((byte)'/') + 1)];
                    if (!folder.SequenceEqual(previous))
                    {
                        ranges?.Add(new FileRange(runStart, start - runStart, hasKey.Count - 1 - firstPath));
                        firstPath = hasKey.Count - 1;
                        string name = SidCharset.HvscDocuments.GetString(folder);
                        if (!folders.TryGetValue(name, out ranges))
                            folders.Add(name, ranges = []);
                        previous = folder;
                        runStart = start;
                    }
                }
                continue;
            }

            int thisPath = pathComment;
            pathComment = -1;

            // A key that is not an MD5 can never match one, so it is not indexed.
            // TryAdd keeps the first occurrence, as a top-down scan finds it.
            if (TryKey(line, out UInt128 value))
            {
                int ordinal = thisPath < 0 ? -1 : hasKey.Count - 1;
                var entry = new SongLengthEntry(start, thisPath, ordinal);
                if (ordinal >= 0)
                    hasKey[ordinal] = true;
                if (!entries.TryAdd(value, entry) && ordinal >= 0)
                {
                    if (!duplicates.TryGetValue(value, out var copies))
                        duplicates.Add(value, copies = [entries[value]]);
                    copies.Add(entry);
                }
            }
        }
        ranges?.Add(new FileRange(runStart, bytes.Length - runStart, hasKey.Count - firstPath));
        return new SongIndex(entries, folders, [.. hasKey], duplicates, Convert.ToHexString(SHA256.HashData(bytes)));
    }

    // A replacement may preserve size and timestamp. Hits already verify the
    // header at the stored offset. On misses and before listing a folder,
    // check the ends as well. Limit I/O to 4 KiB even for a multi-MB STIL.
    // Explicit rescans still cover in-place edits anywhere in the file.
    internal sealed record Sample(byte[] Head, byte[] Tail)
    {
        private const int Size = 2048;

        public static Sample From(byte[] bytes)
        {
            int head = Math.Min(bytes.Length, Size);
            return new Sample(bytes[..head], bytes[Math.Max(head, bytes.Length - Size)..]);
        }

        public static Sample Read(string path)
        {
            using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete, 0);
            byte[] head = new byte[Math.Min(file.Length, Size)];
            byte[] tail = new byte[Math.Min(file.Length - head.Length, Size)];
            file.ReadExactly(head);
            if (tail.Length > 0)
            {
                file.Seek(-tail.Length, SeekOrigin.End);
                file.ReadExactly(tail);
            }
            return new Sample(head, tail);
        }

        public bool Matches(string path)
        {
            using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete, bufferSize: 0);
            return Matches(file);
        }

        public bool Matches(FileStream file)
        {
            Span<byte> data = stackalloc byte[Size];
            if (file.ReadAtLeast(data[..Head.Length], Head.Length, throwOnEndOfStream: false) != Head.Length
                || !data[..Head.Length].SequenceEqual(Head) || file.Length < Head.Length + Tail.Length)
                return false;
            if (Tail.Length == 0)
                return true;
            file.Seek(-Tail.Length, SeekOrigin.End);
            return file.ReadAtLeast(data[..Tail.Length], Tail.Length, throwOnEndOfStream: false) == Tail.Length
                && data[..Tail.Length].SequenceEqual(Tail);
        }
    }

    /// <summary>Where each STIL entry starts, by its header. Only the headers are decoded.</summary>
    private static HvscPathMap<long> IndexStil(byte[] bytes, CancellationToken cancel)
    {
        var headers = new Dictionary<string, long>(bytes.Length / 200, StringComparer.Ordinal);
        foreach ((int start, int length) in Lines(bytes))
        {
            cancel.ThrowIfCancellationRequested();
            if (length > 0 && bytes[start] == (byte)'/')
                headers.TryAdd(SidCharset.HvscDocuments.GetString(TrimLatin1(bytes.AsSpan(start, length))), start);
        }
        return new HvscPathMap<long>(headers);
    }

    /// <summary>Each line's start and length in <paramref name="bytes"/>, split the way StreamReader.ReadLine splits.</summary>
    private static IEnumerable<(int Start, int Length)> Lines(byte[] bytes)
    {
        int end = bytes.Length;
        int start = 0;
        for (int i = 0; i < end; i++)
        {
            byte b = bytes[i];
            if (b != (byte)'\n' && b != (byte)'\r')
                continue;

            yield return (start, i - start);
            if (b == (byte)'\r' && i + 1 < end && bytes[i + 1] == (byte)'\n')
                i++;
            start = i + 1;
        }

        if (start < end)
            yield return (start, end - start);
    }

    /// <summary>
    /// <paramref name="text"/> without the whitespace string.Trim removes, for
    /// ISO-8859-1 text, in which every byte is the character of the same number.
    /// </summary>
    private static ReadOnlySpan<byte> TrimLatin1(ReadOnlySpan<byte> text)
    {
        static bool IsSpace(byte b) => b is >= 0x09 and <= 0x0D or 0x20 or 0x85 or 0xA0;

        int start = 0, end = text.Length;
        while (start < end && IsSpace(text[start]))
            start++;
        while (end > start && IsSpace(text[end - 1]))
            end--;
        return text[start..end];
    }
}
