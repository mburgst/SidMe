using SidMe.Model;

namespace SidMe.Config;

/// <summary>Which emulation backend an option means anything to.</summary>
internal enum OptionScope
{
    /// <summary>Applies to both engines.</summary>
    Any,

    /// <summary>
    /// Nominally an engine option, but SIDLite/cRSID ignores it: digiboost and the
    /// sampling method parameters are unnamed and their bodies commented out in
    /// libsidplayfp's sidlite-emu.cpp.
    /// </summary>
    IgnoredBySidLite,

    /// <summary>A ReSIDfp filter or chip tunable.</summary>
    ReSidFp,
}

/// <summary>One row of the configuration screen.</summary>
/// <param name="Change">Returns a copy with the value stepped by delta (-1 or +1).</param>
internal sealed record ConfigOption(
    string Label,
    Func<SidPlaybackSettings, string> Value,
    Func<SidPlaybackSettings, int, SidPlaybackSettings> Change,
    OptionScope Scope = OptionScope.Any,
    Func<SidPlaybackSettings, double>? UnitValue = null)
{
    public bool Differs(SidPlaybackSettings a, SidPlaybackSettings b) =>
        UnitValue is { } unit ? unit(a) != unit(b) : Value(a) != Value(b);

    /// <summary>The note after the value that says when the option does nothing.</summary>
    public string Suffix(SidPlaybackSettings s)
    {
        bool sidLite = s.EmulationEngine == 1;
        return Scope switch
        {
            OptionScope.IgnoredBySidLite => sidLite ? "  (ignored by SIDLite)" : string.Empty,
            OptionScope.ReSidFp => sidLite ? "  (ignored by SIDLite)" : "  (ReSIDfp only)",
            _ => string.Empty,
        };
    }
}

/// <summary>
/// The configuration screen's rows, in display order. This one table drives the
/// rendering, the editing and the row count; they used to be two parallel switch
/// statements plus a separate count constant, kept in step by hand.
/// </summary>
internal static class ConfigOptions
{
    /// <summary>Grid step for the 0.0 to 1.0 tunables.</summary>
    public const double UnitStep = 0.05;

    public static IReadOnlyList<ConfigOption> All { get; } =
    [
        new("SID emulation engine",
            s => SettingsLabels.Pick(SettingsLabels.EmulationEngines, s.EmulationEngine),
            (s, d) => s with { EmulationEngine = Wrap(s.EmulationEngine + d, SettingsLabels.EmulationEngines.Length) }),
        new("Default C64 model",
            s => SettingsLabels.Pick(SettingsLabels.C64Models, s.DefaultC64Model),
            (s, d) => s with { DefaultC64Model = Wrap(s.DefaultC64Model + d, SettingsLabels.C64Models.Length) }),
        new("Force C64 model",
            s => OnOff(s.ForceC64Model),
            (s, _) => s with { ForceC64Model = !s.ForceC64Model }),
        new("Default SID model",
            s => SettingsLabels.Pick(SettingsLabels.SidModels, s.DefaultSidModel),
            (s, d) => s with { DefaultSidModel = Wrap(s.DefaultSidModel + d, SettingsLabels.SidModels.Length) }),
        new("Force SID model",
            s => OnOff(s.ForceSidModel),
            (s, _) => s with { ForceSidModel = !s.ForceSidModel }),
        new("DigiBoost on 8580",
            s => OnOff(s.DigiBoost),
            (s, _) => s with { DigiBoost = !s.DigiBoost },
            OptionScope.IgnoredBySidLite),
        new("CIA model",
            s => SettingsLabels.Pick(SettingsLabels.CiaModels, s.CiaModel),
            (s, d) => s with { CiaModel = Wrap(s.CiaModel + d, SettingsLabels.CiaModels.Length) }),
        new("Sampling method",
            s => SettingsLabels.Pick(SettingsLabels.SamplingMethods, s.SamplingMethod),
            (s, d) => s with { SamplingMethod = Wrap(s.SamplingMethod + d, SettingsLabels.SamplingMethods.Length) },
            OptionScope.IgnoredBySidLite),
        new("Power-on delay",
            s => s.PowerOnDelay < 0 ? "libsidplayfp default/random" : $"{s.PowerOnDelay} cycles / ${s.PowerOnDelay:X4}",
            (s, d) => s with { PowerOnDelay = StepPowerOnDelay(s.PowerOnDelay, d) }),
        // A tune that declares its own second or third base overrides these, so the
        // effect is only visible on tunes that do not.
        new("2nd SID address",
            s => FormatOptionalAddress(s.SecondSidAddress),
            (s, d) => s with { SecondSidAddress = NextAddress(s.SecondSidAddress, d, s.ThirdSidAddress) }),
        new("3rd SID address",
            s => FormatOptionalAddress(s.ThirdSidAddress),
            (s, d) => s with { ThirdSidAddress = NextAddress(s.ThirdSidAddress, d, s.SecondSidAddress) }),
        new("Clear X/Y before init",
            s => OnOff(s.ClearXyBeforeInit),
            (s, _) => s with { ClearXyBeforeInit = !s.ClearXyBeforeInit }),
        new("SID filter",
            s => OnOff(s.FilterEnabled),
            (s, _) => s with { FilterEnabled = !s.FilterEnabled }),
        Unit("6581 filter curve", s => s.Filter6581Curve, (s, value) => s with { Filter6581Curve = value }),
        Unit("6581 filter range", s => s.Filter6581Range, (s, value) => s with { Filter6581Range = value }),
        Unit("8580 filter curve", s => s.Filter8580Curve, (s, value) => s with { Filter8580Curve = value }),
        new("6581 filter caps",
            s => SettingsLabels.Pick(SettingsLabels.Caps6581, s.Caps6581),
            (s, d) => s with { Caps6581 = Wrap(s.Caps6581 + d, SettingsLabels.Caps6581.Length) },
            OptionScope.ReSidFp),
        new("Combined waveforms",
            s => SettingsLabels.Pick(SettingsLabels.CombinedWaveforms, s.CombinedWaveformsStrength),
            (s, d) => s with { CombinedWaveformsStrength = Wrap(s.CombinedWaveformsStrength + d, SettingsLabels.CombinedWaveforms.Length) },
            OptionScope.ReSidFp),
        new("Strong pulse+saw (6581)",
            s => OnOff(s.StrongPulseSaw),
            (s, _) => s with { StrongPulseSaw = !s.StrongPulseSaw },
            OptionScope.ReSidFp),
        Unit("6581 DAC leakage", s => s.DacLeakage, (s, value) => s with { DacLeakage = value }),
        Unit("6581 wave offset", s => s.Offset6581, (s, value) => s with { Offset6581 = value }),
        Unit("DC-blocker resistance", s => s.DcbRes, (s, value) => s with { DcbRes = value }),
        new("Background noise",
            s => s.NoiseLevel == 0 ? "off" : $"{s.NoiseLevel} of {SidPlaybackSettings.MaxNoiseLevel}",
            (s, d) => s with { NoiseLevel = Math.Clamp(s.NoiseLevel + d, SidPlaybackSettings.MinNoiseLevel, SidPlaybackSettings.MaxNoiseLevel) },
            OptionScope.ReSidFp),
    ];

