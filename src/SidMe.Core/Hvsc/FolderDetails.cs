using System.Buffers.Binary;
using System.Globalization;
using SidMe.Model;
using SidMe.Text;

namespace SidMe.Hvsc;

/// <summary>What a folder listing says about a tune beside its file name.</summary>
internal sealed class TuneDetails(string title, string author, string released, int songs, TimeSpan? length, bool hasStil)
{
    public string Title { get; } = title;
    public string Author { get; } = author;
    public string Released { get; } = released;
    public int Songs { get; } = songs;
    public TimeSpan? Length { get; } = length;
    public bool HasStil { get; } = hasStil;

    private sealed record Label(string FileName, string Text);
    private Label? _credits;
    private string? _facts;

    /// <summary>Hide a title that repeats the name beside it. Cache only the most recent rendering of this row.</summary>
    public string Credits(string fileName)
    {
        if (_credits is Label cached && cached.FileName == fileName)
            return cached.Text;
        string name = SameLetters(Title, Path.GetFileNameWithoutExtension(fileName.AsSpan())) ? string.Empty : Title;
        string credits = Author.Length == 0 ? Released : Released.Length == 0 ? Author : $"{Author}, {Released}";
        string text = name.Length == 0 ? credits : credits.Length == 0 ? name : $"{name}  ·  {credits}";
        _credits = new Label(fileName, text);
        return text;
    }

    private static bool SameLetters(ReadOnlySpan<char> left, ReadOnlySpan<char> right)
    {
        while (true)
        {
            while (!left.IsEmpty && !char.IsLetterOrDigit(left[0]))
                left = left[1..];
            while (!right.IsEmpty && !char.IsLetterOrDigit(right[0]))
                right = right[1..];
            if (left.IsEmpty || right.IsEmpty)
                return left.IsEmpty && right.IsEmpty;
            if (char.ToUpperInvariant(left[0]) != char.ToUpperInvariant(right[0]))
                return false;
            left = left[1..];
            right = right[1..];
        }
    }

    /// <summary>"3:57  19 songs  STIL", whichever of them there is.</summary>
    public string Facts => _facts ??= FormatFacts();

    private string FormatFacts()
    {
        string text = Length is TimeSpan time ? TimeFormat.Length(time) : string.Empty;
        if (Songs > 1)
            text = text.Length == 0 ? $"{Songs} songs" : $"{text}  {Songs} songs";
        return HasStil ? text.Length == 0 ? "STIL" : text + "  STIL" : text;
    }
}

/// <summary>Read the headers and HVSC annotations of a folder or a mixed playlist.</summary>
internal static class FolderDetails
{
    private const int BatchSize = 100;
    // A small selection needs only a few names and foreign catalogue
    // offsets. Larger lists share the full folder and identity maps.
    private const int DirectLookupLimit = 8;
    // A null key marks conflicting declarations for this exact spelling.
    private sealed record Row(string? Key, TimeSpan?[] Lengths);
    private sealed record Stamp(long Length, DateTime Written, HvscDatabaseIndex.Sample Edges)
    {
        public static Stamp? Read(string path, Stamp? previous)
        {
            try
            {
                var file = new FileInfo(path);
                if (previous is not null && previous.Length == file.Length && previous.Written == file.LastWriteTimeUtc
                    && previous.Edges.Matches(path))
                    return previous;
                return new Stamp(file.Length, file.LastWriteTimeUtc, HvscDatabaseIndex.Sample.Read(path));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
        }
    }

    // A long listing may revisit every directory on every page. Remember
    // the missing candidates along the original lookup, sharing ancestors
    // and fallback locations across directories. Probe each once per page.
    private sealed class Candidate(string path)
    {
        private int _batch;
        private bool _present;

        public bool Present(int batch)
        {
            if (batch != _batch)
            {
                _present = File.Exists(path);
                _batch = batch;
            }
            return _present;
        }
    }

    private sealed class Sources
    {
        private readonly Dictionary<string, Candidate> _locations = new(StringComparer.Ordinal);
        private readonly List<Candidate> _absent = [];
        private readonly Dictionary<string, (int Batch, Stamp? Value)> _documents = new(StringComparer.Ordinal);
        public int Batch { get; set; }

        // A replacement may keep both file size and time. Sample each document
        // just once per page, even if a playlist spans many sibling folders.
        public Stamp? Document(string? path)
        {
            if (path is null)
                return null;
            _documents.TryGetValue(path, out var saved);
            if (saved.Batch == Batch)
                return saved.Value;
            Stamp? current = Stamp.Read(path, saved.Value);
            _documents[path] = (Batch, current);
            return current;
        }

