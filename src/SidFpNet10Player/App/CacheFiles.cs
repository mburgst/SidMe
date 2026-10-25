using SidFpNet10Player.Hvsc;
using SidFpNet10Player.Model;

namespace SidFpNet10Player.App;

/// <summary>Where a PCM cache render goes and how long it should be.</summary>
internal static class CacheFiles
{
    /// <summary>Used when HVSC has no length for the subtune.</summary>
    public static readonly TimeSpan DefaultTargetLength = TimeSpan.FromMinutes(3);

    /// <summary>LocalAppData/SidFpNet10Player/Cache, or the temp folder when there is no LocalAppData.</summary>
    public static string DefaultFolder
    {
        get
        {
            string baseFolder = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            if (string.IsNullOrWhiteSpace(baseFolder))
                baseFolder = Path.GetTempPath();

            return Path.Combine(baseFolder, "SidFpNet10Player", "Cache");
        }
    }

    /// <summary>The song length from HVSC when it has one, otherwise three minutes.</summary>
    public static TimeSpan TargetLength(HvscTuneMetadata metadata, int currentSong)
    {
        TimeSpan? fromDatabase = metadata.GetCurrentSongLength(currentSong);
        return fromDatabase is not null && fromDatabase.Value > TimeSpan.Zero
            ? fromDatabase.Value
            : DefaultTargetLength;
    }

    /// <summary>
    /// <c>&lt;md5&gt;_song&lt;n&gt;.wav</c> in <paramref name="folder"/>, falling back to the file
    /// name when the tune has no usable MD5. Does not create the folder.
    /// </summary>
    public static string WavPathFor(string sidFile, SidTuneInfo info, string folder)
    {
        // Utf8Z substitutes "-" for an empty native string, so an emptiness test never
        // fires and every tune without an MD5 shared a single cache file. Validate the
        // value instead.
        string stem = SongLengthDatabase.IsMd5(info.Md5)
            ? info.Md5
            : Path.GetFileNameWithoutExtension(sidFile);

        foreach (char c in Path.GetInvalidFileNameChars())
            stem = stem.Replace(c, '_');

        int song = info.CurrentSong <= 0 ? 1 : info.CurrentSong;
        return Path.Combine(folder, $"{stem}_song{song}.wav");
    }
}
