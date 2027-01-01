using System.Buffers;
using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using SidMe.Config;
using SidMe.Interop;
using SidMe.Model;
using SidMe.Players;
using SidMe.Text;
using Redirect = SidMe.Hvsc.HvscDatabaseIndex.Redirect;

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
    // Same row layout as v3. The extended v4 stamp adds the catalogue
    // fingerprint. Old files without one are revalidated once.
    private const int FormatVersion = 4;
    internal const int HeaderLength = 0x7C;
    private const int BlockSize = 5000;

    // A tune's texts as they are searched, best first: a hit in the title or the
    // file name counts more than one in a folder or in STIL.
    private const int Name = 0, Author = 1, Rest = 2, Stil = 3, Fields = 4;

    private readonly FoundTune[] _tunes;
    private readonly HvscPathList.Collisions? _names;
    // Playback always uses the disk path. Only displaced tunes need a
    // different STIL key or the actual hash for another catalogue.
    private readonly IReadOnlyDictionary<int, Redirect> _redirects;

    private sealed record StilTable(HvscPathMap<string> Paths, Dictionary<UInt128, string?>? Foreign = null)
    {
        public bool LocalOnly { get; init; }
        public IReadOnlyDictionary<int, Redirect>? Verified { get; init; }
        public FoundTune[]? Revised { get; init; }
        public byte[]? Digest { get; init; }
    }

    private string StilKey(int row, StilTable entries)
    {
        // A missing file and one that contradicted its catalogue can
        // carry the same v4 retry bit. Treat both consistently offline.
        if (_tunes[row].ReadFailed)
            return " ";
        string? path = _tunes[row].Path;
        if (entries.LocalOnly)
            return entries.Paths.TryGetValue(path, out string? own) ? FieldKey(own) : " ";
        UInt128? verified = null;
        if (_redirects.TryGetValue(row, out Redirect actual))
        {
            if (entries.Foreign is { } foreign)
                return actual.Key is { } key && foreign.GetValueOrDefault(key) is string match ? FieldKey(match) : " ";
            verified = actual.Key;
            if (actual.PreferLocal && entries.Paths.TryGetValue(path, out string? local, out string? spelling)
                && _names?.Allows(path, spelling, verified) != false && !string.IsNullOrWhiteSpace(local))
                return FieldKey(local);
            path = actual.Path;
        }
        return path is not null && entries.Paths.TryGetValue(path, out string? text, out string? matched)
            && _names?.Allows(path, matched, verified) != false ? FieldKey(text) : " ";
    }

    private readonly int[] _unavailable;
    private string CatalogueId { get; init; } = string.Empty;
    private CacheSnapshot Checkpoint { get; init; } = new(string.Empty, null);
    private HvscPathList? UnkeyedPaths { get; init; }
    private readonly byte[]? _stilDigest;

    internal bool MatchesStil(string path)
    {
        if (_stilDigest is null)
            return false;
        try
        {
            using var stream = File.OpenRead(path);
            return SHA256.HashData(stream).AsSpan().SequenceEqual(_stilDigest);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false; // ReadStil reports the failure and allows a retry.
        }
    }

    internal bool MatchesCatalogue(string lengths, CancellationToken cancel) =>
        HvscDatabaseIndex.CurrentPaths(lengths, cancel).CatalogueId == CatalogueId;
    internal int Unavailable => _unavailable.Length;

    private static int[] MissingRows(FoundTune[] tunes, HvscPathList.Collisions? names)
    {
        List<int>? missing = null;
        for (int i = 0; i < tunes.Length; i++)
            if (tunes[i].ReadFailed && names?.ExtraRows.Contains(i) != true)
                (missing ??= []).Add(i);
        return missing?.ToArray() ?? [];
    }

    // Keep the three immutable fields next to each other without allocating
    // an array per tune. A STIL refresh only replaces the comments.
    private const int HeaderFields = Stil;
    private readonly string[] _keys;
    private readonly string[] _comments;
    private readonly int[] _years;
    private readonly Lazy<string[]> _words;

    // Both header reads and key generation run in parallel. Keep equal text
    // once per build, including across chunks of a partial index. No static
    // pool: changing the collection can release all its strings.
    // Each pair of fields has fewer distinct values than half
    // the number of tunes in HVSC. Size each pool once to avoid rehashes.
    private sealed class TextPool(int count)
    {
        private readonly ConcurrentDictionary<string, string> _values = new(Environment.ProcessorCount, count / 2, StringComparer.Ordinal);
        public string Share(string text) => _values.GetOrAdd(text, text);
        public string Share(ReadOnlySpan<char> text) =>
            _values.GetAlternateLookup<ReadOnlySpan<char>>().TryGetValue(text, out string? known)
                ? known : Share(text.ToString());

        // BinaryWriter prefixes UTF-8 strings with their byte count. Look up
        // short fields before allocating a string, including the routine id.
        public string Read(BinaryReader reader)
        {
            int size = reader.Read7BitEncodedInt();
            if (size == 0)
                return string.Empty;
            // The input is fingerprinted as it is decoded, so never seek
            // backwards. Bound the fallback even for a corrupt byte count.
            if (size is < 0 or > 65536)
                throw new FormatException("Invalid length in the title index.");
            if (size > 256)
            {
                byte[] field = reader.ReadBytes(size);
                if (field.Length != size)
                    throw new EndOfStreamException();
                return Share(Encoding.UTF8.GetString(field));
            }
            Span<byte> bytes = stackalloc byte[size];
            reader.BaseStream.ReadExactly(bytes);
            Span<char> chars = stackalloc char[size];
            return Share(chars[..Encoding.UTF8.GetChars(bytes, chars)]);
        }
    }

    private TuneIndex(FoundTune[] tunes, StilTable entries, IReadOnlyDictionary<int, Redirect> redirects,
        HvscPathList.Collisions? names)
    {
        _names = names;
        _stilDigest = entries.Digest;
        _redirects = entries.Verified ?? redirects;
        _unavailable = MissingRows(tunes, names);
        var fields = new TextPool(tunes.Length);
        _tunes = tunes;
        _keys = new string[checked(tunes.Length * HeaderFields)];
        _comments = new string[tunes.Length];
        _years = new int[tunes.Length];
        Parallel.For(0, tunes.Length, i =>
        {
            FoundTune tune = tunes[i];
            int slash = tune.Path.LastIndexOf('/');
            int row = i * HeaderFields;
            _keys[row + Name] = FieldKey(tune.Title, Path.GetFileNameWithoutExtension(tune.Path.AsSpan(slash + 1)));
            _keys[row + Author] = FieldKey(tune.Author, default, fields);
            _keys[row + Rest] = FieldKey(tune.Released, tune.Path.AsSpan(0, Math.Max(slash, 0)), fields);
            _comments[i] = StilKey(i, entries);
            _years[i] = tune.Released.Length >= 4 && int.TryParse(tune.Released.AsSpan(0, 4), NumberStyles.None, CultureInfo.InvariantCulture, out int year) ? year : 0;
        });
        _words = new Lazy<string[]>(() => SpellingWords(_keys));
    }

    // A STIL retry changes only the last search field. Share the immutable
    // header keys, spelling dictionary and years with readers of the old index.
    private TuneIndex(TuneIndex previous, StilTable entries, CancellationToken cancel)
    {
        _stilDigest = entries.Digest;
        Checkpoint = previous.Checkpoint;
        UnkeyedPaths = previous.UnkeyedPaths;
        _tunes = previous._tunes;
        _names = previous._names;
        _redirects = entries.Verified ?? previous._redirects;
        _words = previous._words;
        _years = previous._years;
        _keys = previous._keys;
        _comments = new string[_tunes.Length];
        _unavailable = previous._unavailable;
        CatalogueId = previous.CatalogueId;
        for (int i = 0; i < _tunes.Length; i++)
        {
            cancel.ThrowIfCancellationRequested();
            string next = StilKey(i, entries);
            string old = previous._comments[i];
            _comments[i] = old == next ? old : next;
        }
    }

    /// <summary>First occurrence order, with just one string per distinct spelling.</summary>
    internal static string[] SpellingWords(string[] keys)
    {
        var words = new HashSet<string>(StringComparer.Ordinal);
        var seen = words.GetAlternateLookup<ReadOnlySpan<char>>();
        List<string> ordered = [];
        for (int row = 0; row < keys.Length; row += HeaderFields)
        {
            for (int field = Name; field <= Author; field++)
            {
                ReadOnlySpan<char> text = keys[row + field];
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

    public int Count => _tunes.Length - (_names?.ExtraRows.Count ?? 0);
    internal string? StilError { get; private init; }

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
        if (Count == _tunes.Length && terms.Count == 0 && facts.Count == 0 && from == 0 && to == int.MaxValue)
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
            if (rank == Fields || _names?.ExtraRows.Contains(i) == true)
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
            rank = Math.Max(rank, FieldOf(tune, term));
            if (rank == Fields)
                break;
        }
        return rank;
    }

    private int FieldOf(int tune, Term term)
    {
        for (int field = Math.Max(term.Field, 0); field < (term.Field < 0 ? Fields : term.Field + 1); field++)
        {
            string key = field == Stil ? _comments[tune] : _keys[tune * HeaderFields + field];
            foreach (string text in term.Texts)
            {
                if (key.Contains(text, StringComparison.Ordinal))
                    return field;
            }
            if (field > Author)
                continue;
            foreach (string text in term.Guesses)
            {
                if (key.Contains(text, StringComparison.Ordinal))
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

    // Most fields are short ASCII. Build only the final string, even when the
    // name or folder follows the header text. Bound stack usage for long STIL.
    internal static string FieldKey(string first, ReadOnlySpan<char> second = default) => FieldKey(first, second, null);

    private static string FieldKey(string first, ReadOnlySpan<char> second, TextPool? fields)
    {
        if (first.Length > 250 || second.Length > 250 - first.Length || !Ascii.IsValid(first) || !Ascii.IsValid(second))
        {
            string key = Key(second.IsEmpty ? first : string.Concat(first, " ", second));
            return fields?.Share(key) ?? key;
        }

        Span<char> buffer = stackalloc char[first.Length + second.Length + 3];
        buffer[0] = ' ';
        int n = Append(buffer, 1, first);
        n = Append(buffer, n, second);
        return n == 1 ? " " : fields?.Share(buffer[..n]) ?? buffer[..n].ToString();

        static int Append(Span<char> dest, int n, ReadOnlySpan<char> text)
        {
            foreach (char c in text)
            {
                if (char.IsAsciiLetterOrDigit(c))
                    dest[n++] = char.ToLowerInvariant(c);
                else if (c != '\'' && dest[n - 1] != ' ')
                    dest[n++] = ' ';
            }
            if (dest[n - 1] != ' ')
                dest[n++] = ' ';
            return n;
        }
    }

    /// <summary>Lower-case words between single blanks, without accents and punctuation.</summary>
    internal static string Key(string text)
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
    public static TuneIndex Load(string root, string songLengthsPath, string? stilPath, Action<double>? progress, CancellationToken cancel, string? cacheFile = null, bool rebuild = false) =>
        LoadCore(root, songLengthsPath, stilPath, progress, cancel, cacheFile ?? CacheFile, rebuild, null);

    internal TuneIndex RefreshPublished(string root, string lengths, string? stil, CancellationToken cancel) =>
        LoadCore(root, lengths, stil, null, cancel, Checkpoint.FileName, false, this);

    private static TuneIndex LoadCore(string root, string songLengthsPath, string? stilPath, Action<double>? progress,
        CancellationToken cancel, string cacheFile, bool rebuild, TuneIndex? previous)
    {
        cancel.ThrowIfCancellationRequested();
        // A release check may pick up a completed rescan from another
        // window. Keep this window's private index if the shared slot has
        // changed hands, is being written or holds only a partial result.
        string? published = previous is null ? null : PublishedDigest(cacheFile);
        if (previous is not null && (published is null || previous.Checkpoint.Digest is null
            || previous.Checkpoint.Digest == published))
            return previous;
        // Preparing the search can happen long after the explicit rescan,
        // with lookups and edits in between. Refresh the metadata together.
        Scan? scan = rebuild ? BeginScan(cacheFile, cancel) : null;
        // Take the baseline before reading any catalogue bytes. A new
        // catalogue can be published while CurrentPaths is working.
        CacheSnapshot checkpoint = scan.HasValue ? CacheSnapshot.Inspect(cacheFile) : new(cacheFile, null);
        if (rebuild)
            HvscDatabaseIndex.Invalidate();

        HvscPathList paths = HvscDatabaseIndex.CurrentPaths(songLengthsPath, cancel);
        string stamp = Stamp(root, songLengthsPath, paths);
        bool needsSave = false, verifyLegacy = false;
        var credits = new TextPool(paths.Count);
        FoundTune[] tunes;
        if (rebuild)
            tunes = [];
        else
            tunes = ReadCache(cacheFile, stamp, paths, credits, cancel, out checkpoint, out needsSave, out verifyLegacy) ?? [];
        if (previous is not null && (checkpoint.Digest != published || tunes.Length != paths.Count || needsSave))
            return previous;
        var redirects = new ConcurrentDictionary<int, Redirect>();
        // Do no extra catalogue work when loading a complete, valid cache.
        var verify = new Lazy<Func<int, byte[], Redirect?>>(() => HvscDatabaseIndex.VerifyPaths(songLengthsPath, paths, cancel));
        FoundTune Read(int i, FoundTune? cached)
        {
            string path = paths[i];
            var lookup = verify.Value;
            try
            {
                byte[] bytes = SidPlayer.ReadSidFile(HvscCollection.FilePath(root, path));
                FoundTune tune = ParseTune(path, bytes, credits);
                if (lookup(i, bytes) is { } redirect)
                    redirects[i] = redirect;
                return tune;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or InvalidDataException)
            {
                // Keep any readable title fields. The retry bit prevents
                // a path-based STIL match until the identity is verified.
                // Another window may have rescanned while this file was
                // offline. Retain only the known title for the same row.
                if (previous is not null && cached is { Title.Length: 0 }
                    && ex is IOException or UnauthorizedAccessException
                    && previous.CatalogueId == paths.CatalogueId && previous._tunes[i].Path == path)
                    return cached with { Title = previous._tunes[i].Title, ReadFailed = true };
                return cached is null ? Failed(path) : cached with { ReadFailed = true };
            }
        }

        // Old checkpoints did not record which catalogue declared these
        // paths. Recheck their files once; keep cached headers if offline.
        if (verifyLegacy)
            ReadHeaders(paths.Count, tunes, (i, _) => Read(i, tunes[i]), 0, tunes.Length, progress, cancel);

        for (int i = 0; !verifyLegacy && i < tunes.Length; i++)
        {
            // Older v3 files can contain a title from a damaged signature
            // with no technical data and no failure flag.
            // A repeated exact path may have conflicting keys. An older
            // checkpoint has no way to tell which one the file confirmed.
            if (!tunes[i].ReadFailed && tunes[i].Facts is not null && paths.Names?.Repeated.Contains(paths[i]) != true)
                continue;
            cancel.ThrowIfCancellationRequested();
            FoundTune old = tunes[i];
            FoundTune current = tunes[i] = Read(i, old);
            // Compare what would actually be persisted. A verified but
            // displaced file still carries the retry bit on disk.
            needsSave |= old != Persisted(i, current, redirects);
        }
        if (needsSave && tunes.Length == paths.Count)
            checkpoint = WriteCache(checkpoint, stamp, tunes, cancel, redirects);

        int ready = tunes.Length;
        if (ready != paths.Count)
            Array.Resize(ref tunes, paths.Count);
        while (ready < paths.Count)
        {
            int next = NextCheckpoint(ready, paths.Count);
            ReadHeaders(paths.Count, tunes, Read, ready, next, progress, cancel);
            ready = next;
            checkpoint = WriteCache(checkpoint, stamp, new ArraySegment<FoundTune>(tunes, 0, ready), cancel, redirects,
                scan: scan, partial: ready < paths.Count);
        }
        return Build(root, songLengthsPath, stilPath, paths, tunes, redirects, checkpoint, cancel);
    }

    private static TuneIndex Build(string root, string lengths, string? stil, HvscPathList paths, FoundTune[] tunes,
        IReadOnlyDictionary<int, Redirect> redirects, CacheSnapshot checkpoint, CancellationToken cancel)
    {
        cancel.ThrowIfCancellationRequested();
        HvscPathList? unkeyed = paths.Unkeyed.Length > 0 ? paths : null;
        StilTable entries = ReadStil(root, lengths, stil, tunes, redirects, unkeyed, ref checkpoint, cancel, out string? failure);
        var index = new TuneIndex(entries.Revised ?? tunes, entries, redirects, paths.Names)
        {
            CatalogueId = paths.CatalogueId, StilError = failure, UnkeyedPaths = unkeyed, Checkpoint = checkpoint
        };
        cancel.ThrowIfCancellationRequested();
        _ = index._words.Value;   // here, in the background: the first misspelt word waited a second for them
        cancel.ThrowIfCancellationRequested();
        return index;
    }

    // Keep every good row from this search. The profile's single cache
    // file might now describe a different collection opened in another window.
    internal TuneIndex RetryTitles(string root, string lengths, string? stil, bool refreshStil, CancellationToken cancel)
    {
        HvscPathList paths = HvscDatabaseIndex.CurrentPaths(lengths, cancel);
        if (paths.CatalogueId != CatalogueId)
            return Load(root, lengths, stil, null, cancel, Checkpoint.FileName);

        FoundTune[]? changed = null;
        Dictionary<int, Redirect>? redirects = null;
        Func<int, byte[], Redirect?>? verify = null;
        bool save = false;
        foreach (int i in _unavailable)
        {
            cancel.ThrowIfCancellationRequested();
            FoundTune old = _tunes[i];
            byte[] data;
            try
            {
                data = SidPlayer.ReadSidFile(HvscCollection.FilePath(root, old.Path));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or InvalidDataException)
            {
                continue;
            }

            verify ??= HvscDatabaseIndex.VerifyPaths(lengths, paths, cancel);
            FoundTune current = ParseTune(old.Path, data);
            Redirect? redirect = verify(i, data);
            Redirect? previous = _redirects.TryGetValue(i, out var known) ? known : null;
            if (current == old && redirect == previous)
                continue;

            changed ??= (FoundTune[])_tunes.Clone();
            redirects ??= new(_redirects);
            changed[i] = current;
            if (redirect is { } actual)
                redirects[i] = actual;
            else
                redirects.Remove(i);
            save |= old != Persisted(i, current, redirects);
        }

        cancel.ThrowIfCancellationRequested();
        if (changed is null || redirects is null)
            return refreshStil ? RetryStil(root, lengths, stil, cancel) : this;
        CacheSnapshot checkpoint = save
            ? WriteCache(Checkpoint, Stamp(root, lengths, paths), changed, cancel, redirects, recoveredRoot: root)
            : Checkpoint;
        return Build(root, lengths, stil, paths, changed, redirects, checkpoint, cancel);
    }

    // A verified, displaced title carries the retry bit on disk. A digest
    // used only for foreign STIL on an otherwise unkeyed path does not.
    private static FoundTune Persisted(int row, FoundTune tune, IReadOnlyDictionary<int, Redirect>? redirects) =>
        !tune.ReadFailed && redirects is not null && redirects.TryGetValue(row, out Redirect actual) && actual.Path != tune.Path
            ? tune with { ReadFailed = true } : tune;

    private static string CacheFile => Path.Combine(AppConfigStore.ConfigDirectory, "hvsc-index.bin");

    private static string Stamp(string root, string songLengthsPath, HvscPathList paths)
    {
        var info = new FileInfo(songLengthsPath);
        return $"{FormatVersion}|{MusicRoutines.Default.Count}|{Path.GetFullPath(root)}|{info.Length}|{info.LastWriteTimeUtc.Ticks}|{paths.CatalogueId}";
    }

    /// <summary>
    /// Writes the file <see cref="Load"/> reads for tunes whose headers are known
    /// already: a download has just had all of them in its hands, and reading them
    /// again from the disk takes minutes. Up to the first one missing; Load goes on there.
    /// </summary>
    public static void Save(string root, string songLengthsPath, IReadOnlyDictionary<string, FoundTune> known, string? cacheFile = null)
    {
        // A newly installed collection supersedes a manual scan, even
        // when its saved prefix happens to have exactly the old bytes.
        cacheFile ??= CacheFile;
        if (BeginScan(cacheFile, default) is not { } scan)
            return;
        CacheSnapshot checkpoint = CacheSnapshot.Inspect(cacheFile);
        HvscPathList paths = HvscDatabaseIndex.CurrentPaths(songLengthsPath);
        var tunes = new List<FoundTune>(paths.Count);
        while (tunes.Count < paths.Count && known.TryGetValue(paths[tunes.Count], out FoundTune? tune))
            tunes.Add(tune);
        if (tunes.Count > 0)
            WriteCache(checkpoint, Stamp(root, songLengthsPath, paths), tunes, scan: scan);
    }

    // The full prefix is saved atomically, so do it less often as it grows.
    // Keep an early recovery point and cap the amount a restart has to reread.
    internal static int NextCheckpoint(int ready, int count)
    {
        int next = ready + Math.Min(count - ready, Math.Clamp(ready, BlockSize, BlockSize * 4));
        return count - next < BlockSize && ready > 0 ? count : next;
    }

    private static void ReadHeaders(int total, FoundTune[] tunes, Func<int, FoundTune?, FoundTune> readFile,
        int first, int end, Action<double>? progress, CancellationToken cancel)
    {
        int done = first, reported = first;
        var reportGate = new Lock();

        // The files are what takes the time, and the music must not wait for them.
        var options = new ParallelOptions { MaxDegreeOfParallelism = 4, CancellationToken = cancel };
        Parallel.For(first, end, options, i =>
        {
            tunes[i] = readFile(i, null);
            int read = Interlocked.Increment(ref done);
            if (progress is not null && (read % 100 == 0 || read == total))
            {
                lock (reportGate)
                {
                    if (read > reported)
                    {
                        reported = read;
                        progress((double)read / total);
                    }
                }
            }
        });
    }

    /// <summary>What there is to know about a whole file.</summary>
    internal static FoundTune ParseTune(string path, ReadOnlySpan<byte> file) => ParseTune(path, file, null);

    private static FoundTune ParseTune(string path, ReadOnlySpan<byte> file, TextPool? credits)
    {
        return TuneFacts.Parse(file) is TuneFacts facts ? ParseHeader(path, file, facts, credits) : Failed(path);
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
    private static FoundTune ParseHeader(string path, ReadOnlySpan<byte> header, TuneFacts? facts = null, TextPool? credits = null)
    {
        if (!SidHeader.TryReadVersion(header, out _))
            return Failed(path);
        string author = Text(header, 0x36), released = Text(header, 0x56);
        return new FoundTune(path, Text(header, 0x16), credits?.Share(author) ?? author, credits?.Share(released) ?? released, facts);
    }

    private static string Text(ReadOnlySpan<byte> header, int start)
    {
        ReadOnlySpan<byte> field = NativeText.UntilNul(header.Slice(start, 32));
        return SidCharset.ForDisplay(SidCharset.DecodeTuneText(field)).Trim();
    }

    /// <summary>Each tune's STIL entry by its path; folder comments are left out.</summary>
    private static StilTable ReadStil(string root, string lengths, string? stilPath, FoundTune[] tunes,
        IReadOnlyDictionary<int, Redirect> redirects, HvscPathList? unkeyed, ref CacheSnapshot checkpoint,
        CancellationToken cancel, out string? failure)
    {
        failure = null;
        var entries = new Dictionary<string, string>(StringComparer.Ordinal);
        if (stilPath is null)
            return new StilTable(new(entries));
        try
        {
            string? path = null;
            var text = new StringBuilder();
            // Fingerprint the actual bytes being parsed. A later timestamp
            // change can then reuse the comments without decoding them again.
            using var file = File.OpenRead(stilPath);
            using var digest = SHA256.Create();
            using var input = new CryptoStream(file, digest, CryptoStreamMode.Read);
            using var reader = new StreamReader(input, SidCharset.HvscDocuments);
            while (true)
            {
                cancel.ThrowIfCancellationRequested();
                string? line = reader.ReadLine();
                if (line is null)
                {
                    if (path is not null)
                        entries.TryAdd(path, text.ToString());
                    break;
                }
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

            string? catalogue = HvscCollection.StilCatalogue(root, lengths, stilPath);
            if (catalogue is null)
            {
                if (!HvscCollection.IsLocalStil(root, stilPath))
                    entries.Clear();
                return new StilTable(new(entries)) { LocalOnly = true, Digest = digest.Hash };
            }
            // Both documents can come from the application. Even then the
            // player's first named match by hash takes precedence over a
            // coincidentally identical path in this collection.
            bool local = HvscCollection.IsLocalStil(root, stilPath);
            StilTable table = local ? new StilTable(new(entries))
                : MatchStil(entries, catalogue, lengths, tunes, cancel);
            // A path-only local catalogue has no named digest that could
            // redirect a cached row. Its local STIL remains usable offline.
            // A foreign catalogue always needs proof from the file itself.
            if (unkeyed is not null && (!local || unkeyed.Unkeyed.Length < unkeyed.Count))
                table = VerifyUnkeyed(root, lengths, unkeyed, tunes, redirects, table, ref checkpoint, cancel);
            return table with { Digest = digest.Hash };
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            failure = $"STIL.txt or its catalogue could not be read: {ex.Message}";
            entries.Clear();
        }
        return new StilTable(new(entries));
    }

    // Only the fallback case needs the two catalogues. Join their hashes in
    // memory, without reopening each SID in a collection of tens of thousands.
    private static StilTable MatchStil(Dictionary<string, string> entries, string source,
        string target, FoundTune[] tunes, CancellationToken cancel)
    {
        var texts = new HvscPathMap<string>(entries);
        var byHash = new Dictionary<UInt128, string?>(entries.Count);
        var sourcePaths = HvscDatabaseIndex.CurrentPaths(source, cancel);
        foreach (var (_, path, hash) in HvscDatabaseIndex.Identities(source, cancel, sourcePaths))
            if (hash is { } key)
                byHash.TryAdd(key, texts.TryGetValue(path, out string? text, out string? matchedPath)
                    && sourcePaths.Names?.Allows(path, matchedPath, key) != false ? text : null);

        var matched = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var (row, path, declared) in HvscDatabaseIndex.Identities(target, cancel, target == source ? sourcePaths : null))
        {
            if (row >= tunes.Length || tunes[row].Path != path)
                throw new IOException("Songlengths.md5 changed while matching STIL.");
            // An unmatched case variant must not alias a different, matched SID.
            matched.TryAdd(path, declared is { } key ? byHash.GetValueOrDefault(key) ?? string.Empty : string.Empty);
        }
        return new StilTable(new(matched), byHash);
    }

    // A warm row without a declared key may be a copy of another local
    // tune or need a foreign STIL lookup. Read both facts and identity
    // from one snapshot. A temporary failure participates in RetryTitles.
    private static StilTable VerifyUnkeyed(string root, string lengths, HvscPathList paths, FoundTune[] tunes,
        IReadOnlyDictionary<int, Redirect> redirects, StilTable table, ref CacheSnapshot checkpoint, CancellationToken cancel)
    {
        Dictionary<int, Redirect>? verified = null;
        FoundTune[]? revised = null;
        Func<int, byte[], Redirect?>? verify = null;
        foreach (int row in paths.Unkeyed)
        {
            cancel.ThrowIfCancellationRequested();
            FoundTune cached = tunes[row];
            if (cached.ReadFailed || redirects.ContainsKey(row))
                continue;
            verify ??= HvscDatabaseIndex.VerifyPaths(lengths, paths, cancel, unkeyedOnly: true);
            FoundTune current;
            try
            {
                byte[] bytes = SidPlayer.ReadSidFile(HvscCollection.FilePath(root, cached.Path));
                current = ParseTune(cached.Path, bytes);
                if (verify(row, bytes) is { } actual)
                    (verified ??= new(redirects))[row] = actual;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or ArgumentException)
            {
                current = cached with { ReadFailed = true };
            }
            if (current != cached)
                (revised ??= (FoundTune[])tunes.Clone())[row] = current;
        }
        if (revised is not null)
            checkpoint = WriteCache(checkpoint, Stamp(root, lengths, paths), revised, cancel, verified ?? redirects);
        return table with { Verified = verified, Revised = revised };
    }

    // On a retry keep all the header work and the previous index visible.
    // Rebuild the immutable keys only after STIL became readable again.
    internal TuneIndex RetryStil(string root, string lengths, string? stilPath, CancellationToken cancel)
    {
        string? failure = null;
        CacheSnapshot checkpoint = Checkpoint;
        var entries = ReadStil(root, lengths, stilPath, _tunes, _redirects, UnkeyedPaths, ref checkpoint, cancel, out failure);
        cancel.ThrowIfCancellationRequested();
        if (entries.Revised is { } tunes)
            return new TuneIndex(tunes, entries, _redirects, _names)
            {
                CatalogueId = CatalogueId, StilError = failure, Checkpoint = checkpoint, UnkeyedPaths = UnkeyedPaths
            };
        return new TuneIndex(this, entries, cancel) { StilError = failure };
    }

    // A v3 field was decoded byte for byte as Latin-1. UTF-8 can only change
    // its meaning if there was a lead byte followed by a continuation byte.
    // ForDisplay mapped 80-9F to dots and Trim could lose a final A0, so both
    // cases need the original bytes. Keep ordinary accented Latin-1 offline.
    internal static bool MayContainUtf8(string legacy)
    {
        for (int i = 0; i < legacy.Length; i++)
        {
            if (legacy[i] is >= '\u00C2' and <= '\u00F4'
                && (i + 1 == legacy.Length || legacy[i + 1] is '.' or (>= '\u00A0' and <= '\u00BF')))
                return true;
        }
        return false;
    }

    // BinaryWriter stores a UTF-8 byte count followed by that many bytes.
    // Compare the usual short paths without allocating a temporary string
    // per entry. Keep stack use bounded for unusually long paths.
    private static bool ReadMatchingPath(BinaryReader reader, string path)
    {
        if (path.Length > 256)
            return reader.ReadString() == path;
        int size = Encoding.UTF8.GetByteCount(path);
        if (reader.Read7BitEncodedInt() != size)
            return false;
        Span<byte> bytes = stackalloc byte[2 * size];
        reader.BaseStream.ReadExactly(bytes[..size]);
        Encoding.UTF8.GetBytes(path, bytes[size..]);
        return bytes[..size].SequenceEqual(bytes[size..]);
    }

    // A timestamp change is a reason to fingerprint the catalogue again.
    // Once that fingerprint matches, retain offline headers across touches.
    // Compare the entire prefix up to the timestamp so even roots containing
    // a pipe, where permitted, remain distinct.
    private static bool SameCatalogue(ReadOnlySpan<char> saved, ReadOnlySpan<char> expected)
    {
        int id = expected.LastIndexOf('|');
        int ticks = expected[..id].LastIndexOf('|') + 1;
        int previousId = saved.LastIndexOf('|');
        return previousId > ticks && saved[previousId..].SequenceEqual(expected[id..])
            && saved[..ticks].SequenceEqual(expected[..ticks])
            && long.TryParse(saved[ticks..previousId], NumberStyles.None, CultureInfo.InvariantCulture, out _);
    }

    // The catalogue stamp describes the input, not which scan last
    // published the titles. Compare the bytes read from the same handle,
    // even for equal-length replacements with the original timestamp.
    // An empty digest means there was no file. Null disables publication.
    private sealed record CacheSnapshot(string FileName, string? Digest)
    {
        public static FileStream Open(string file) =>
            new(file, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);

        public static CacheSnapshot Inspect(string file)
        {
            try
            {
                using var input = Open(file);
                return new(file, Convert.ToHexString(SHA256.HashData(input)));
            }
            catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
            {
                return new(file, string.Empty);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return new(file, null);
            }
        }

        public bool ContainsCatalogue(string stamp, int minimumRows = 0)
        {
            using var reader = new BinaryReader(Open(FileName));
            return SameCatalogue(reader.ReadString(), stamp) && reader.ReadInt32() >= minimumRows;
        }

        // A recovered collection can reclaim the profile's shared slot from
        // a different collection, never overwrite a newer scan of itself.
        public bool IsOtherCollection(string root)
        {
            using var reader = new BinaryReader(Open(FileName));
            string stamp = reader.ReadString();
            if (!stamp.StartsWith("4|", StringComparison.Ordinal))
                return false;
            int first = stamp.IndexOf('|', 2);
            int end = stamp.LastIndexOf('|');
            if (first < 0 || stamp.Length - end != 65)
                return false;
            end = stamp.AsSpan(0, end).LastIndexOf('|');
            if (end <= first)
                return false;
            end = stamp.AsSpan(0, end).LastIndexOf('|');
            return end > first + 1 && !Path.TrimEndingDirectorySeparator(stamp.AsSpan(first + 1, end - first - 1))
                .Equals(Path.TrimEndingDirectorySeparator(Path.GetFullPath(root)), StringComparison.OrdinalIgnoreCase);
        }
    }

    private static FoundTune[]? ReadCache(string file, string stamp, HvscPathList paths, TextPool credits,
        CancellationToken cancel, out CacheSnapshot checkpoint, out bool needsSave, out bool verifyLegacy)
    {
        checkpoint = new(file, null);
        needsSave = verifyLegacy = false;
        try
        {
            using var input = CacheSnapshot.Open(file);
            using var hash = SHA256.Create();
            using var hashed = new CryptoStream(input, hash, CryptoStreamMode.Read);
            using var reader = new BinaryReader(new BufferedStream(hashed, 1 << 16));
            try
            {
                return ReadRows(reader, stamp, paths, credits, cancel, out needsSave, out verifyLegacy);
            }
            finally
            {
                // Include any unread suffix (e.g. an old format). Do not
                // reopen the path, which could already be a new generation.
                if (!cancel.IsCancellationRequested)
                {
                    hashed.CopyTo(Stream.Null);
                    checkpoint = new(file, Convert.ToHexString(hash.Hash!));
                }
            }
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            checkpoint = new(file, string.Empty);
            return null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or FormatException or OverflowException or ArgumentException)
        {
            return null;
        }

        static FoundTune[]? ReadRows(BinaryReader reader, string stamp, HvscPathList paths, TextPool credits,
            CancellationToken cancel, out bool needsSave, out bool verifyLegacy)
        {
            needsSave = verifyLegacy = false;
            string saved = reader.ReadString();
            bool legacy = saved.StartsWith("3|", StringComparison.Ordinal);
            if (!legacy && !saved.StartsWith("4|", StringComparison.Ordinal))
                return null;
            bool unbound = saved.AsSpan(1).SequenceEqual(stamp.AsSpan(1, stamp.LastIndexOf('|') - 1));
            if (!unbound && !SameCatalogue(saved.AsSpan(1), stamp.AsSpan(1)))
                return null;
            int count = reader.ReadInt32();
            if (count < 0 || count > paths.Count)
                return null;
            var tunes = new FoundTune[count];
            Func<string> readShared = () => credits.Read(reader);
            for (int i = 0; i < tunes.Length; i++)
            {
                cancel.ThrowIfCancellationRequested();
                // A replaced catalogue can keep its timestamp and byte length.
                // Validate the ordered prefix as we read, sharing the exact path.
                if (!ReadMatchingPath(reader, paths[i]))
                    return null;
                var tune = new FoundTune(paths[i], reader.ReadString(), readShared(), readShared(),
                    reader.ReadBoolean() ? TuneFacts.Read(reader, readShared) : null) { ReadFailed = reader.ReadBoolean() };
                if (tune.Facts is { } facts && !SidHeader.SupportsVersion(facts.IsRsid, facts.Version))
                    tune = Failed(tune.Path);
                else if (legacy && (MayContainUtf8(tune.Title) || MayContainUtf8(tune.Author) || MayContainUtf8(tune.Released)))
                    tune = tune with { ReadFailed = true };
                tunes[i] = tune;
            }
            verifyLegacy = unbound;
            needsSave = legacy || unbound;
            return tunes;
        }
    }

    // Starting a reader does not promise that it will publish anything.
    // Allocate an ordinal under the writer lock, advancing the second counter
    // only after a successful full replacement. Bind the latest explicit
    // write to its digest so a changed catalogue can supersede an earlier
    // scan without treating an unrelated replacement as one of our writes.
    // Old lock formats start a new epoch. The v4 index itself is unchanged.
    private readonly record struct Scan(Guid Epoch, long Number);
    private const int ScanStateSize = 32 + SHA256.HashSizeInBytes;

    private static string? PublishedDigest(string file)
    {
        try
        {
            using var gate = File.Open(file + ".lock", FileMode.Open, FileAccess.Read, FileShare.Read);
            Span<byte> state = stackalloc byte[ScanStateSize];
            if (gate.Length != state.Length)
                return null;
            gate.ReadExactly(state);
            return BinaryPrimitives.ReadInt64LittleEndian(state[24..]) > 0 ? Convert.ToHexString(state[32..]) : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private static Scan? BeginScan(string file, CancellationToken cancel)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(file)!);
            using var gate = OpenWriter(file, true, cancel);
            Span<byte> state = stackalloc byte[ScanStateSize];
            long issued = 0;
            if (gate.Length == state.Length)
            {
                gate.ReadExactly(state);
                issued = BinaryPrimitives.ReadInt64LittleEndian(state[16..]);
                long published = BinaryPrimitives.ReadInt64LittleEndian(state[24..]);
                if (published < 0 || issued < published || issued == long.MaxValue)
                    issued = 0;
            }
            if (issued == 0)
            {
                state.Clear();
                Guid.NewGuid().TryWriteBytes(state);
                gate.SetLength(state.Length);
            }
            BinaryPrimitives.WriteInt64LittleEndian(state[16..], ++issued);
            gate.Position = 0;
            gate.Write(state);
            return new Scan(new Guid(state[..16]), issued);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private static FileStream OpenWriter(string file, bool scan, CancellationToken cancel)
    {
        // A brief repair can be writing just as a rescan starts or finishes.
        // Bound the wait for this optional file and keep cancellation prompt.
        long until = Environment.TickCount64 + 1000;
        while (true)
        {
            cancel.ThrowIfCancellationRequested();
            try { return new FileStream(file + ".lock", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None); }
            catch (IOException) when (scan && Environment.TickCount64 < until) { Thread.Sleep(10); }
        }
    }

    private static CacheSnapshot WriteCache(CacheSnapshot expected, string stamp, IReadOnlyList<FoundTune> tunes,
        CancellationToken cancel = default, IReadOnlyDictionary<int, Redirect>? redirects = null, string? recoveredRoot = null,
        Scan? scan = null, bool partial = false)
    {
        if (expected.Digest is null)
            return expected;
        string file = expected.FileName;
        try
        {
            // Hold the writer lock from the version check through atomic
            // replacement. Readers keep using their old handle. On conflict
            // finish this index in memory, including any later checkpoints.
            cancel.ThrowIfCancellationRequested();
            Directory.CreateDirectory(Path.GetDirectoryName(file)!);
            using var gate = OpenWriter(file, scan.HasValue, cancel);
            Span<byte> state = stackalloc byte[ScanStateSize];
            if (scan is { } ticket)
            {
                gate.ReadExactly(state);
                if (ticket.Epoch != new Guid(state[..16])
                    || ticket.Number < BinaryPrimitives.ReadInt64LittleEndian(state[24..]))
                    return new(file, null);
            }
            var actual = CacheSnapshot.Inspect(file);
            // A cancelled rebuild must not shorten a usable checkpoint.
            // A larger prefix is still useful if there is no complete index.
            if (partial && scan.HasValue && !string.IsNullOrEmpty(actual.Digest)
                && actual.ContainsCatalogue(stamp, tunes.Count))
                return expected;
            if (actual != expected)
            {
                if (string.IsNullOrEmpty(actual.Digest))
                    return new(file, null);
                if (scan.HasValue)
                {
                    // Same-catalogue repairs can finish during a rescan.
                    // Across catalogues only displace a known checkpoint,
                    // and only once our own scan has completed.
                    if (!actual.ContainsCatalogue(stamp))
                    {
                        if (actual.Digest != Convert.ToHexString(state[32..]))
                            return new(file, null);
                        if (partial)
                            return expected;
                    }
                }
                else if (recoveredRoot is null || !actual.IsOtherCollection(recoveredRoot))
                    return new(file, null);
            }
            // A retry can repair the latest complete publication. Follow
            // its bytes without issuing a new scan or advancing its rank.
            // Never promote an unrelated replacement or a partial prefix.
            bool repair = false;
            if (!scan.HasValue && !partial && actual == expected && !string.IsNullOrEmpty(actual.Digest)
                && gate.Length == state.Length)
            {
                gate.ReadExactly(state);
                repair = BinaryPrimitives.ReadInt64LittleEndian(state[24..]) > 0
                    && actual.Digest == Convert.ToHexString(state[32..])
                    && actual.ContainsCatalogue(stamp, tunes.Count);
            }
            using var digest = SHA256.Create();
            AtomicFile.Write(file, stream =>
            {
                using var output = new CryptoStream(stream, digest, CryptoStreamMode.Write);
                using var writer = new BinaryWriter(new BufferedStream(output, 1 << 16));
                writer.Write(stamp);
                writer.Write(tunes.Count);
                for (int i = 0; i < tunes.Count; i++)
                {
                    cancel.ThrowIfCancellationRequested();
                    FoundTune tune = tunes[i];
                    writer.Write(tune.Path);
                    writer.Write(tune.Title);
                    writer.Write(tune.Author);
                    writer.Write(tune.Released);
                    writer.Write(tune.Facts is not null);
                    tune.Facts?.Write(writer);
                    // Preserve v4. Its retry bit makes only the few displaced
                    // files recheck their identity when this cache is reopened.
                    writer.Write(Persisted(i, tune, redirects).ReadFailed);
                }
            });
            byte[] written = digest.Hash!;
            if (scan.HasValue || repair)
            {
                if (!partial && scan is { } writer)
                    BinaryPrimitives.WriteInt64LittleEndian(state[24..], writer.Number);
                written.CopyTo(state[32..]);
                gate.Position = 24;
                gate.Write(state[24..]);
            }
            return new(file, Convert.ToHexString(written));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or FormatException)
        {
            return expected; // Optional cache. A later write must still match.
        }
    }
}