        private bool Exists(string path)
        {
            if (!_locations.TryGetValue(path, out var candidate))
                _locations.Add(path, candidate = new(path));
            if (candidate.Present(Batch))
                return true;
            _absent.Add(candidate);
            return false;
        }

        public HvscCollection Resolve(string file, string? root, out Candidate[] absent)
        {
            _absent.Clear();
            var collection = HvscCollection.Resolve(file, root, Exists);
            absent = _absent.ToArray();
            return collection;
        }
    }

    private sealed record Metadata(string Folder, HvscCollection Collection, HvscPathMap<Row>? Lengths,
        HashSet<string>? Verify, HvscPathMap<long>? Stil, Func<UInt128, bool>? ForeignStil, HashSet<string>? Selected,
        Candidate[] Absent, Sources? Sources)
    {
        private readonly (Stamp?, Stamp?, Stamp?) _documents = Documents(Collection, Sources);
        public int Batch { get; set; }
        public bool Conflicts(string path, string key) =>
            Lengths?.Conflicts(path, key, static (row, actual) => !string.Equals(row.Key, actual, StringComparison.OrdinalIgnoreCase)) == true;

        public bool AllowsHeader(string file, string path, string? matched, string? key)
        {
            if (matched is null || matched == path || key is null || Collection.StilLengthsPath is null)
                return true;
            // Selection is case-insensitive, so all declarations for this
            // name are already here. A renamed copy may point elsewhere.
            if (Lengths is not null && path.Equals(file, StringComparison.OrdinalIgnoreCase))
                return !Conflicts(matched, key);
            return StilDatabase.AllowsHeader(path, matched, Collection.StilLengthsPath, key);
        }

        public bool IsCurrent(int batch)
        {
            if (_documents != Documents(Collection, Sources) || (Collection.LocalLengths && Lengths is null)
                || (Collection.RelativePath is not null && Collection.StilPath is not null && Stil is null))
                return false;
            foreach (var missing in Absent)
                if (missing.Present(batch))
                    return false;
            return true;
        }
        private static (Stamp?, Stamp?, Stamp?) Documents(HvscCollection collection, Sources? sources) =>
            (sources?.Document(collection.SongLengthsPath), sources?.Document(collection.StilPath),
             sources?.Document(collection.StilLengthsPath));
    }

    // Most rows are siblings. Reuse an exact directory spelling without
    // allocating a substring on both the grouping and the reading pass.
    // Other spellings still use the platform's separator normalization.
    private static string DirectoryOf(string file, string previous) =>
        Path.GetDirectoryName(file.AsSpan()).SequenceEqual(previous.AsSpan())
            ? previous : Path.GetDirectoryName(file) ?? string.Empty;

