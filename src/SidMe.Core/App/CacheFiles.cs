using System.Text;
using SidMe.Hvsc;
using SidMe.Model;

namespace SidMe.App;

/// <summary>Where a PCM cache render goes and how long it should be.</summary>
internal static class CacheFiles
{
    /// <summary>Used when HVSC has no length for the subtune.</summary>
    public static readonly TimeSpan DefaultTargetLength = TimeSpan.FromMinutes(3);

    /// <summary>How much of the tune's file name a WAV name keeps, in UTF-16 units.</summary>
    internal const int MaxStemLength = 64;

    /// <summary>LocalAppData/SidMe/WAV, or the same under the temp folder when there is no LocalAppData.</summary>
    public static string DefaultFolder
    {
        get
        {
            string baseFolder = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            if (string.IsNullOrWhiteSpace(baseFolder))
                baseFolder = Path.GetTempPath();

            return Path.Combine(baseFolder, "SidMe", "WAV");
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
    public static string WavPathFor(string sidFile, SidTuneInfo info, string folder, VoiceSet voices = default)
    {
        // Named after the tune, so a folder of exports says which is which; they
        // used to be named by MD5 alone. The first eight digits of the MD5 keep two
        // tunes of the same name apart. Utf8Z substitutes "-" for an empty native
        // string, so the MD5 is validated rather than tested for emptiness.
        string stem = Path.GetFileNameWithoutExtension(sidFile);
        foreach (char c in Path.GetInvalidFileNameChars())
            stem = stem.Replace(c, '_');

        int song = info.CurrentSong <= 0 ? 1 : info.CurrentSong;
        string tag = SongLengthDatabase.IsMd5(info.Md5) ? $"_{info.Md5[..8].ToLowerInvariant()}" : string.Empty;

        // An excerpt never replaces the whole song: "_voices-1-3", chip by chip.
        string heard = voices.Muted == 0 ? string.Empty
            : "_voices" + string.Concat(voices.Voices.Where(voice => !voices.IsMuted(voice))
                .Select(voice => $"-{(voices.Chips > 1 ? $"{voice.Chip + 1}." : string.Empty)}{(voice.IsSamples ? "s" : voice.Number + 1)}"));
        // A v5 excerpt can name 59 individual voices. Keep the short,
        // readable forms, but encode a long list losslessly in hexadecimal.
        if (heard.Length > 80)
            heard = $"_muted-{voices.Chips}sid-{voices.Muted:x}";
        string suffix = $"_song{song}{tag}{heard}.wav";

        // A three-chip excerpt can have a 70-byte suffix. Leave room for it
        // under the Linux name limit, keeping the Windows stem bound as well.
        int bytes = Encoding.UTF8.GetByteCount(suffix), units = 0;
        foreach (Rune rune in stem.EnumerateRunes())
        {
            if (bytes + rune.Utf8SequenceLength > 255 || units + rune.Utf16SequenceLength > MaxStemLength)
                break;
            bytes += rune.Utf8SequenceLength;
            units += rune.Utf16SequenceLength;
        }
        return Path.Combine(folder, string.Concat(stem.AsSpan(0, units), suffix));
    }
}
