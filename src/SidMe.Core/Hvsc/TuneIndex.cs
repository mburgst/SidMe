using System.Buffers;
using System.Collections.Concurrent;
using System.Globalization;
using System.Text;
using SidMe.Config;
using SidMe.Model;
using SidMe.Players;
using SidMe.Text;

namespace SidMe.Hvsc;

/// <summary>A tune the search found: its HVSC path, what its header says, and its facts once the whole file was read.</summary>
internal sealed record FoundTune(string Path, string Title, string Author, string Released, TuneFacts? Facts = null)
{
    /// <summary>A missing or locked file gets another chance the next time this index opens.</summary>
    public bool ReadFailed { get; init; }

    /// <summary>"Rob Hubbard, 1985 Elite", empty when the header is not known.</summary>
    public string Credits => Author.Length == 0 ? Released : Released.Length == 0 ? Author : string.Concat(Author, ", ", Released);
}

/// <summary>
/// The whole collection by title, author, year, STIL text, path and technical facts.
/// The files are read once per HVSC release, tens of thousands of small files, and kept in one
/// file beside the settings.
/// </summary>
internal sealed class TuneIndex
{
    // v3 records failed reads and excludes v5 length tables from the tune's data.
    private const int FormatVersion = 3;
    internal const int HeaderLength = 0x7C;
    private const int BlockSize = 5000;

    // A tune's texts as they are searched, best first: a hit in the title or the
    // file name counts more than one in a folder or in STIL.
    private const int Name = 0, Author = 1, Rest = 2, Stil = 3, Fields = 4;

    private readonly FoundTune[] _tunes;
    private readonly string[][] _keys;
    private readonly int[] _years;
    private readonly Lazy<string[]> _words;

    private TuneIndex(FoundTune[] tunes, Dictionary<string, string> stil)
    {
        var entries = new HvscPathMap<string>(stil);
        _tunes = tunes;
        _keys = new string[tunes.Length][];
        _years = new int[tunes.Length];
        Parallel.For(0, tunes.Length, i =>
        {
            FoundTune tune = tunes[i];
            int slash = tune.Path.LastIndexOf('/');
            _keys[i] =
            [
                Key($"{tune.Title} {Path.GetFileNameWithoutExtension(tune.Path[(slash + 1)..])}"),
                Key(tune.Author),
                Key($"{tune.Released} {tune.Path[..Math.Max(slash, 0)]}"),
                entries.TryGetValue(tune.Path, out string? text) ? Key(text) : " ",
            ];
            _years[i] = tune.Released.Length >= 4 && int.TryParse(tune.Released.AsSpan(0, 4), NumberStyles.None, CultureInfo.InvariantCulture, out int year) ? year : 0;
        });
        _words = new Lazy<string[]>(() => SpellingWords(_keys));
    }

    /// <summary>First occurrence order, with just one string per distinct spelling.</summary>
    internal static string[] SpellingWords(string[][] keys)
    {
        var words = new HashSet<string>(StringComparer.Ordinal);
        var seen = words.GetAlternateLookup<ReadOnlySpan<char>>();
        List<string> ordered = [];
        foreach (string[] row in keys)
        {
            for (int field = Name; field <= Author; field++)
            {
                ReadOnlySpan<char> text = row[field];
                foreach (Range range in text.Split(' '))
                {
                    ReadOnlySpan<char> part = text[range];
                    if (part.Length <= 3 || seen.Contains(part))
                        continue;
                    string word = part.ToString();
                    words.Add(word);
                    ordered.Add(word);
                }
            }
        }
        return [.. ordered];
    }

    public int Count => _tunes.Length;

    // ---- finding -----------------------------------------------------------

    /// <param name="Field">The one field it has to be in, -1 for any.</param>
    /// <param name="Texts">Any of these will do; one with blanks around it is a whole word.</param>
    /// <param name="Guesses">Words one typing error away, looked for in names alone.</param>
    private sealed record Term(int Field, string[] Texts, string[] Guesses);

    /// <summary>
    /// The tunes with every word of the query, best matches first. author:, title:
    /// and stil: tie a word to a field; year:1987 and 1985-1989 look at the year
    /// alone, and a <see cref="TechnicalTerm"/> at the file. A Roman number finds its digit and the other way round. When nothing
    /// matches, words one typing error away count as well.
    /// </summary>
    public (List<FoundTune> Shown, int Total) Find(string query, int max) => Find(query, max, out _, out _);

