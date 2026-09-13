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

        string state = Rendering ? "rendering" : Complete ? "complete" : LastResult < 0 ? "error" : "partial";
        string mode = PlayingFromCache ? "cache-play" : "live";
        string rendered = Format(Rendered);
        string total = Total > TimeSpan.Zero ? Format(Total) : "?:??";
        string pos = Format(Position);
        string path = string.IsNullOrWhiteSpace(WavPath) ? string.Empty : $" | wav {Path.GetFileName(WavPath)}";
        return $"{state}, {mode}, pos {pos}, rendered {rendered}/{total}{path}";
    }

    private static string Format(TimeSpan value) => $"{(int)value.TotalMinutes:00}:{value.Seconds:00}";
}
