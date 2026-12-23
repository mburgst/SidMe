using SidFpNet10Player.Hvsc;
using SidFpNet10Player.Model;

namespace SidFpNet10Player.App;

/// <summary>Where a PCM cache render goes and how long it should be.</summary>
internal static class CacheFiles
{
    /// <summary>Used when HVSC has no length for the subtune.</summary>
    public static readonly TimeSpan DefaultTargetLength = TimeSpan.FromMinutes(3);

    /// <summary>How much of the tune's file name a WAV name keeps, in UTF-16 units.</summary>
    internal const int MaxStemLength = 64;

    /// <summary>LocalAppData/SidFpNet10Player/WAV, or the same under the temp folder when there is no LocalAppData.</summary>
    public static string DefaultFolder
    {
        get
        {
            string baseFolder = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            if (string.IsNullOrWhiteSpace(baseFolder))
                baseFolder = Path.GetTempPath();

            return Path.Combine(baseFolder, "SidFpNet10Player", "WAV");
        }
    }

    /// <summary>
    /// The song length from HVSC when it has one, then the one a PSID v5 file
    /// carries itself, otherwise three minutes.
    /// </summary>
    public static TimeSpan TargetLength(HvscTuneMetadata metadata, SidTuneInfo info) =>
        SongLength(metadata, info) ?? DefaultTargetLength;

    /// <summary>The length a song is known to have, HVSC's before the file's own, or null.</summary>
    public static TimeSpan? SongLength(HvscTuneMetadata metadata, SidTuneInfo info) =>
        metadata.GetCurrentSongLength(info.CurrentSong) is TimeSpan fromDatabase && fromDatabase > TimeSpan.Zero
            ? fromDatabase
            : info.FileSongLength;

    /// <summary>
    /// <c>&lt;tune&gt;_song&lt;n&gt;_&lt;first 8 MD5 digits&gt;.wav</c> in <paramref name="folder"/>,
    /// without the MD5 part when the tune has no usable MD5. Does not create the folder.
    /// </summary>
    public static string WavPathFor(string sidFile, SidTuneInfo info, string folder)
    {
        // Named after the tune, so a folder of exports says which is which; they
        // used to be named by MD5 alone. The first eight digits of the MD5 keep two
        // tunes of the same name apart. Utf8Z substitutes "-" for an empty native
        // string, so the MD5 is validated rather than tested for emptiness.
        string stem = Path.GetFileNameWithoutExtension(sidFile);
        foreach (char c in Path.GetInvalidFileNameChars())
            stem = stem.Replace(c, '_');

        // Clipped, or a long file name took the WAV past MAX_PATH on Windows and
        // the 255-byte name limit on Linux, and K failed for it; the MD5 digits
        // keep clipped names apart. 64 UTF-16 units are at most 192 UTF-8 bytes,
        // and a surrogate pair is never cut in half.
        if (stem.Length > MaxStemLength)
            stem = stem[..(char.IsHighSurrogate(stem[MaxStemLength - 1]) ? MaxStemLength - 1 : MaxStemLength)];

        int song = info.CurrentSong <= 0 ? 1 : info.CurrentSong;
        string tag = SongLengthDatabase.IsMd5(info.Md5) ? $"_{info.Md5[..8].ToLowerInvariant()}" : string.Empty;
        return Path.Combine(folder, $"{stem}_song{song}{tag}.wav");
    }
}
