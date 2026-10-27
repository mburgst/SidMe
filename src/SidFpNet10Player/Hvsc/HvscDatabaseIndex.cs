using System.Globalization;
using SidFpNet10Player.Text;

namespace SidFpNet10Player.Hvsc;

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

    private sealed record SongLengthsIndex(FileStamp Stamp, Dictionary<UInt128, SongLengthEntry> Entries);
    private sealed record StilIndex(FileStamp Stamp, Dictionary<string, long> Headers);

    private static readonly Lock Gate = new();
    private static readonly Dictionary<string, SongLengthsIndex> SongLengthIndexes = new(StringComparer.Ordinal);
    private static readonly Dictionary<string, StilIndex> StilIndexes = new(StringComparer.Ordinal);

    /// <summary>
    /// The entry for whichever of <paramref name="md5Keys"/> comes first in the file,
    /// as the line, the matched key and the HVSC path from the comment before it.
    /// </summary>
    public static (string Line, string? HvscPath)? FindSongLengthLine(string databasePath, IEnumerable<string> md5Keys)
    {
        SongLengthsIndex index = GetSongLengths(databasePath);

        SongLengthEntry? first = null;
        foreach (string key in md5Keys)
        {
            if (UInt128.TryParse(key, NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out UInt128 value)
                && index.Entries.TryGetValue(value, out SongLengthEntry entry)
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
        if (header.Length == 0 || !GetStil(stilPath).Headers.TryGetValue(header, out long offset))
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

    private static SongLengthsIndex GetSongLengths(string path)
    {
        FileStamp stamp = FileStamp.Of(path);
        lock (Gate)
        {
            if (SongLengthIndexes.TryGetValue(path, out SongLengthsIndex? cached) && cached.Stamp == stamp)
                return cached;
        }

        // Built outside the lock: it is the slow part, and two builds of the same
        // file at once are merely redundant.
        var entries = new Dictionary<UInt128, SongLengthEntry>();
        long pathComment = -1;
        foreach ((long offset, string raw) in ReadLinesWithOffsets(path))
        {
            string line = raw.Trim();
            if (line.Length == 0 || line.StartsWith('['))
                continue;

            if (line.StartsWith(';'))
            {
                if (line[1..].TrimStart().StartsWith('/'))
                    pathComment = offset;
                continue;
            }

            int separator = line.IndexOf('=');
            if (separator <= 0)
                continue;

            // A key that is not an MD5 can never match one, so it is not indexed.
            // TryAdd keeps the first occurrence, as a top-down scan finds it.
            ReadOnlySpan<char> key = line.AsSpan(0, separator).Trim();
            if (key.Length == 32
                && UInt128.TryParse(key, NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out UInt128 value))
            {
                entries.TryAdd(value, new SongLengthEntry(offset, pathComment));
            }
        }

        var index = new SongLengthsIndex(stamp, entries);
        lock (Gate)
            SongLengthIndexes[path] = index;
        return index;
    }

    private static StilIndex GetStil(string path)
    {
        FileStamp stamp = FileStamp.Of(path);
        lock (Gate)
        {
            if (StilIndexes.TryGetValue(path, out StilIndex? cached) && cached.Stamp == stamp)
                return cached;
        }

        var headers = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
        foreach ((long offset, string line) in ReadLinesWithOffsets(path))
        {
            if (line.StartsWith('/'))
                headers.TryAdd(line.Trim(), offset);
        }

        var index = new StilIndex(stamp, headers);
        lock (Gate)
            StilIndexes[path] = index;
        return index;
    }

    /// <summary>Every line with the byte offset it starts at, split the way StreamReader.ReadLine splits.</summary>
    private static IEnumerable<(long Offset, string Line)> ReadLinesWithOffsets(string path)
    {
        byte[] bytes = File.ReadAllBytes(path);
        int start = 0;
        for (int i = 0; i < bytes.Length; i++)
        {
            byte b = bytes[i];
            if (b != (byte)'\n' && b != (byte)'\r')
                continue;

            yield return (start, SidCharset.HvscDocuments.GetString(bytes, start, i - start));
            if (b == (byte)'\r' && i + 1 < bytes.Length && bytes[i + 1] == (byte)'\n')
                i++;
            start = i + 1;
        }

        if (start < bytes.Length)
            yield return (start, SidCharset.HvscDocuments.GetString(bytes, start, bytes.Length - start));
    }
}
