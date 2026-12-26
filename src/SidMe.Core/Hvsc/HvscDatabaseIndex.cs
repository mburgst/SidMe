using System.Globalization;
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
    private readonly record struct SongLengthEntry(long Line, long PathComment);

    /// <summary>
    /// What is made of a file's bytes, kept until the file's size or timestamp changes.
    /// One is built at a time: a load that arrives while the background prewarm builds
    /// an index waits for it instead of reading the file a second time.
    /// </summary>
    private sealed class PerFile<T>(Func<byte[], T> build) where T : class
    {
        private readonly Lock _gate = new();
        private readonly Dictionary<string, (FileStamp Stamp, T Value)> _built = new(StringComparer.Ordinal);

        public T Get(string path)
        {
            FileStamp stamp = FileStamp.Of(path);
            if (Built(path, stamp) is T ready)
                return ready;

            lock (BuildGate)
            {
                if (Built(path, stamp) is T meanwhile)
                    return meanwhile;

                T value = build(File.ReadAllBytes(path));
                lock (_gate)
                    _built[path] = (stamp, value);
                return value;
            }
        }

        public bool IsBuilt(string path) => Built(path, FileStamp.Of(path)) is not null;

        private T? Built(string path, FileStamp stamp)
        {
            lock (_gate)
                return _built.TryGetValue(path, out (FileStamp Stamp, T Value) found) && found.Stamp == stamp ? found.Value : null;
        }
    }

    private static readonly Lock BuildGate = new();
    private static readonly PerFile<Dictionary<UInt128, SongLengthEntry>> SongLengths = new(IndexSongLengths);
    private static readonly PerFile<Dictionary<string, long>> StilHeaders = new(IndexStil);
    private static readonly PerFile<HvscPathList> PathLists = new(ListPaths);

    /// <summary>
    /// Builds the indexes of the databases a tune under <paramref name="configuredRoot"/>
    /// would be looked up in, on a thread-pool thread, so the first load does not
    /// wait for them. Never throws: the load that needs them reports a failure.
    /// </summary>
    public static void PrewarmInBackground(string? configuredRoot)
    {
        if (string.IsNullOrWhiteSpace(configuredRoot))
            return;

        _ = Task.Run(() =>
        {
            try
            {
                (string? songLengths, string? stil) = HvscCollection.ConfiguredDatabases(configuredRoot);
                if (songLengths is not null)
                    SongLengths.Get(songLengths);
                if (stil is not null)
                    StilHeaders.Get(stil);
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
    public static HvscPathList GetPathList(string songLengthsPath) => PathLists.Get(songLengthsPath);

    private static HvscPathList ListPaths(byte[] bytes)
    {
        var paths = new List<string>(bytes.Length / 85);
        foreach ((int start, int length) in Lines(bytes))
        {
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
        Dictionary<UInt128, SongLengthEntry> index = SongLengths.Get(databasePath);

        SongLengthEntry? first = null;
        foreach (string key in md5Keys)
        {
            if (UInt128.TryParse(key, NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out UInt128 value)
                && index.TryGetValue(value, out SongLengthEntry entry)
                && (first is null || entry.Line < first.Value.Line))
            {
                first = entry;
            }
        }

        if (first is not SongLengthEntry found)
            return null;

        using var reader = OpenAt(databasePath, found.Line);
        string line = (reader.ReadLine() ?? string.Empty).Trim();

        string? hvscPath = null;
        if (found.PathComment >= 0)
        {
            using var commentReader = OpenAt(databasePath, found.PathComment);
            hvscPath = (commentReader.ReadLine() ?? string.Empty).Trim()[1..].Trim();
        }

        return (line, hvscPath);
    }

    /// <summary>
    /// The lines of the STIL entry headed <paramref name="header"/>, header line
    /// included, without the blank lines that separate entries. Empty when there
    /// is no such entry.
    /// </summary>
    public static List<string> FindStilEntry(string stilPath, string header)
    {
        List<string> lines = new();
        if (header.Length == 0 || !StilHeaders.Get(stilPath).TryGetValue(header, out long offset))
            return lines;

        using var reader = OpenAt(stilPath, offset);
        string? line = reader.ReadLine();
        while (line is not null)
        {
            lines.Add(line);
            line = reader.ReadLine();
            if (line is not null && IsStilEntryBoundary(line))
                break;
        }

        TrimTrailingBlankLines(lines);
        return lines;
    }

    /// <summary>Whether STIL has an entry headed <paramref name="header"/>, a tune's HVSC path.</summary>
    public static bool HasStilEntry(string stilPath, string header) => StilHeaders.Get(stilPath).ContainsKey(header);

    /// <summary>
    /// The "md5=lengths" line of every tune directly in <paramref name="folder"/>, an
    /// HVSC path with a slash at the end. One pass over the file, a few milliseconds
    /// on a local disk, so nothing is kept for it.
    /// </summary>
    public static List<(string Path, string Line)> SongLengthsIn(string songLengthsPath, string folder)
    {
        byte[] wanted = SidCharset.HvscDocuments.GetBytes(folder);
        byte[] bytes = File.ReadAllBytes(songLengthsPath);
        var found = new List<(string Path, string Line)>();
        string? path = null;
        foreach ((int start, int length) in Lines(bytes))
        {
            ReadOnlySpan<byte> line = TrimLatin1(bytes.AsSpan(start, length));
            if (line.IsEmpty)
                continue;
            if (line[0] == (byte)';')
            {
                ReadOnlySpan<byte> comment = TrimLatin1(line[1..]);
                path = comment.Length > wanted.Length
                    && System.Text.Ascii.EqualsIgnoreCase(comment[..wanted.Length], wanted)
                    && comment[wanted.Length..].IndexOf((byte)'/') < 0
                    ? SidCharset.HvscDocuments.GetString(comment) : null;
            }
            else if (path is not null)
            {
                found.Add((path, SidCharset.HvscDocuments.GetString(line)));
                path = null;
            }
        }
        return found;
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
                path = line[1..].Trim();
            }
            else if (path is not null && line.Length > 0)
            {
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
        var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, bufferSize: 4096);
        stream.Seek(offset, SeekOrigin.Begin);
        return new StreamReader(stream, SidCharset.HvscDocuments, detectEncodingFromByteOrderMarks: false);
    }

    private static Dictionary<UInt128, SongLengthEntry> IndexSongLengths(byte[] bytes)
    {
        // The bytes are scanned in place, ISO-8859-1 being one byte per character:
        // decoding every line first, and a substring per path comment, allocates
        // about 40 MB to keep 4. Sized for about one entry per 85 bytes, path
        // comments included, instead of fourteen doublings.
        var entries = new Dictionary<UInt128, SongLengthEntry>(bytes.Length / 85);
        long pathComment = -1;
        foreach ((int start, int length) in Lines(bytes))
        {
            ReadOnlySpan<byte> line = TrimLatin1(bytes.AsSpan(start, length));
            if (line.IsEmpty || line[0] == (byte)'[')
                continue;

            if (line[0] == (byte)';')
            {
                if (TrimLatin1(line[1..]) is [(byte)'/', ..])
                    pathComment = start;
                continue;
            }

            int separator = line.IndexOf((byte)'=');
            if (separator <= 0)
                continue;

            // A key that is not an MD5 can never match one, so it is not indexed.
            // TryAdd keeps the first occurrence, as a top-down scan finds it.
            ReadOnlySpan<byte> key = TrimLatin1(line[..separator]);
            if (key.Length == 32
                && UInt128.TryParse(key, NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out UInt128 value))
            {
                entries.TryAdd(value, new SongLengthEntry(start, pathComment));
            }
        }
        return entries;
    }

    /// <summary>Where each STIL entry starts, by its header. Only the headers are kept, so only they are decoded.</summary>
    private static Dictionary<string, long> IndexStil(byte[] bytes)
    {
        var headers = new Dictionary<string, long>(bytes.Length / 200, StringComparer.OrdinalIgnoreCase);
        foreach ((int start, int length) in Lines(bytes))
        {
            if (length > 0 && bytes[start] == (byte)'/')
                headers.TryAdd(SidCharset.HvscDocuments.GetString(TrimLatin1(bytes.AsSpan(start, length))), start);
        }
        return headers;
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
