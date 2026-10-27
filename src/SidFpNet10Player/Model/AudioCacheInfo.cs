using SidFpNet10Player.Text;

namespace SidFpNet10Player.Model;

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

    public string ToShortString()
    {
        if (!Enabled)
            return "off";

        // A complete cache that is busy is being exported: its samples are final.
        string state = Rendering ? (Complete ? "writing WAV" : "rendering") : Complete ? "complete" : LastResult < 0 ? "error" : "partial";
        string mode = PlayingFromCache ? "cache-play" : "live";
        string rendered = TimeFormat.Clock(Rendered);
        string total = Total > TimeSpan.Zero ? TimeFormat.Clock(Total) : "?:??";
        string pos = TimeFormat.Clock(Position);
        string path = string.IsNullOrWhiteSpace(WavPath) ? string.Empty : $" | wav {Path.GetFileName(WavPath)}";
        return $"{state}, {mode}, pos {pos}, rendered {rendered}/{total}{path}";
    }
}
