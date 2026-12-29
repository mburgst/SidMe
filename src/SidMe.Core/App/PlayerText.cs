using SidMe.Config;
using SidMe.Hvsc;
using SidMe.Model;
using SidMe.Players;
using SidMe.Text;

namespace SidMe.App;

/// <summary>What both user interfaces say about the player, in one wording.</summary>
internal static class PlayerText
{
    /// <summary>
    /// The playback state and what auto-advance will do. "auto-advance on" alone
    /// promised a move that never came for a song without an HVSC length, which
    /// is every song on a first run without HVSC.
    /// </summary>
    public static string State(bool hasTune, bool playing, SidTuneInfo info, bool autoAdvance, bool hasLength, string playOrder = PlayOrders.Folder, VoiceSet voices = default) =>
        (hasTune ? (playing ? "Playing" : "Stopped/Paused") : "No tune")
        // The subtune was shown nowhere an 80x24 window reaches, while N, P and
        // auto-advance kept changing it.
        + (hasTune && info.Songs > 1 ? $" song {info.CurrentSong}/{info.Songs}" : string.Empty)
        + (hasTune && voices.Muted != 0 ? VoiceStatus(voices.Status()) : string.Empty)
        + (!autoAdvance ? ", auto-advance off"
            : hasTune && !hasLength ? ", auto-advance on (no song length, plays on)"
            : ", auto-advance on")
        + PlayOrders.StateSuffix(playOrder);

    private static string VoiceStatus(string note) => $", {char.ToLowerInvariant(note[0])}{note[1..^1]}";

    /// <summary>
    /// The file name, then its folder. The full path came first and was clipped at
    /// the window edge, which on a deep HVSC path cut off exactly the part that
    /// PgDn and auto-advance change.
    /// </summary>
    public static string File(string? path)
    {
        if (string.IsNullOrEmpty(path))
            return "<none loaded>";

        string? folder = Path.GetDirectoryName(path);
        return string.IsNullOrEmpty(folder) ? Path.GetFileName(path) : $"{Path.GetFileName(path)}  in {folder}";
    }

    /// <summary>
    /// The clock, followed by the song's HVSC length when there is one. The length
    /// was only on the Song length info row, which an 80x25 terminal does not show.
    /// </summary>
    public static string Time(TimeSpan time, TimeSpan? length)
    {
        if (length is not TimeSpan end)
            return TimeFormat.ClockTenths(time);
        if (end > TimeSpan.Zero && end < TimeSpan.FromSeconds(1))
            return $"{TimeFormat.Clock(time)}.{time.Milliseconds:000} / {TimeFormat.Clock(end)}.{end.Milliseconds:000}";
        return $"{TimeFormat.ClockTenths(time)} / {TimeFormat.ClockTenths(end)}";
    }

    public static string Hex16(ushort value) => $"${value:X4}";
    public static string HexSidBase(ushort value) => value == 0 ? "-" : Hex16(value);

    private static string SidBases(SidTuneInfo info)
    {
        if (info.ConfiguredBases.Count == 0)
            return $"{HexSidBase(info.SidBase1)}, {HexSidBase(info.SidBase2)}, {HexSidBase(info.SidBase3)}"
                + string.Concat(info.AdditionalSids.Select(chip => ", " + HexSidBase(chip.Address)));

        string installed = string.Join(", ", info.ConfiguredBases.Select(HexSidBase));
        ushort[] declared = [info.SidBase1, info.SidBase2, info.SidBase3];
        string file = string.Join(", ", declared.Where(address => address != 0).Select(HexSidBase));
        return $"{installed} (file: {file})";
    }

    /// <summary>The tune's details, what a tune is first: an 80x25 window has room for the first five.</summary>
    public static IReadOnlyList<(string Key, string Value)> TuneRows(SidTuneInfo info, HvscTuneMetadata hvsc, SidHeader? header = null, MusicRoutine? routine = null) =>
    [
        ("Title", info.Title),
        ("Author", info.Author),
        ("Released", info.Released),
        ("Songs", info.Songs == 0 ? "-" : $"{info.CurrentSong}/{info.Songs} (default {info.StartSong})"),
        ("Song length", info.Songs == 0 ? "-" : hvsc.GetLengthSummary(info)),
        ("Memory", MemoryMap.For(info)?.Describe() ?? "-"),
        ("Music routine", info.Songs == 0 ? "-" : routine?.Describe() ?? "not recognised"),
        ("Free memory", header?.DescribeFree() ?? "-"),
        ("Load/Init/Play", info.Songs == 0 ? "-" : $"{Hex16(info.LoadAddress)} / {Hex16(info.InitAddress)} / {(info.PlayAddress == 0 ? "none, init sets up an interrupt" : Hex16(info.PlayAddress))}"),
        ("Format", header is null ? info.Format : $"{info.Format}, version {header.Version}"),
        ("Clock", info.Clock),
        ("Speed", info.Speed),
        ("Play called by", header?.DescribeTiming(info.Songs) ?? "-"),
        ("Compatibility", info.Compatibility),
        ("SID chips", info.SidChips == 0 ? "-" : $"{info.SidChips} declared, {info.InstalledSids} installed"),
        ("SID model(s)", info.DescribeSidModels()),
        ("SID base(s)", SidBases(info)),
        ("Data length", info.DataFileLength == 0 ? "-" : $"file {info.DataFileLength:N0} bytes, in memory {info.C64DataLength:N0} bytes"),
        ("MD5", info.Md5),
        .. routine is { About.Length: > 0 } ? [("About routine", routine.About.ReplaceLineEndings("  "))] : Array.Empty<(string, string)>(),
    ];
}