    /// <summary>What <paramref name="other"/> does differently, in a few words; empty when nothing.</summary>
    public static string Difference(SidPlaybackSettings settings, SidPlaybackSettings other)
    {
        // A model and whether it is forced are two options, and one thing to say.
        const string DefaultPrefix = "Default ", ForcePrefix = "Force ";
        var parts = new List<string>();
        foreach (ConfigOption option in All.Where(option => option.Differs(settings, other)))
        {
            if (settings.EmulationEngine == 1 && other.EmulationEngine == 1 && option.Scope != OptionScope.Any)
                continue;
            string model = option.Label.StartsWith(DefaultPrefix, StringComparison.Ordinal) ? option.Label[DefaultPrefix.Length..]
                : option.Label.StartsWith(ForcePrefix, StringComparison.Ordinal) ? option.Label[ForcePrefix.Length..] : string.Empty;
            if (model.Length == 0)
            {
                parts.Add($"{option.Label} {option.Value(other)}");
                continue;
            }

            bool forced = All.First(each => each.Label == ForcePrefix + model).Value(other) == OnOff(true);
            string value = All.First(each => each.Label == DefaultPrefix + model).Value(other);
            string text = forced ? $"{value} for every tune" : $"{value} unless the tune says otherwise";
            if (!parts.Contains(text))
                parts.Add(text);
        }
        return string.Join(", ", parts);
    }

    /// <summary>
    /// One 0.05 step, landing exactly on the grid. Adding 0.05 to a double drifts:
    /// ten presses down from 0.5 used to store 6.9e-17, shown as "0.00" but sent to
    /// the bridge and written to settings.json as a value that is not zero, and an
    /// edit that clamped there afterwards no longer compared equal.
    /// </summary>
    public static double StepUnit(double value, int delta) =>
        Math.Clamp(Math.Round(value + delta * UnitStep, 2, MidpointRounding.AwayFromZero), 0.0, 1.0);

    /// <summary>
    /// -1 (libsidplayfp's default) below 0, then 256-cycle steps up to the maximum.
    /// Stepping down from 256 used to skip 0 and land on -1, and stepping down from
    /// the 0x1fff maximum left the 256 grid.
    /// </summary>
    public static int StepPowerOnDelay(int value, int delta)
    {
        if (value < 0)
            return delta > 0 ? 0 : -1;

        if (value == 0 && delta < 0)
            return -1;

        if (value >= SidPlaybackSettings.MaxPowerOnDelay && delta < 0)
            return SidPlaybackSettings.MaxPowerOnDelay & ~0xff;

        return Math.Clamp(value + delta * 256, 0, SidPlaybackSettings.MaxPowerOnDelay);
    }

    private static int Wrap(int value, int count)
    {
        if (count <= 0) return 0;
        value %= count;
        return value < 0 ? value + count : value;
    }

    private static ushort NextAddress(ushort current, int delta, ushort occupied)
    {
        ushort next = SidPlaybackSettings.NextExtraSidAddress(current, delta);
        return next != 0 && next == occupied ? SidPlaybackSettings.NextExtraSidAddress(next, delta) : next;
    }

    private static string FormatOptionalAddress(ushort address) => address == 0 ? "auto / from tune" : $"${address:X4}";
    private static ConfigOption Unit(string label, Func<SidPlaybackSettings, double> read,
        Func<SidPlaybackSettings, double, SidPlaybackSettings> write) =>
        new(label, s => FormatUnit(read(s)), (s, d) => write(s, StepUnit(read(s), d)), OptionScope.ReSidFp, read);

    // Keep the familiar grid labels. Hand-edited profiles can lie between
    // steps, so show the exact value there, including in the comparison.
    private static string FormatUnit(double value) => Math.Round(value, 2) == value
        ? $"{value:0.00}" : value.ToString("R", System.Globalization.CultureInfo.CurrentCulture);
    private static string OnOff(bool enabled) => enabled ? "on" : "off";
}
