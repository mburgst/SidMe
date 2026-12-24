using System.Buffers.Binary;

namespace SidMe.Hvsc;

/// <summary>What a folder listing says about a tune beside its file name.</summary>
/// <param name="Length">The start song's length; null outside HVSC, or when HVSC has none.</param>
/// <param name="HasStil">Whether STIL has an entry for the tune.</param>
internal sealed record TuneDetails(string Title, string Author, string Released, int Songs, TimeSpan? Length, bool HasStil)
{
    /// <summary>
    /// "Commando  ·  Rob Hubbard, 1985 Elite", empty for a file without a readable
    /// header. Without the title when the file name shown beside it says the same.
    /// </summary>
    public string Credits(string fileName) => string.Join("  ·  ", new[]
    {
        Letters(Title) == Letters(Path.GetFileNameWithoutExtension(fileName)) ? string.Empty : Title,
        string.Join(", ", new[] { Author, Released }.Where(text => text.Length > 0)),
    }.Where(text => text.Length > 0));

    private static string Letters(string text) => string.Concat(text.Where(char.IsLetterOrDigit)).ToUpperInvariant();

    /// <summary>"3:57  19 songs  STIL", whichever of them there is.</summary>
    public string Facts => string.Join("  ", new[]
    {
        Length is TimeSpan length ? $"{(int)length.TotalMinutes}:{length.Seconds:00}" : string.Empty,
        Songs > 1 ? $"{Songs} songs" : string.Empty,
        HasStil ? "STIL" : string.Empty,
    }.Where(text => text.Length > 0));
}

/// <summary>
/// The details of a folder's tunes: the headers of any folder, and what HVSC knows
/// about them when the folder lies in a collection, however it was reached.
/// </summary>
internal static class FolderDetails
{
    private const int BatchSize = 100;

    /// <summary>
    /// Reads them in batches, in the order given, so a long folder fills from the
    /// top. Slow on a network share: for a background thread. Throws only when cancelled.
    /// </summary>
    public static IEnumerable<IReadOnlyList<TuneDetails>> Read(IReadOnlyList<string> files, string? hvscRoot, CancellationToken cancel)
    {
        if (files.Count == 0)
            yield break;

        (HvscCollection collection, string folder, Dictionary<string, (TimeSpan? First, TimeSpan?[] All)> lengths) = Collection(files[0], hvscRoot);
        foreach (string[] batch in files.Chunk(BatchSize))
        {
            var details = new TuneDetails[batch.Length];
            Parallel.For(0, batch.Length, new ParallelOptions { MaxDegreeOfParallelism = 4, CancellationToken = cancel }, i =>
                details[i] = ReadOne(batch[i], folder, collection.StilPath, lengths));
            yield return details;
        }
    }

    private static TuneDetails ReadOne(string file, string folder, string? stilPath, Dictionary<string, (TimeSpan? First, TimeSpan?[] All)> lengths)
    {
        byte[] header = new byte[TuneIndex.HeaderLength];
        FoundTune tune = TuneIndex.ReadHeader(file, file, header);
        bool known = header.AsSpan(1).StartsWith("SID"u8);
        int songs = known ? BinaryPrimitives.ReadUInt16BigEndian(header.AsSpan(0x0E)) : 0;
        int start = known ? Math.Max(1, (int)BinaryPrimitives.ReadUInt16BigEndian(header.AsSpan(0x10))) : 1;

        TimeSpan? length = null;
        bool stil = false;
        if (folder.Length > 0)
        {
            string path = folder + Path.GetFileName(file);
            if (lengths.TryGetValue(path, out (TimeSpan? First, TimeSpan?[] All) found))
                length = start <= found.All.Length ? found.All[start - 1] : found.First;
            stil = stilPath is not null && HasStil(stilPath, path);
        }
        return new TuneDetails(tune.Title, tune.Author, tune.Released, songs, length, stil);
    }

    private static bool HasStil(string stilPath, string path)
    {
        try
        {
            return HvscDatabaseIndex.HasStilEntry(stilPath, path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    /// <summary>The collection the folder is in, its HVSC path with a slash at the end, and its tunes' lengths.</summary>
    private static (HvscCollection, string Folder, Dictionary<string, (TimeSpan? First, TimeSpan?[] All)>) Collection(string file, string? hvscRoot)
    {
        var none = new Dictionary<string, (TimeSpan? First, TimeSpan?[] All)>();
        try
        {
            HvscCollection collection = HvscCollection.Resolve(file, hvscRoot);
            if (collection.RelativePath is not string relative)
                return (HvscCollection.None, string.Empty, none);

            string folder = relative[..(relative.LastIndexOf('/') + 1)];
            if (collection.SongLengthsPath is not string database)
                return (collection, folder, none);

            var lengths = new Dictionary<string, (TimeSpan? First, TimeSpan?[] All)>(StringComparer.OrdinalIgnoreCase);
            foreach ((string path, string line) in HvscDatabaseIndex.SongLengthsIn(database, folder))
            {
                TimeSpan?[] all = [.. SongLengthDatabase.ParseLengthList(line[(line.IndexOf('=') + 1)..].Trim())];
                if (all.Length > 0)
                    lengths.TryAdd(path, (all[0], all));
            }
            return (collection, folder, lengths);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            // The headers alone, then.
            return (HvscCollection.None, string.Empty, none);
        }
    }
}