    /// <summary>Resolve each directory once and deliver results in the caller's order.</summary>
    public static IEnumerable<IReadOnlyList<TuneDetails>> Read(IReadOnlyList<string> files, string? hvscRoot, CancellationToken cancel,
        string? currentFile = null, bool wholeFolder = false)
    {
        cancel.ThrowIfCancellationRequested();
        var folders = new Dictionary<string, Metadata?>(StringComparer.Ordinal);
        var headers = new Dictionary<string, HvscPathMap<long>>(StringComparer.Ordinal);
        var matches = new Dictionary<(string Lengths, string Stil), Func<UInt128, bool>>();
        string directory = string.Empty;
        int batchNumber = 0;
        Sources? sources = files.Count > BatchSize ? new() : null;
        string? configured = null;
        var options = new ParallelOptions { MaxDegreeOfParallelism = 4, CancellationToken = cancel };
        foreach (string[] batch in files.Chunk(BatchSize))
        {
            // The caller can hold the iterator while the collection is
            // updated. Never join fresh lengths with the previous STIL map.
            batchNumber++;
            if (sources is not null)
            {
                sources.Batch = batchNumber;
                string? currentRoot = HvscDatabaseLocator.NormalizeExistingDirectory(hvscRoot);
                if (configured != currentRoot)
                    folders.Clear();
                configured = currentRoot;
            }
            headers.Clear();
            matches.Clear();
            // Group only the visible batch. A playlist may be abandoned
            // here, before any of the later directories are requested.
            ILookup<string, string>? groups = null;
            HashSet<string>? SelectNames(int folderCount, bool revisiting)
            {
                groups ??= batch.ToLookup(file => DirectoryOf(file, directory), StringComparer.Ordinal);
                var selection = groups[directory];
                // A few extra catalogue entries should not cost a new scan
                // per page. For a mixed playlist the total alone says nothing
                // about this directory, so bound speculative reads there.
                if (selection.Count() >= folderCount ||
                    (revisiting && selection.Count() == BatchSize && files.Count >= folderCount - BatchSize
                        && (wholeFolder || folderCount <= 1024)))
                    return null;
                return new(selection.Select(file => Path.GetFileName(file)), StringComparer.OrdinalIgnoreCase);
            }

            var data = new Metadata?[batch.Length];
            for (int i = 0; i < batch.Length; i++)
            {
                cancel.ThrowIfCancellationRequested();
                string file = batch[i];
                try
                {
                    directory = DirectoryOf(file, directory);
                    bool known = folders.TryGetValue(directory, out var previous);
                    if (previous is not null && previous.Batch != batchNumber)
                    {
                        if (!previous.IsCurrent(batchNumber))
                        {
                            previous = null;
                            known = false;
                            folders.Remove(directory);
                        }
                        else
                            previous.Batch = batchNumber;
                    }
                    data[i] = previous;
                    if (known && (previous?.Selected is not { } names ||
                        names.GetAlternateLookup<ReadOnlySpan<char>>().Contains(Path.GetFileName(file.AsSpan()))))
                        continue;
                    if (previous is not null || File.Exists(file))
                    {
                        data[i] = folders[directory] = Collection(file, sources is null ? hvscRoot : configured, sources, headers, matches,
                            previous, SelectNames, files.Count <= DirectLookupLimit, cancel);
                        if (data[i] is { } current)
                            current.Batch = batchNumber;
                    }
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
                {
                    // This row may still have readable header fields.
                }
            }

            var details = new TuneDetails[batch.Length];
            var lookups = new HvscDatabaseIndex.LookupBatch();
            Parallel.For(0, batch.Length, options, i => details[i] = ReadOne(batch[i], data[i], lookups,
                (currentFile is null && files.Count == 1) || string.Equals(batch[i], currentFile, OperatingSystem.IsWindows()
                    ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal), files.Count <= BatchSize, cancel));
            yield return details;
        }
    }

    private static TuneDetails ReadOne(string file, Metadata? data, HvscDatabaseIndex.LookupBatch lookups,
        bool current, bool checkCopies, CancellationToken cancel)
    {
        byte[] header = new byte[TuneIndex.HeaderLength];
        FoundTune tune = TuneIndex.ReadHeader(file, file, header);
        int songs = tune.ReadFailed ? 0 : Math.Clamp((int)BinaryPrimitives.ReadUInt16BigEndian(header.AsSpan(0x0E)), 1, 256);
        int start = BinaryPrimitives.ReadUInt16BigEndian(header.AsSpan(0x10));
        if (start < 1 || start > songs)
            start = 1;

        TimeSpan? length = null;
        bool stil = false;
        if (data is not null && songs > 0 && (current || data.Collection.RelativePath is not null))
        {
            string path = data.Folder + Path.GetFileName(file);
            Row? listed = null;
            bool verify = data.Verify?.Contains(path) == true;
            if (!verify && data.Lengths is { } lengths && lengths.TryGetValue(path, out listed)
                && start <= listed.Lengths.Length)
                length = listed.Lengths[start - 1];

            HvscCollection source = data.Collection;
            string? key = listed?.Key;
            string? original = null;
            bool conflict = false;
            // Trust ordinary, non-current folder rows from the local database.
            // A second collection's lengths need an actual file identity.
            // Check renamed copies in small collection folders. Outside a
            // collection only the current file needs a full content lookup.
            if (source.SongLengthsPath is string database &&
                (current || verify || (source.RelativePath is not null && (!source.LocalLengths || (checkCopies && listed is null)))))
            {
                cancel.ThrowIfCancellationRequested();
                try
                {
                    var identity = SongLengthDatabase.Lookup(database, file, SidTuneInfo.Empty, null, out string? actual,
                        source.LocalLengths ? path : null, lookups);
                    if (actual is not null)
                    {
                        key = actual;
                        original = identity?.HvscPath;
                        conflict = source.LocalLengths && original != path
                            && ((original is not null && !original.Equals(path, StringComparison.OrdinalIgnoreCase))
                                || data.Conflicts(path, actual));
                        length = identity?.GetLengthForSubtune(start);
                    }
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            }

            // A loose file has no catalogue path. Only the active one
            // needs a STIL lookup, using the identity just found above.
            var entries = data.Stil;
            if (source.RelativePath is null && key is not null && source.StilPath is string text
                && source.StilLengthsPath is string catalogue && (original is not null || catalogue != source.SongLengthsPath))
            {
                try { entries = HvscDatabaseIndex.GetStilHeaders(text, cancel); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            }
            if (entries is not null)
            {
                // A missing or malformed local declaration cannot identify
                // a foreign STIL entry. Only these exceptions need file I/O.
                if (source.LocalLengths && source.StilLengthsPath is string other && other != source.SongLengthsPath
                    && key is null)
                {
                    cancel.ThrowIfCancellationRequested();
                    key = SongLengthDatabase.TryComputeFullFileMd5(file, null);
                }
                if (data.ForeignStil is { } hasText)
                    stil = key?.Length == 32 && UInt128.TryParse(key, NumberStyles.AllowHexSpecifier,
                        CultureInfo.InvariantCulture, out var hash) && hasText(hash);
                else if (source.StilLengthsPath is string paired && paired != source.SongLengthsPath)
                {
                    if (key is not null)
                    {
                        cancel.ThrowIfCancellationRequested();
                        try
                        {
                            stil = HvscDatabaseIndex.FindSongLengthLine(paired, [key], batch: lookups)?.HvscPath is string matched
                                && entries.TryGetValue(matched, out _, out string? headerPath)
                                && StilDatabase.AllowsHeader(matched, headerPath, paired, key);
                        }
                        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
                    }
                }
                else
                {
                    try
                    {
                        stil = source.LocalStil && !conflict && entries.TryGetValue(path, out _, out string? headerPath)
                            && data.AllowsHeader(path, path, headerPath, key);
                        if (!stil && source.StilLengthsPath == source.SongLengthsPath && original is not null)
                            stil = entries.TryGetValue(original, out _, out string? alias)
                                && data.AllowsHeader(path, original, alias, key);
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
                }
            }
        }
        return new TuneDetails(tune.Title, tune.Author, tune.Released, songs, length, stil);
    }

    private static Metadata Collection(string file, string? hvscRoot, Sources? sources,
        Dictionary<string, HvscPathMap<long>> headers,
        Dictionary<(string Lengths, string Stil), Func<UInt128, bool>> matches,
        Metadata? previous, Func<int, bool, HashSet<string>?> selectNames, bool directLookup, CancellationToken cancel)
    {
        Candidate[] absent = previous?.Absent ?? [];
        HvscCollection collection = previous?.Collection ?? (sources is null
            ? HvscCollection.Resolve(file, hvscRoot) : sources.Resolve(file, hvscRoot, out absent));
        string relative = collection.RelativePath ?? string.Empty;
        string folder = relative[..(relative.LastIndexOf('/') + 1)];
        HvscPathMap<Row>? lengths = null;
        HashSet<string>? verify = null;
        HashSet<string>? selected = null;
        Func<UInt128, bool>? foreign = null;
        HvscPathMap<long>? stil = null;
        if (collection.LocalLengths && collection.SongLengthsPath is string database)
        {
            try
            {
                var entries = new Dictionary<string, Row>(StringComparer.Ordinal);
                foreach ((string path, string line) in HvscDatabaseIndex.SongLengthsIn(database, folder, cancel,
                    count => selected = selectNames(count, previous is not null)))
                {
                    cancel.ThrowIfCancellationRequested();
                    int separator = line.IndexOf('=');
                    string key = separator < 0 ? string.Empty : line[..separator].Trim();
                    // Invalid declarations cannot supply even a passive
                    // row's duration. Verify these and conflicting copies
                    // by file, retaining valid aliases for the STIL check.
                    if (!SongLengthDatabase.IsMd5(key))
                    {
                        (verify ??= new(StringComparer.OrdinalIgnoreCase)).Add(path);
                        continue;
                    }
                    if (entries.TryGetValue(path, out var first))
                    {
                        if (first.Key is not null && !first.Key.Equals(key, StringComparison.OrdinalIgnoreCase))
                        {
                            (verify ??= new(StringComparer.OrdinalIgnoreCase)).Add(path);
                            entries[path] = first with { Key = null };
                        }
                        continue;
                    }
                    entries.Add(path, new Row(key, [.. SongLengthDatabase.ParseLengthList(line[(separator + 1)..].Trim())]));
                }
                lengths = new HvscPathMap<Row>(entries);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // STIL and the headers are independent of the lengths.
            }
        }

        if (collection.RelativePath is not null && collection.StilPath is string stilPath)
        {
            try
            {
                if (!headers.TryGetValue(stilPath, out stil))
                    stil = headers[stilPath] = HvscDatabaseIndex.GetStilHeaders(stilPath, cancel);
                if (!directLookup && !collection.LocalStil && collection.StilLengthsPath is string paired
                    && !matches.TryGetValue((paired, stilPath), out foreign))
                    foreign = matches[(paired, stilPath)] = HvscDatabaseIndex.StilIdentities(paired, stil, cancel);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // No STIL indicators for this folder.
            }
        }
        return new Metadata(folder, collection, lengths, verify, stil, foreign, selected, absent, sources);
    }
}
