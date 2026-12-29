using System.Globalization;
using SidMe.Text;

namespace SidMe.Measure;

/// <summary>What a run of one of a tune's songs showed.</summary>
internal sealed record TuneMeasurement
{
    public required int Song { get; init; }

    /// <summary>How much of the song was run.</summary>
    public required TimeSpan Length { get; init; }

    public required bool Ntsc { get; init; }
    public required int CyclesPerLine { get; init; }
    public required int CyclesPerFrame { get; init; }

    /// <summary>The player calls the play routine; false when the tune sets up interrupts of its own.</summary>
    public required bool IsCalled { get; init; }

    /// <summary>Calls of the play routine, or interrupts, in a second.</summary>
    public required double CallsPerSecond { get; init; }

    /// <summary>Non-maskable interrupts in a second, which is how samples are mostly played.</summary>
    public required double NmisPerSecond { get; init; }

    /// <summary>Cycles of one call; of all interrupts in a frame for a tune that is not called.</summary>
    public required double AverageCycles { get; init; }
    public required long MostCycles { get; init; }

    /// <summary>The share of the processor's time.</summary>
    public required double Load { get; init; }

    public required long InitCycles { get; init; }
    public required bool InitReturns { get; init; }
    public required bool InitJammed { get; init; }
    public required bool Jammed { get; init; }
    public bool PlayInterrupted { get; init; }

    public required IReadOnlyList<(int First, int Last)> ZeroPage { get; init; }

    /// <summary>What it writes outside its own data, from $0200 up, chips left out.</summary>
    public required IReadOnlyList<(int First, int Last)> Written { get; init; }

    public required int StackBytes { get; init; }
    public required int DataBytes { get; init; }

    /// <summary>How much of its own data the song read or ran, and how much it wrote to.</summary>
    public required int DataUsed { get; init; }
    public required int DataWritten { get; init; }

    public required IReadOnlyList<SidUse> Sids { get; init; }

    /// <summary>The other chips it writes to.</summary>
    public required IReadOnlyList<string> OtherChips { get; init; }

    /// <summary>Where the run does not agree with what the file's header says.</summary>
    public required IReadOnlyList<string> Deviations { get; init; }

    public double AverageLines => AverageCycles / CyclesPerLine;
    public double MostLines => (double)MostCycles / CyclesPerLine;

    /// <summary>The data sheet as rows of a list.</summary>
    public IReadOnlyList<(string Key, string Value)> Rows()
    {
        var rows = new List<(string, string)>
        {
            ("Raster time", MostCycles == 0
                ? (Jammed ? "none observed before the processor stopped" : "no call or interrupt observed")
                : Say($"{AverageLines:0.0} lines on average, {MostLines:0.0} at most, {(IsCalled ? "for a call" : "in a frame")} ({AverageCycles:N0} and {MostCycles:N0} cycles, {CyclesPerFrame / CyclesPerLine} lines are a frame)")),
            ("Processor", InitJammed ? "stopped during init" : Say($"{Load * 100:0.0} % of its time{(InitReturns || IsCalled ? string.Empty : " for the interrupts")}")),
            ("Play calls", InitJammed ? "none, init stopped"
                : PlayInterrupted && CallsPerSecond == 0 ? "first play call did not return"
                : (IsCalled ? Say($"{CallsPerSecond:0.0} a second{PerFrame()}") : Say($"its own interrupts, {CallsPerSecond:0.0} a second"))
                    + (PlayInterrupted ? " before play stopped" : string.Empty)
                    + (NmisPerSecond >= 1 ? Say($", and {NmisPerSecond:N0} NMIs a second") : string.Empty)),
            ("Init", InitJammed ? "processor stopped on a jam instruction"
                : InitReturns ? Say($"{InitCycles:N0} cycles, {InitCycles / (double)CyclesPerFrame:0.0} frames") : "did not return within the measurement window"),
            ("Zero page", ZeroPage.Count == 0 ? "not used" : Ranges(ZeroPage)),
            ("Writes outside", Written.Count == 0 ? "nothing, apart from zero page, stack and chips" : Ranges(Written)),
            ("Stack", Say($"{StackBytes} bytes at most")),
            ("Own data", Say($"this song uses {DataUsed:N0} of {DataBytes:N0} bytes and writes to {DataWritten:N0} of them")),
        };
        foreach (SidUse sid in Sids)
            rows.Add(($"SID ${sid.Base:X4}", sid.Describe(Length)));
        if (OtherChips.Count > 0)
            rows.Add(("Other chips", string.Join(", ", OtherChips)));
        rows.Add(("Against header", Deviations.Count == 0 ? "nothing that contradicts it" : string.Join("; ", Deviations)));
        rows.Add(("Measured", Say($"song {Song}, {TimeFormat.Length(Length)} of it, {(Ntsc ? "NTSC" : "PAL")}, without bad lines and sprites")));
        return rows;
    }

