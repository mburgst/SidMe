using SidMe.Model;
using SidMe.Text;

namespace SidMe.Hvsc;

/// <param name="SongLengthError">Why Songlengths.md5 could not be read, when it could not.</param>
/// <param name="StilError">Why STIL.txt could not be read, when it could not.</param>
public sealed record HvscTuneMetadata(
    SongLengthInfo? SongLengths,
    StilInfo? Stil,
    string? SongLengthDatabasePath,
    string? StilDatabasePath,
    string? SongLengthError = null,
    string? StilError = null)
{
    public static HvscTuneMetadata Empty { get; } = new(null, null, null, null);

    public static HvscTuneMetadata Load(string sidFilePath, SidTuneInfo tuneInfo, string? hvscRootFolder) =>
        Load(sidFilePath, tuneInfo, hvscRootFolder, null);

    internal static HvscTuneMetadata Load(string sidFilePath, SidTuneInfo tuneInfo, string? hvscRootFolder,
        ReadOnlyMemory<byte>? loadedData)
    {
        HvscCollection collection;
        try
        {
            collection = HvscCollection.Resolve(sidFilePath, hvscRootFolder);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return Empty;
        }

        SongLengthInfo? songLengths = null;
        string? songLengthError = null;
        string? fileKey = null;
        if (collection.SongLengthsPath is string songLengthsPath)
        {
            try
            {
                songLengths = SongLengthDatabase.Lookup(songLengthsPath, sidFilePath, tuneInfo, loadedData, out fileKey,
                    collection.LocalLengths ? collection.RelativePath : null);
            }
            catch (Exception ex)
            {
                // Recorded, not swallowed: with the path known and no result, the
                // screens used to say the tune was not in the database when the
                // database could not even be read (locked during an HVSC update,
                // access denied, a network share gone). Any exception, not only
                // I/O: metadata is optional, and a lookup failure must never stop
                // a tune from loading or a root from being set.
                songLengthError = ex.Message;
            }
        }

        StilInfo? stil = null;
        string? stilError = null;
        if (collection.StilPath is string stilPath)
        {
            // STIL is keyed by HVSC path. The tune's place in its collection comes
            // first, then the path Songlengths.md5 records for the same file: a tune
            // copied out of HVSC has no collection, but its MD5 still finds it, and
            // the info screen used to say STIL had no entry for it without looking.
            try
            {
                string? local = collection.LocalStil ? collection.RelativePath : null;
                // An unavailable or pathless catalogue cannot contradict a
                // local STIL entry. A known different tune at this path can.
                if (local is not null && collection.LocalLengths && fileKey is not null
                    && songLengthError is null && collection.SongLengthsPath is string database)
                {
                    string? matched = songLengths?.HvscPath;
                    if (local != matched && ((matched is not null && !local.Equals(matched, StringComparison.OrdinalIgnoreCase))
                        || HvscDatabaseIndex.DeclaresPath(database, local, fileKey)))
                        local = null;
                }
                if (local is not null)
                    stil = StilDatabase.Lookup(stilPath, local, tuneInfo, collection.StilLengthsPath,
                        songLengthError is null ? fileKey : null);

                // A folder comment alone must not hide a renamed tune's own
                // text. Even a change of case may disambiguate a STIL key.
                if (stil is not { EntryLines.Count: > 1 } && collection.StilLengthsPath is string paired)
                {
                    var identity = paired == collection.SongLengthsPath ? songLengths
                        : SongLengthDatabase.Lookup(paired, sidFilePath, tuneInfo, loadedData);
                    if (identity?.HvscPath is string original && original != local)
                    {
                        var match = StilDatabase.Lookup(stilPath, original, tuneInfo, paired, identity.MatchedMd5);
                        if (stil is null)
                            stil = match;
                        else if (match is { EntryLines.Count: > 1 })
                            stil = stil.DirectoryLines.Count > 0 ? match with { DirectoryLines = stil.DirectoryLines } : match;
                    }
                }
            }
            catch (Exception ex)
            {
                stilError = ex.Message;
            }
        }

        return new HvscTuneMetadata(songLengths, stil, collection.SongLengthsPath, collection.StilPath, songLengthError, stilError);
    }

    /// <summary>
    /// Re-slices the already-loaded STIL entry for a different subtune. Changing
    /// subtune used to call <see cref="Load"/> again, which re-hashes the .sid and
    /// linearly rescans both multi-megabyte HVSC databases on the UI thread. Nothing
    /// in this record depends on the subtune except which STIL block is shown.
    /// </summary>
    public HvscTuneMetadata WithSubtune(int subtune) => Stil is null
        ? this
        : this with
        {
            Stil = Stil with
            {
                CurrentSubtuneLines = StilDatabase.ExtractCurrentSubtune(Stil.EntryLines, subtune <= 0 ? 1 : subtune)
            }
        };

    public TimeSpan? GetCurrentSongLength(int currentSong) => SongLengths?.GetLengthForSubtune(currentSong);

    private bool UseFileLength(SidTuneInfo info) =>
        info.FileSongLength is not null && GetCurrentSongLength(info.CurrentSong).GetValueOrDefault() <= TimeSpan.Zero;

    internal string GetLengthSummary(SidTuneInfo info) => UseFileLength(info)
        ? $"{TimeFormat.SongLength(info.FileSongLength!.Value)} (SID file)"
        : GetLengthSummary(info.CurrentSong);

    public string GetLengthSummary(int currentSong)
    {
        TimeSpan? current = GetCurrentSongLength(currentSong);
        if (current is not null)
            return $"{TimeFormat.SongLength(current.Value)}  ({SongLengths!.Lengths.Count} entr{(SongLengths.Lengths.Count == 1 ? "y" : "ies")})";

        if (SongLengths is not null)
            return $"no entry for subtune {currentSong}";

        if (SongLengthError is not null)
            return "Songlengths.md5 could not be read";

        return SongLengthDatabasePath is null
            ? "Songlengths.md5 not found"
            : "not found in Songlengths.md5";
    }

    /// <summary>
    /// The text of the HVSC info screen (I) for this tune, one entry per line: what
    /// STIL says, the song being played first, then the lengths, and where it all
    /// comes from last.
    /// </summary>
    public IReadOnlyList<string> DescribeFor(SidTuneInfo info)
    {
        List<string> lines = [];

        void Part(string title)
        {
            if (lines.Count > 0)
                lines.Add(string.Empty);
            lines.Add($"── {title} ──");
        }

        if (Stil is null)
        {
            Part("STIL");
            lines.Add(StilDatabasePath is null ? "STIL.txt was not found. It is expected as <HVSC root>/DOCUMENTS/STIL.txt."
                : StilError is not null ? $"STIL.txt could not be read: {StilError}"
                : "STIL has no entry for this tune.");
        }
        else
        {
            bool all = Stil.EntryLines.SequenceEqual(Stil.CurrentSubtuneLines);
            if (Stil.CurrentSubtuneLines.Count > 0 && !all)
            {
                Part($"STIL, song {info.CurrentSong}");
                lines.AddRange(Stil.CurrentSubtuneLines);
            }

            Part(all || Stil.CurrentSubtuneLines.Count == 0 ? "STIL" : "STIL, the whole entry");
            if (Stil.EntryLines.Count > 0)
                lines.AddRange(Stil.EntryLines);
            else
                lines.Add("This tune has no STIL entry of its own.");

            // For many tunes the folder comment is the only STIL text that exists.
            if (Stil.DirectoryLines.Count > 0)
            {
                Part("STIL about the folder");
                lines.AddRange(Stil.DirectoryLines);
            }
        }

        Part("Song lengths");
        if (UseFileLength(info))
            lines.Add($"Song {info.CurrentSong} from SID file: {TimeFormat.SongLength(info.FileSongLength!.Value)}");
        if (SongLengths is not null)
            lines.Add(SongLengths.FormatLengthList());
        else
        {
            lines.Add(SongLengthDatabasePath is null ? "Songlengths.md5 was not found. It is expected as <HVSC root>/DOCUMENTS/Songlengths.md5."
                : SongLengthError is not null ? $"Songlengths.md5 could not be read: {SongLengthError}"
                : "Songlengths.md5 does not know this tune.");
        }

        Part("Source");
        if ((Stil?.HvscPath ?? SongLengths?.HvscPath) is string path)
            lines.Add($"HVSC path: {path}");
        lines.Add($"MD5: {SongLengths?.MatchedMd5 ?? info.Md5}");
        if (SongLengthDatabasePath is not null)
            lines.Add(SongLengthDatabasePath);
        if (StilDatabasePath is not null)
            lines.Add(StilDatabasePath);
        return lines;
    }

    public string GetDatabaseSummary()
    {
        List<string> parts = new();

        if (SongLengths is not null)
            parts.Add("songlengths=matched");
        else if (SongLengthError is not null)
            parts.Add("songlengths=unreadable");
        else if (SongLengthDatabasePath is not null)
            parts.Add("songlengths=db only");
        else
            parts.Add("songlengths=no");

        if (Stil is not null)
            parts.Add("STIL=matched");
        else if (StilError is not null)
            parts.Add("STIL=unreadable");
        else if (StilDatabasePath is not null)
            parts.Add("STIL=db only");
        else
            parts.Add("STIL=no");

        return string.Join(", ", parts);
    }
}