    internal (List<FoundTune> Shown, int Total) Find(string query, int max, out string hint, out bool hasFacts)
    {
        // A terminal can deliver a surrogate pair one half at a time.
        // UTF-8 preserves complete pairs and replaces isolated halves with
        // a separator before Key calls Normalize, which rejects invalid UTF-16.
        if (query.AsSpan().ContainsAnyInRange('\uD800', '\uDFFF'))
            query = Encoding.UTF8.GetString(Encoding.UTF8.GetBytes(query));
        hint = string.Empty;
        List<Term> terms = [];
        List<Func<TuneFacts, bool>> facts = [];
        int from = 0, to = int.MaxValue;
        foreach (string word in query.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries))
        {
            if (TechnicalTerm.Parse(word) is TechnicalTerm technical)
            {
                if (technical.Matches is Func<TuneFacts, bool> matches)
                    facts.Add(matches);
                else if (hint.Length == 0)
                    hint = technical.Hint;
                continue;
            }

            int colon = word.IndexOf(':');
            string prefix = colon > 0 ? word[..colon].ToLowerInvariant() : string.Empty;
            string value = word[(colon + 1)..];
            if ((prefix is "year" or "" || colon <= 0) && Years(value, needRange: prefix != "year") is (int first, int last))
            {
                (from, to) = (Math.Max(from, first), Math.Min(to, last));
                continue;
            }

            int field = prefix switch { "title" or "name" => Name, "author" or "by" => Author, "stil" => Stil, _ => -1 };
            foreach (string part in Key(field >= 0 || prefix == "year" ? value : word).Split(' ', StringSplitOptions.RemoveEmptyEntries))
                terms.Add(new Term(field, Spellings(part), []));
        }

        hasFacts = facts.Count > 0;
        if (terms.Count == 0 && facts.Count == 0 && from == 0 && to == int.MaxValue)
            return ([.. _tunes.Take(max)], _tunes.Length);

