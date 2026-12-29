using SidMe.Text;

namespace SidMe.Model;

public sealed record AudioCacheInfo(
    bool Enabled,
    bool Rendering,
    bool Complete,
    bool PlayingFromCache,
    TimeSpan Rendered,
    TimeSpan Total,
    TimeSpan Position,
    ulong RenderedSamples,
    ulong TotalSamples,
    int LastResult,
    string WavPath,
    string LastError)
{
    public static AudioCacheInfo Empty { get; } = new(
        false,
        false,
        false,
        false,
        TimeSpan.Zero,
        TimeSpan.Zero,
        TimeSpan.Zero,
        0,
        0,
        0,
        string.Empty,
        string.Empty);

    /// <summary>A usable PCM cache whose last WAV export failed.</summary>
    public bool ExportFailed => Complete && LastResult < 0;

    public string ToShortString()
    {
        if (!Enabled)
            return "off";

        // A complete cache that is busy is being exported: its samples are final.
        string state = Rendering ? (Complete ? "writing WAV" : "rendering")
            : ExportFailed ? "complete, WAV failed" : Complete ? "complete" : LastResult < 0 ? "error" : "partial";
        // The position only while playing from the cache. In live mode the cursor
        // stands wherever the last cache playback left it, and printing it put a
        // second, different playing position next to the Time row.
        string Format(TimeSpan value) => TimeFormat.Position(value, Total, wholeSeconds: true);
        string mode = PlayingFromCache ? $"cache-play at {Format(Position)}" : "live";
        string rendered = Format(Rendered);
        string total = Total > TimeSpan.Zero ? Format(Total) : "?:??";
        string path = string.IsNullOrWhiteSpace(WavPath) ? string.Empty : $" | wav {Path.GetFileName(WavPath)}";
        return $"{state}, {mode}, rendered {rendered}/{total}{path}";
    }
}
