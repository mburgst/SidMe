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