    private string PerFrame()
    {
        double calls = CallsPerSecond * CyclesPerFrame / Clock(Ntsc);
        return Math.Abs(calls - Math.Round(calls)) > 0.02 || calls < 0.5 ? Say($", {calls:0.00} in a frame")
            : Math.Round(calls) == 1 ? ", once a frame" : Say($", {calls:0} in a frame");
    }

    public static double Clock(bool ntsc) => ntsc ? 1022727.14 : 985248.61;

    internal static string Ranges(IReadOnlyList<(int First, int Last)> ranges)
    {
        const int Shown = 12;
        string Address(int address) => address < 0x100 ? $"${address:X2}" : $"${address:X4}";
        string text = string.Join(", ", ranges.Take(Shown).Select(range => range.First == range.Last ? Address(range.First) : $"{Address(range.First)}-{Address(range.Last)}"));
        int bytes = ranges.Sum(range => range.Last - range.First + 1);
        return Say($"{text}{(ranges.Count > Shown ? $" and {ranges.Count - Shown} more" : string.Empty)} ({bytes:N0} {(bytes == 1 ? "byte" : "bytes")})");
    }

    private static string Say(FormattableString text) => text.ToString(CultureInfo.InvariantCulture);
}

/// <summary>What a song did with a SID chip.</summary>
internal sealed class SidUse(int address)
{
    private static readonly string[] Waves = ["triangle", "sawtooth", "pulse", "noise"];

    private readonly SortedSet<int> _voices = [], _filtered = [];
    private int _waves, _modes, _route, _volume;

    public int Base => address;
    public long Writes { get; private set; }
    public long VolumeWrites { get; private set; }
    public long InitWrites { get; private set; }
    private long _initVolumeWrites;
    public IReadOnlyCollection<int> Voices => _voices;
    public IReadOnlyCollection<int> Filtered => _filtered;

    public void EndInit()
    {
        InitWrites = Writes;
        _initVolumeWrites = VolumeWrites;
    }

    public void Write(int register, byte value)
    {
        Writes++;
        switch (register)
        {
            case 4 or 11 or 18 when (value & 0xF0) != 0:
                // A waveform can change during release, with the gate low.
                // Record the selection without claiming a new note started.
                if ((value & 1) != 0)
                    _voices.Add(register / 7 + 1);
                _waves |= value >> 4;
                break;
            case 0x17 or 0x18:
                if (register == 0x17)
                {
                    _route = value & 7;
                }
                else
                {
                    VolumeWrites++;
                    _volume = value;
                }
                if (_route == 0 || (_volume & 0x70) == 0)
                    break;
                _modes |= _volume >> 4 & 7;
                for (int voice = 0; voice < 3; voice++)
                {
                    if ((_route >> voice & 1) != 0)
                        _filtered.Add(voice + 1);
                }
                break;
        }
    }

    public string Describe(TimeSpan length)
    {
        if (Writes == 0)
            return "never written to";

        double seconds = Math.Max(length.TotalSeconds, 0.001);
        var parts = new List<string>
        {
            _voices.Count == 0 ? "no voice started" : $"{(_voices.Count == 1 ? "voice" : "voices")} {string.Join(", ", _voices)}",
        };
        if (_waves != 0)
            parts.Add(string.Join(", ", Waves.Where((_, i) => (_waves >> i & 1) != 0)));
        parts.Add(_filtered.Count == 0 ? "no filter"
            : $"filter on {string.Join(", ", _filtered)} ({string.Join(", ", new[] { "low", "band", "high" }.Where((_, i) => (_modes >> i & 1) != 0))} pass)");
        if (InitWrites > 0)
            parts.Add($"{InitWrites} writes during init");
        long running = Writes - InitWrites;
        parts.Add(running == 0 ? "no further writes"
            : string.Create(CultureInfo.InvariantCulture, $"{running / seconds:N0} register writes a second"));
        // More often than any fade or multispeed player changes it.
        double volumeRate = (VolumeWrites - _initVolumeWrites) / seconds;
        if (volumeRate > 1000)
            parts.Add(string.Create(CultureInfo.InvariantCulture, $"samples through the volume, {volumeRate:N0} a second"));
        return string.Join("; ", parts);
    }
}
