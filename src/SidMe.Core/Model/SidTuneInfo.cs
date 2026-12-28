namespace SidMe.Model;

public readonly record struct SidChipInfo(ushort Address, string Requested, string Effective);

public sealed record SidTuneInfo(
    string Title,
    string Author,
    string Released,
    string Format,
    string Clock,
    string Compatibility,
    string SidModel1,
    string SidModel2,
    string SidModel3,
    string Md5,
    int Songs,
    int StartSong,
    int CurrentSong,
    int SidChips,
    ushort SidBase1,
    ushort SidBase2,
    ushort SidBase3,
    ushort LoadAddress,
    ushort InitAddress,
    ushort PlayAddress,
    uint DataFileLength,
    uint C64DataLength,
    string Speed,
    string KernalRom,
    string BasicRom,
    string ChargenRom,
    int InstalledSids,
    string EffectiveSidModel1,
    string EffectiveSidModel2,
    string EffectiveSidModel3,
    uint FileSongLengthMs)
{
    /// <summary>Installed SIDs beyond the three described by the original tune info fields.</summary>
    public IReadOnlyList<SidChipInfo> AdditionalSids { get; internal init; } = [];

    /// <summary>Actual routing when settings add chips to those in the file header.</summary>
    public IReadOnlyList<ushort> ConfiguredBases { get; internal init; } = [];

    public static SidTuneInfo Empty { get; } = new(
        "-", "-", "-", "-", "-", "-", "-", "-", "-", "-",
        0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0,
        "-", "-", "-", "-",
        0, "-", "-", "-", 0);

    /// <summary>The current song's length from the file itself, which only PSID v5 files carry.</summary>
    public TimeSpan? FileSongLength => FileSongLengthMs > 0 ? TimeSpan.FromMilliseconds(FileSongLengthMs) : null;

    /// <summary>
    /// What the engine installed, with the tune's own request in brackets when the
    /// two differ. Most HVSC tunes declare UNKNOWN or ANY, so the request alone
    /// says nothing about what is being heard.
    /// </summary>
    public string DescribeSidModels()
    {
        if (InstalledSids <= 0)
            return $"{SidModel1}, {SidModel2}, {SidModel3}";

        IEnumerable<string> parts = new[]
        {
            (Effective: EffectiveSidModel1, Requested: SidModel1),
            (Effective: EffectiveSidModel2, Requested: SidModel2),
            (Effective: EffectiveSidModel3, Requested: SidModel3),
        }
        .Take(InstalledSids)
        .Concat(AdditionalSids.Select(chip => (chip.Effective, chip.Requested)))
        .Select(p => string.Equals(p.Effective, p.Requested, StringComparison.OrdinalIgnoreCase)
            ? p.Effective
            : $"{p.Effective} (tune: {p.Requested})");

        return string.Join(", ", parts);
    }
}