        (List<FoundTune> shown, int total) = Match(terms, facts, from, to, max);
        if (total == 0 && terms.Count > 0)
        {
            bool retry = false;
            for (int i = 0; i < terms.Count; i++)
            {
                if (terms[i].Field == Stil)
                    continue;  // Fuzzy matches only apply to titles and authors.
                string[] guesses = [.. Similar(terms[i].Texts[0])];
                if (guesses.Length == 0)
                    continue;
                terms[i] = terms[i] with { Guesses = guesses };
                retry = true;
            }
            if (retry)
                return Match(terms, facts, from, to, max);
        }
        return (shown, total);
    }

    private (List<FoundTune> Shown, int Total) Match(List<Term> terms, List<Func<TuneFacts, bool>> facts, int from, int to, int max)
    {
        if (_tunes.Length == 0)
            return ([], 0);

        // Searches can overlap while the user types. Each owns its ranks until
        // all workers have finished and the result list has been materialised.
        byte[] found = ArrayPool<byte>.Shared.Rent(_tunes.Length);
        try
        {
            Parallel.ForEach(Partitioner.Create(0, _tunes.Length), part =>
            {
                for (int i = part.Item1; i < part.Item2; i++)
                    found[i] = (byte)RankOf(i, terms, facts, from, to);
            });
            return Collect(found.AsSpan(0, _tunes.Length), terms.Count > 0, max);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(found);
        }
    }

    private (List<FoundTune> Shown, int Total) Collect(ReadOnlySpan<byte> found, bool sortTitles, int max)
    {
        // Keep only the best 'max' titles. The longest title, and for equal
        // lengths the latest in catalogue order, is first to be displaced.
        PriorityQueue<int, (int Length, int Order)>? titles = sortTitles ? new() : null;
        List<FoundTune>[] ranks = [[], [], [], []];
        int total = 0;
        for (int i = 0; i < found.Length; i++)
        {
            int rank = found[i];
            if (rank == Fields)
                continue;

            total++;
            if (rank == Name && titles is not null)
            {
                var priority = (-_tunes[i].Title.Length, -i);
                if (titles.Count < max)
                    titles.Enqueue(i, priority);
                else
                    titles.EnqueueDequeue(i, priority);
            }
            else if (ranks[rank].Count < max)
                ranks[rank].Add(_tunes[i]);
        }
        if (titles is not null)
        {
            while (titles.TryDequeue(out int index, out _))
                ranks[Name].Add(_tunes[index]);
            ranks[Name].Reverse();
        }
        return ([.. ranks.SelectMany(rank => rank).Take(max)], total);
    }

    /// <summary>The field that holds the tune's worst word, <see cref="Fields"/> when one is missing.</summary>
    private int RankOf(int tune, List<Term> terms, List<Func<TuneFacts, bool>> facts, int from, int to)
    {
        if ((from > 0 || to < int.MaxValue) && (_years[tune] == 0 || _years[tune] < from || _years[tune] > to))
            return Fields;

        // Reuse the predicates parsed once per query. A capturing predicate
        // passed to TrueForAll here used to allocate for every tune.
        if (facts.Count > 0)
        {
            if (_tunes[tune].Facts is not TuneFacts known)
                return Fields;
            foreach (var matches in facts)
                if (!matches(known))
                    return Fields;
        }

        int rank = 0;
        foreach (Term term in terms)
        {
            rank = Math.Max(rank, FieldOf(_keys[tune], term));
            if (rank == Fields)
                break;
        }
        return rank;
    }

    private static int FieldOf(string[] keys, Term term)
    {
        for (int field = Math.Max(term.Field, 0); field < (term.Field < 0 ? Fields : term.Field + 1); field++)
        {
            foreach (string text in term.Texts)
            {
                if (keys[field].Contains(text, StringComparison.Ordinal))
                    return field;
            }
            if (field > Author)
                continue;
            foreach (string text in term.Guesses)
            {
                if (keys[field].Contains(text, StringComparison.Ordinal))
                    return field;
            }
        }
        return Fields;
    }

    /// <summary>"1987" or "1985-1989"; a bare year without a range stays a word, for a title may hold it.</summary>
    private static (int First, int Last)? Years(string text, bool needRange)
    {
        static int? Year(string s) => s.Length == 4 && int.TryParse(s, NumberStyles.None, CultureInfo.InvariantCulture, out int year) ? year : null;

        string[] ends = text.Split('-');
        return ends.Length == 2 && Year(ends[0]) is int first && Year(ends[1]) is int last ? (first, last)
            : !needRange && Year(text) is int only ? (only, only)
            : null;
    }

    private static readonly string[] Roman = ["", "", "ii", "iii", "iv", "v", "vi", "vii", "viii", "ix"];

    private static string[] Spellings(string word)
    {
        int roman = Array.IndexOf(Roman, word, 2);
        return roman > 0 ? [word, $" {roman} "]
            : word.Length == 1 && word[0] is >= '2' and <= '9' ? [$" {word} ", $" {Roman[word[0] - '0']} "]
            : [word];
    }

    private IEnumerable<string> Similar(string word) =>
        word.Length < 4 || word.Contains(' ') ? [] : _words.Value.Where(other => OneErrorApart(word, other)).Select(other => $" {other} ");

    /// <summary>One letter wrong, missing or too many, or two neighbours swapped.</summary>
    internal static bool OneErrorApart(string a, string b)
    {
        if (a.Length > b.Length)
            (a, b) = (b, a);
        if (b.Length - a.Length > 1)
            return false;

        int i = a.AsSpan().CommonPrefixLength(b);
        ReadOnlySpan<char> restA = a.AsSpan(i), restB = b.AsSpan(i);
        if (a.Length < b.Length)
            return restA.SequenceEqual(restB[1..]);
        return restA.Length == 0 || restA[1..].SequenceEqual(restB[1..])
            || (restA.Length > 1 && restA[0] == restB[1] && restA[1] == restB[0] && restA[2..].SequenceEqual(restB[2..]));
    }

    /// <summary>Lower-case words between single blanks, without accents and punctuation.</summary>
    private static string Key(string text)
    {
        var key = new StringBuilder(" ", text.Length + 2);
        foreach (char c in text.Normalize(NormalizationForm.FormD))
        {
            if (char.IsLetterOrDigit(c))
                key.Append(char.ToLowerInvariant(c));
            else if (c != '\'' && CharUnicodeInfo.GetUnicodeCategory(c) != UnicodeCategory.NonSpacingMark && key[^1] != ' ')
                key.Append(' ');
        }
        if (key[^1] != ' ')
            key.Append(' ');
        return key.ToString();
    }

    // ---- building ----------------------------------------------------------

    /// <summary>
    /// Reads the index of a collection from its file, or builds it from the tunes and
    /// writes that file. <paramref name="progress"/> hears how much is done, 0 to 1.
    /// </summary>
    public static TuneIndex Load(string root, string songLengthsPath, string? stilPath, Action<double>? progress, CancellationToken cancel, string? cacheFile = null, bool rebuild = false)
    {
        cancel.ThrowIfCancellationRequested();
        cacheFile ??= CacheFile;
        // Preparing the search can happen long after the explicit rescan,
        // with lookups and edits in between. Refresh the metadata together.
        if (rebuild)
            HvscDatabaseIndex.Invalidate();

        HvscPathList paths = HvscDatabaseIndex.GetPathList(songLengthsPath, cancel);
        string stamp = Stamp(root, songLengthsPath);
        FoundTune[] tunes = rebuild ? [] : ReadCache(cacheFile, stamp, paths.Count, cancel) ?? [];
        // A replaced catalogue can keep both its timestamp and its byte length.
        // A checkpoint is reusable only for the same ordered prefix of paths.
        for (int i = 0; i < tunes.Length; i++)
            if (tunes[i].Path != paths[i])
            {
                tunes = [];
                break;
            }
        bool recovered = false;
        for (int i = 0; i < tunes.Length; i++)
        {
            // Older v3 files can contain a title from a damaged signature
            // with no technical data and no failure flag.
            if (!tunes[i].ReadFailed && tunes[i].Facts is not null)
                continue;
            cancel.ThrowIfCancellationRequested();
            tunes[i] = ReadTune(paths[i], HvscCollection.FilePath(root, paths[i]), tunes[i]);
            recovered |= !tunes[i].ReadFailed;
        }
        if (recovered && tunes.Length == paths.Count)
            WriteCache(cacheFile, stamp, tunes, cancel);

        int ready = tunes.Length;
        if (ready != paths.Count)
            Array.Resize(ref tunes, paths.Count);
        while (ready < paths.Count)
        {
            int next = NextCheckpoint(ready, paths.Count);
            ReadHeaders(root, paths, tunes, ready, next, progress, cancel);
            ready = next;
            WriteCache(cacheFile, stamp, new ArraySegment<FoundTune>(tunes, 0, ready), cancel);
        }
        cancel.ThrowIfCancellationRequested();
        var index = new TuneIndex(tunes, stilPath is null ? [] : ReadStil(stilPath, cancel));
        cancel.ThrowIfCancellationRequested();
        _ = index._words.Value;   // here, in the background: the first misspelt word waited a second for them
        cancel.ThrowIfCancellationRequested();
        return index;
    }

    private static string CacheFile => Path.Combine(AppConfigStore.ConfigDirectory, "hvsc-index.bin");

    private static string Stamp(string root, string songLengthsPath)
    {
        var info = new FileInfo(songLengthsPath);
        return $"{FormatVersion}|{MusicRoutines.Default.Count}|{Path.GetFullPath(root)}|{info.Length}|{info.LastWriteTimeUtc.Ticks}";
    }

    /// <summary>
    /// Writes the file <see cref="Load"/> reads for tunes whose headers are known
    /// already: a download has just had all of them in its hands, and reading them
    /// again from the disk takes minutes. Up to the first one missing; Load goes on there.
    /// </summary>
    public static void Save(string root, string songLengthsPath, IReadOnlyDictionary<string, FoundTune> known, string? cacheFile = null)
    {
        HvscPathList paths = HvscDatabaseIndex.GetPathList(songLengthsPath);
        var tunes = new List<FoundTune>(paths.Count);
        while (tunes.Count < paths.Count && known.TryGetValue(paths[tunes.Count], out FoundTune? tune))
            tunes.Add(tune);
        if (tunes.Count > 0)
            WriteCache(cacheFile ?? CacheFile, Stamp(root, songLengthsPath), tunes);
    }

    // The full prefix is saved atomically, so do it less often as it grows.
    // Keep an early recovery point and cap the amount a restart has to reread.
    internal static int NextCheckpoint(int ready, int count)
    {
        int next = ready + Math.Min(count - ready, Math.Clamp(ready, BlockSize, BlockSize * 4));
        return count - next < BlockSize && ready > 0 ? count : next;
    }

    private static void ReadHeaders(string root, HvscPathList paths, FoundTune[] tunes, int first, int end, Action<double>? progress, CancellationToken cancel)
    {
        int done = first;

        // The files are what takes the time, and the music must not wait for them.
        var options = new ParallelOptions { MaxDegreeOfParallelism = 4, CancellationToken = cancel };
        Parallel.For(first, end, options, i =>
        {
            string path = paths[i];
            tunes[i] = ReadTune(path, HvscCollection.FilePath(root, path));
            int read = Interlocked.Increment(ref done);
            if (read % 100 == 0)
                progress?.Invoke((double)read / paths.Count);
        });
    }

    /// <summary>Reads all of a file: the routine is recognised by the code.</summary>
    private static FoundTune ReadTune(string path, string fileName, FoundTune? cached = null)
    {
        try
        {
            return ParseTune(path, SidPlayer.ReadSidFile(fileName));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or InvalidDataException)
        {
            // A disconnected or locked file may still have usable title
            // fields in a legacy index. Retry it on the next open.
            return cached is null ? Failed(path) : cached with { ReadFailed = true };
        }
    }

    /// <summary>What there is to know about a whole file.</summary>
    internal static FoundTune ParseTune(string path, ReadOnlySpan<byte> file)
    {
        return TuneFacts.Parse(file) is TuneFacts facts ? ParseHeader(path, file, facts) : Failed(path);
    }

    /// <summary>The texts alone, for a folder listing.</summary>
    /// <param name="path">What the tune is listed as.</param>
    internal static FoundTune ReadHeader(string path, string fileName, byte[] header)
    {
        try
        {
            using var file = new FileStream(fileName, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, bufferSize: 0);
            int read = file.ReadAtLeast(header, HeaderLength, throwOnEndOfStream: false);
            return ParseHeader(path, header.AsSpan(0, read));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            // Found by its path alone.
        }
        return Failed(path);
    }

    private static FoundTune Failed(string path) => new(path, string.Empty, string.Empty, string.Empty) { ReadFailed = true };

    /// <param name="header">The start of the file; one that is no SID file is known by its path alone.</param>
    private static FoundTune ParseHeader(string path, ReadOnlySpan<byte> header, TuneFacts? facts = null)
    {
        bool v1 = header is [(byte)'P', (byte)'S', (byte)'I', (byte)'D', 0, 1, ..];
        if (header.Length < (v1 ? 0x76 : HeaderLength) || !(header.StartsWith("PSID"u8) || header.StartsWith("RSID"u8)))
            return Failed(path);
        return new FoundTune(path, Text(header, 0x16), Text(header, 0x36), Text(header, 0x56), facts);
    }

    private static string Text(ReadOnlySpan<byte> header, int start)
    {
        ReadOnlySpan<byte> field = header.Slice(start, 32);
        int end = field.IndexOf((byte)0);
        return SidCharset.ForDisplay(Encoding.Latin1.GetString(end < 0 ? field : field[..end])).Trim();
    }

    /// <summary>Each tune's STIL entry by its path; folder comments are left out.</summary>
    private static Dictionary<string, string> ReadStil(string stilPath, CancellationToken cancel)
    {
        var entries = new Dictionary<string, string>(StringComparer.Ordinal);
        try
        {
            string? path = null;
            var text = new StringBuilder();
            foreach (string line in File.ReadLines(stilPath, SidCharset.HvscDocuments).Append("/"))
            {
                cancel.ThrowIfCancellationRequested();
                if (!HvscDatabaseIndex.IsStilEntryBoundary(line))
                {
                    text.Append(line).Append(' ');
                    continue;
                }
                if (path is not null)
                    entries.TryAdd(path, text.ToString());
                text.Clear();
                path = line.TrimEnd() is ['/', .., not '/'] tune ? tune : null;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // The search goes without it.
        }
        return entries;
    }

    private static FoundTune[]? ReadCache(string file, string stamp, int maxCount, CancellationToken cancel)
    {
        try
        {
            using var reader = new BinaryReader(new BufferedStream(File.OpenRead(file), 1 << 16));
            if (reader.ReadString() != stamp)
                return null;
            int count = reader.ReadInt32();
            if (count < 0 || count > maxCount)
                return null;
            var tunes = new FoundTune[count];
            for (int i = 0; i < tunes.Length; i++)
            {
                cancel.ThrowIfCancellationRequested();
                tunes[i] = new FoundTune(reader.ReadString(), reader.ReadString(), reader.ReadString(), reader.ReadString(),
                    reader.ReadBoolean() ? TuneFacts.Read(reader) : null) { ReadFailed = reader.ReadBoolean() };
            }
            return tunes;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or FormatException or OverflowException or ArgumentException)
        {
            return null;
        }
    }

    private static void WriteCache(string file, string stamp, IReadOnlyList<FoundTune> tunes, CancellationToken cancel = default)
    {
        try
        {
            AtomicFile.Write(file, stream =>
            {
                using var writer = new BinaryWriter(new BufferedStream(stream, 1 << 16));
                writer.Write(stamp);
                writer.Write(tunes.Count);
                foreach (FoundTune tune in tunes)
                {
                    cancel.ThrowIfCancellationRequested();
                    writer.Write(tune.Path);
                    writer.Write(tune.Title);
                    writer.Write(tune.Author);
                    writer.Write(tune.Released);
                    writer.Write(tune.Facts is not null);
                    tune.Facts?.Write(writer);
                    writer.Write(tune.ReadFailed);
                }
            });
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Built again next time.
        }
    }
}
