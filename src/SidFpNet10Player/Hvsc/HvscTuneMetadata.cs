using SidFpNet10Player.Model;
using SidFpNet10Player.Text;

namespace SidFpNet10Player.Hvsc;

public sealed record HvscTuneMetadata(
    SongLengthInfo? SongLengths,
    StilInfo? Stil,
    string? SongLengthDatabasePath,
    string? StilDatabasePath)
{
    public static HvscTuneMetadata Empty { get; } = new(null, null, null, null);

    public static HvscTuneMetadata Load(string sidFilePath, SidTuneInfo tuneInfo, string? hvscRootFolder)
    {
        SongLengthInfo? songLengths = null;
        StilInfo? stil = null;
        string? songLengthDatabasePath = null;
        string? stilDatabasePath = null;

        try
        {
            songLengthDatabasePath = HvscDatabaseLocator.FindSonglengthsDatabase(sidFilePath, hvscRootFolder);
            songLengths = SongLengthDatabase.FindForSid(sidFilePath, tuneInfo, hvscRootFolder);
        }
        catch
        {
            songLengths = null;
        }

        try
        {
            stilDatabasePath = HvscDatabaseLocator.FindStilDatabase(sidFilePath, hvscRootFolder);
            stil = StilDatabase.FindForSid(sidFilePath, tuneInfo, hvscRootFolder);
        }
        catch
        {
            stil = null;
        }

        return new HvscTuneMetadata(songLengths, stil, songLengthDatabasePath, stilDatabasePath);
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

    public string GetLengthSummary(int currentSong)
    {
        TimeSpan? current = GetCurrentSongLength(currentSong);
        if (current is not null)
            return $"{TimeFormat.SongLength(current.Value)}  ({SongLengths!.Lengths.Count} entr{(SongLengths.Lengths.Count == 1 ? "y" : "ies")})";

        if (SongLengths is not null)
            return $"no entry for subtune {currentSong}";

        return SongLengthDatabasePath is null
            ? "Songlengths.md5 not found"
            : "not found in Songlengths.md5";
    }

    /// <summary>The text of the HVSC info screen (I) for this tune, one entry per line.</summary>
    public IReadOnlyList<string> DescribeFor(SidTuneInfo info)
    {
        List<string> lines = new();

        lines.Add("Song length database");
        lines.Add("--------------------");
        if (SongLengths is null)
        {
            if (SongLengthDatabasePath is null)
            {
                lines.Add("Songlengths.md5 was not found.");
                lines.Add("Expected location with the configured HVSC root:");
                lines.Add("  <HVSC root>/DOCUMENTS/Songlengths.md5");
            }
            else
            {
                lines.Add($"Database : {SongLengthDatabasePath}");
                lines.Add("Result   : database loaded, but this tune's MD5 was not found.");
                lines.Add($"Tune MD5 : {info.Md5}");
            }
        }
        else
        {
            TimeSpan? current = SongLengths.GetLengthForSubtune(info.CurrentSong);
            lines.Add($"Database : {SongLengths.DatabasePath}");
            lines.Add($"Matched  : {SongLengths.MatchedMd5}");
            lines.Add($"HVSC path: {SongLengths.HvscPath ?? "-"}");
            lines.Add($"Current  : subtune #{info.CurrentSong} = {(current is null ? "-" : TimeFormat.SongLength(current.Value))}");
            lines.Add($"All      : {SongLengths.FormatLengthList()}");
        }

        lines.Add(string.Empty);
        lines.Add("STIL");
        lines.Add("----");
        if (Stil is null)
        {
            if (StilDatabasePath is null)
            {
                lines.Add("STIL.txt was not found.");
                lines.Add("Expected location with the configured HVSC root:");
                lines.Add("  <HVSC root>/DOCUMENTS/STIL.txt");
            }
            else
            {
                lines.Add($"Database : {StilDatabasePath}");
                lines.Add("Result   : database loaded, but no STIL entry was found for this tune.");
            }
        }
        else
        {
            lines.Add($"Database : {Stil.DatabasePath}");
            lines.Add($"HVSC path: {Stil.HvscPath}");
            lines.Add(string.Empty);

            if (Stil.CurrentSubtuneLines.Count > 0)
            {
                lines.Add($"Current subtune #{info.CurrentSong}");
                lines.Add("----------------");
                lines.AddRange(Stil.CurrentSubtuneLines);
                lines.Add(string.Empty);
            }

            if (Stil.EntryLines.Count > 0)
            {
                lines.Add("Full STIL entry");
                lines.Add("---------------");
                lines.AddRange(Stil.EntryLines);
            }
            else
            {
                lines.Add("This tune has no STIL entry of its own.");
            }

            // For many tunes the folder comment is the only STIL text that exists.
            if (Stil.DirectoryLines.Count > 0)
            {
                lines.Add(string.Empty);
                lines.Add("Folder comment");
                lines.Add("--------------");
                lines.AddRange(Stil.DirectoryLines);
            }
        }

        return lines;
    }

    public string GetDatabaseSummary()
    {
        List<string> parts = new();

        if (SongLengths is not null)
            parts.Add("songlengths=matched");
        else if (SongLengthDatabasePath is not null)
            parts.Add("songlengths=db only");
        else
            parts.Add("songlengths=no");

        if (Stil is not null)
            parts.Add("STIL=matched");
        else if (StilDatabasePath is not null)
            parts.Add("STIL=db only");
        else
            parts.Add("STIL=no");

        return string.Join(", ", parts);
    }
}
