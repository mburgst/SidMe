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

    private readonly record struct FileRange(int Start, int Length);
    private sealed record SongIndex(Dictionary<UInt128, SongLengthEntry> ByMd5, Dictionary<string, List<FileRange>> ByFolder, bool[] HasKey);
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

    // Reading a SID for the index already brings all its bytes into memory.
    // Reconcile changed titles with the catalogue without opening it per row.
    internal static Func<int, byte[], string> VerifyPaths(string database, HvscPathList paths, CancellationToken cancel)
    {
        SongIndex index = SongLengths.Get(database, cancel);
        if (index.HasKey.Length != paths.Count)
            throw new IOException("Songlengths.md5 changed while the search was loading.");

        return (ordinal, bytes) =>
        {
            // Path-only catalogues and duplicate hashes cannot disprove the path.
            if (!index.HasKey[ordinal])
                return paths[ordinal];
            Span<byte> digest = stackalloc byte[16];
            try { MD5.HashData(bytes, digest); }
            catch (Exception ex) when (ex is CryptographicException or PlatformNotSupportedException) { return paths[ordinal]; }
            return index.ByMd5.TryGetValue(BinaryPrimitives.ReadUInt128BigEndian(digest), out var entry) && entry.Ordinal >= 0
                ? paths[entry.Ordinal] : string.Empty;
        };
    }

    internal static bool DeclaresPath(string database, string path)
    {
        string folder = path[..(path.LastIndexOf('/') + 1)];
        foreach (var row in SongLengthsIn(database, folder))
        {
            int at = row.Line.IndexOf('=');
            if (at > 0 && row.Path.Equals(path, StringComparison.OrdinalIgnoreCase)
                && SongLengthDatabase.IsMd5(row.Line[..at].Trim()))
                return true;
        }
        return false;
    }

    // One in-memory join per pair of catalogues in a listing. Never look up
    // an unrelated STIL entry just because its file name happens to match.
    internal static HashSet<UInt128> StilIdentities(string database, HvscPathMap<long> headers, CancellationToken cancel)
    {
        SongIndex index = SongLengths.Get(database, cancel);
        HvscPathList paths = GetPathList(database, cancel);
        var hashes = new HashSet<UInt128>();
        foreach ((UInt128 hash, SongLengthEntry row) in index.ByMd5)
        {
            cancel.ThrowIfCancellationRequested();
            if ((uint)row.Ordinal < (uint)paths.Count && headers.TryGetValue(paths[row.Ordinal], out _))
                hashes.Add(hash);
        }
        return hashes;
    }

    private static HvscPathList ListPaths(byte[] bytes, CancellationToken cancel)
    {
        var paths = new List<string>(bytes.Length / 85);
        foreach ((int start, int length) in Lines(bytes))
        {
            cancel.ThrowIfCancellationRequested();
            ReadOnlySpan<byte> line = TrimLatin1(bytes.AsSpan(start, length));
            if (line.IsEmpty || line[0] != (byte)';')
                continue;

            ReadOnlySpan<byte> comment = TrimLatin1(line[1..]);
            if (comment is [(byte)'/', ..])
                paths.Add(SidCharset.HvscDocuments.GetString(comment));
        }
        return new HvscPathList([.. paths]);
    }

    /// <summary>
    /// The entry for whichever of <paramref name="md5Keys"/> comes first in the file,
    /// as the line, the matched key and the HVSC path from the comment before it.
    /// </summary>
    public static (string Line, string? HvscPath)? FindSongLengthLine(string databasePath, IEnumerable<string> md5Keys)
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
            foreach (string key in keys)
            {
                if (key.Length == 32 && UInt128.TryParse(key, NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out UInt128 value)
                    && index.TryGetValue(value, out SongLengthEntry entry)
                    && (first is null || entry.Line < first.Value.Line))
                {
                    first = entry;
                    expected = key;
                }
            }
            if (first is not SongLengthEntry found)
            {
                if (attempt != 0 || cached.Edges.Matches(databasePath))
                    return null;
                Invalidate();
                continue;
            }

            if (ReadSongLength(databasePath, found, expected!) is { } hit)
                return hit;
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
            if (first is null || first.TrimEnd() != matched)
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
    public static List<(string Path, string Line)> SongLengthsIn(string songLengthsPath, string folder, CancellationToken cancel = default)
    {
        cancel.ThrowIfCancellationRequested();
        Cached<SongIndex> index = SongLengths.GetEntry(songLengthsPath, cancel);
        var found = new List<(string Path, string Line)>();
        if (!index.Value.ByFolder.TryGetValue(folder, out var runs))
            return found;

        using var file = new FileStream(songLengthsPath, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete, bufferSize: 0);
        if (file.Length == index.Stamp.Length)
        {
            bool complete = true;
            foreach (FileRange run in runs)
            {
                cancel.ThrowIfCancellationRequested();
                file.Position = run.Start;
                byte[] bytes = new byte[run.Length];
                if (file.ReadAtLeast(bytes, bytes.Length, throwOnEndOfStream: false) != bytes.Length)
                {
                    complete = false;
                    break;
                }
                AddFolder(bytes, folder, found, cancel);
            }
            if (complete && FileStamp.Of(songLengthsPath) == index.Stamp && file.Length == index.Stamp.Length)
                return found;
        }

        // A replacement may have moved every offset while the file was opening.
        cancel.ThrowIfCancellationRequested();
        found.Clear();
        AddFolder(File.ReadAllBytes(songLengthsPath), folder, found, cancel);
        return found;
    }

    private static void AddFolder(byte[] bytes, string folder, List<(string Path, string Line)> found, CancellationToken cancel)
    {
        string? path = null;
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
                path = null;
                if (comment.Length > folder.Length && comment.LastIndexOf((byte)'/') == folder.Length - 1)
                {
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
        int runStart = 0;
        int pathComment = -1;
        var hasKey = new List<bool>(bytes.Length / 85);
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
                        ranges?.Add(new FileRange(runStart, start - runStart));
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
            int separator = line.IndexOf((byte)'=');
            if (separator <= 0)
                continue;

            // A key that is not an MD5 can never match one, so it is not indexed.
            // TryAdd keeps the first occurrence, as a top-down scan finds it.
            ReadOnlySpan<byte> key = TrimLatin1(line[..separator]);
            if (key.Length == 32
                && UInt128.TryParse(key, NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out UInt128 value))
            {
                int ordinal = thisPath < 0 ? -1 : hasKey.Count - 1;
                if (entries.TryAdd(value, new SongLengthEntry(start, thisPath, ordinal)) && ordinal >= 0)
                    hasKey[ordinal] = true;
            }
        }
        ranges?.Add(new FileRange(runStart, bytes.Length - runStart));
        return new SongIndex(entries, folders, [.. hasKey]);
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
        int start = 0;
        for (int i = 0; i < bytes.Length; i++)
        {
            byte b = bytes[i];
            if (b != (byte)'\n' && b != (byte)'\r')
                continue;

            yield return (start, i - start);
            if (b == (byte)'\r' && i + 1 < bytes.Length && bytes[i + 1] == (byte)'\n')
                i++;
            start = i + 1;
        }

        if (start < bytes.Length)
            yield return (start, bytes.Length - start);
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
