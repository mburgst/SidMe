using SidFpNet10Player.Interop;

namespace SidFpNet10Player.Model;

public sealed class SidPlaybackSettings
{
    private static readonly ushort[] ExtraSidAddressOptions =
    [
        0x0000,
        0xd420, 0xd440, 0xd460, 0xd480, 0xd4a0, 0xd4c0, 0xd4e0,
        0xd500, 0xd520, 0xd540, 0xd560, 0xd580, 0xd5a0, 0xd5c0, 0xd5e0,
        0xd600, 0xd620, 0xd640, 0xd660, 0xd680, 0xd6a0, 0xd6c0, 0xd6e0,
        0xd700, 0xd720, 0xd740, 0xd760, 0xd780, 0xd7a0, 0xd7c0, 0xd7e0,
        0xde00, 0xde20, 0xde40, 0xde60, 0xde80, 0xdea0, 0xdec0, 0xdee0,
        0xdf00, 0xdf20, 0xdf40, 0xdf60, 0xdf80, 0xdfa0, 0xdfc0, 0xdfe0
    ];

    public int EmulationEngine { get; set; }
    public int DefaultC64Model { get; set; }
    public bool ForceC64Model { get; set; }
    public int DefaultSidModel { get; set; }
    public bool ForceSidModel { get; set; }
    public bool DigiBoost { get; set; }
    public int CiaModel { get; set; }
    public int SamplingMethod { get; set; } = 1;
    public int PowerOnDelay { get; set; } = -1;
    public ushort SecondSidAddress { get; set; }
    public ushort ThirdSidAddress { get; set; }
    public double Filter6581Curve { get; set; } = 0.5;
    public double Filter6581Range { get; set; } = 0.5;
    public double Filter8580Curve { get; set; } = 0.5;
    public bool EnableOld6581Caps { get; set; }
    public int CombinedWaveformsStrength { get; set; }

    // ReSIDfp tunables from libsidplayfp 3.1. The initializers carry
    // ReSIDfpBuilder's own defaults, which is also what makes a settings.json
    // written before these existed load correctly: System.Text.Json leaves
    // absent members at their initializer value instead of zeroing them.
    public double DacLeakage { get; set; } = 1.0;
    public double Offset6581 { get; set; } = 1.0;
    public double DcbRes { get; set; }

    public static SidPlaybackSettings Normalize(SidPlaybackSettings? source)
    {
        SidPlaybackSettings s = source?.Clone() ?? new SidPlaybackSettings();
        s.EmulationEngine = Math.Clamp(s.EmulationEngine, 0, 1);
        s.DefaultC64Model = Math.Clamp(s.DefaultC64Model, 0, 4);
        s.DefaultSidModel = Math.Clamp(s.DefaultSidModel, 0, 1);
        s.CiaModel = Math.Clamp(s.CiaModel, 0, 2);
        s.SamplingMethod = Math.Clamp(s.SamplingMethod, 0, 1);
        s.PowerOnDelay = s.PowerOnDelay < 0 ? -1 : Math.Clamp(s.PowerOnDelay, 0, 0x1fff);
        // 0 means "use the address encoded in the tune". A tune that declares its own
        // base always wins over these, and the selectable addresses are a subset of
        // what libsidplayfp's c64::addExtraSid accepts, so neither can be rejected.
        s.SecondSidAddress = NormalizeExtraSidAddress(s.SecondSidAddress);
        s.ThirdSidAddress = NormalizeExtraSidAddress(s.ThirdSidAddress);
        s.Filter6581Curve = Math.Clamp(s.Filter6581Curve, 0.0, 1.0);
        s.Filter6581Range = Math.Clamp(s.Filter6581Range, 0.0, 1.0);
        s.Filter8580Curve = Math.Clamp(s.Filter8580Curve, 0.0, 1.0);
        s.CombinedWaveformsStrength = Math.Clamp(s.CombinedWaveformsStrength, 0, 2);
        // Clamp only. 0.0 is a legal value the user can dial in, so do not try to
        // rescue it back to the default here; that job belongs to the property
        // initializers above.
        s.DacLeakage = Math.Clamp(s.DacLeakage, 0.0, 1.0);
        s.Offset6581 = Math.Clamp(s.Offset6581, 0.0, 1.0);
        s.DcbRes = Math.Clamp(s.DcbRes, 0.0, 1.0);
        return s;
    }

    public static ushort NormalizeExtraSidAddress(ushort address)
        => ExtraSidAddressOptions.Contains(address) ? address : (ushort)0;

    public static ushort NextExtraSidAddress(ushort current, int delta)
    {
        int index = Array.IndexOf(ExtraSidAddressOptions, NormalizeExtraSidAddress(current));
        if (index < 0) index = 0;
        index = (index + delta) % ExtraSidAddressOptions.Length;
        if (index < 0) index += ExtraSidAddressOptions.Length;
        return ExtraSidAddressOptions[index];
    }

    /// <summary>
    /// Field-by-field comparison. Applying settings is destructive on the native
    /// side: it cancels the PCM render, rebuilds the engine and restarts the tune
    /// at 0:00. Without this the config screen did all of that even when the user
    /// changed nothing. Not a record, because records forbid a member named Clone.
    /// </summary>
    public bool ValuesEqual(SidPlaybackSettings other) =>
        EmulationEngine == other.EmulationEngine
        && DefaultC64Model == other.DefaultC64Model
        && ForceC64Model == other.ForceC64Model
        && DefaultSidModel == other.DefaultSidModel
        && ForceSidModel == other.ForceSidModel
        && DigiBoost == other.DigiBoost
        && CiaModel == other.CiaModel
        && SamplingMethod == other.SamplingMethod
        && PowerOnDelay == other.PowerOnDelay
        && SecondSidAddress == other.SecondSidAddress
        && ThirdSidAddress == other.ThirdSidAddress
        && Filter6581Curve == other.Filter6581Curve
        && Filter6581Range == other.Filter6581Range
        && Filter8580Curve == other.Filter8580Curve
        && EnableOld6581Caps == other.EnableOld6581Caps
        && CombinedWaveformsStrength == other.CombinedWaveformsStrength
        && DacLeakage == other.DacLeakage
        && Offset6581 == other.Offset6581
        && DcbRes == other.DcbRes;

    public SidPlaybackSettings Clone() => new()
    {
        EmulationEngine = EmulationEngine,
        DefaultC64Model = DefaultC64Model,
        ForceC64Model = ForceC64Model,
        DefaultSidModel = DefaultSidModel,
        ForceSidModel = ForceSidModel,
        DigiBoost = DigiBoost,
        CiaModel = CiaModel,
        SamplingMethod = SamplingMethod,
        PowerOnDelay = PowerOnDelay,
        SecondSidAddress = SecondSidAddress,
        ThirdSidAddress = ThirdSidAddress,
        Filter6581Curve = Filter6581Curve,
        Filter6581Range = Filter6581Range,
        Filter8580Curve = Filter8580Curve,
        EnableOld6581Caps = EnableOld6581Caps,
        CombinedWaveformsStrength = CombinedWaveformsStrength,
        DacLeakage = DacLeakage,
        Offset6581 = Offset6581,
        DcbRes = DcbRes
    };

    internal static SidPlaybackSettings FromNative(NativeSidSettings native) => new()
    {
        EmulationEngine = native.EmulationEngine,
        DefaultC64Model = native.DefaultC64Model,
        ForceC64Model = native.ForceC64Model != 0,
        DefaultSidModel = native.DefaultSidModel,
        ForceSidModel = native.ForceSidModel != 0,
        DigiBoost = native.DigiBoost != 0,
        CiaModel = native.CiaModel,
        SamplingMethod = native.SamplingMethod,
        PowerOnDelay = native.PowerOnDelay,
        SecondSidAddress = native.SecondSidAddress,
        ThirdSidAddress = native.ThirdSidAddress,
        Filter6581Curve = native.Filter6581Curve,
        Filter6581Range = native.Filter6581Range,
        Filter8580Curve = native.Filter8580Curve,
        EnableOld6581Caps = native.EnableOld6581Caps != 0,
        CombinedWaveformsStrength = native.CombinedWaveformsStrength,
        DacLeakage = native.DacLeakage,
        Offset6581 = native.Offset6581,
        DcbRes = native.DcbRes
    };

    internal NativeSidSettings ToNative()
    {
        SidPlaybackSettings s = Normalize(this);
        return new NativeSidSettings
        {
            EmulationEngine = s.EmulationEngine,
            DefaultC64Model = s.DefaultC64Model,
            ForceC64Model = s.ForceC64Model ? 1 : 0,
            DefaultSidModel = s.DefaultSidModel,
            ForceSidModel = s.ForceSidModel ? 1 : 0,
            DigiBoost = s.DigiBoost ? 1 : 0,
            CiaModel = s.CiaModel,
            SamplingMethod = s.SamplingMethod,
            PowerOnDelay = s.PowerOnDelay,
            SecondSidAddress = s.SecondSidAddress,
            ThirdSidAddress = s.ThirdSidAddress,
            Filter6581Curve = s.Filter6581Curve,
            Filter6581Range = s.Filter6581Range,
            Filter8580Curve = s.Filter8580Curve,
            EnableOld6581Caps = s.EnableOld6581Caps ? 1 : 0,
            CombinedWaveformsStrength = s.CombinedWaveformsStrength,
            DacLeakage = s.DacLeakage,
            Offset6581 = s.Offset6581,
            DcbRes = s.DcbRes
        };
    }

    public string ToOneLineSummary()
    {
        string engine = SettingsLabels.EmulationEngines[Math.Clamp(EmulationEngine, 0, SettingsLabels.EmulationEngines.Length - 1)];
        string c64 = SettingsLabels.C64Models[Math.Clamp(DefaultC64Model, 0, SettingsLabels.C64Models.Length - 1)];
        string sid = SettingsLabels.SidModels[Math.Clamp(DefaultSidModel, 0, SettingsLabels.SidModels.Length - 1)];
        string sampling = SettingsLabels.SamplingMethods[Math.Clamp(SamplingMethod, 0, SettingsLabels.SamplingMethods.Length - 1)];
        return $"Engine={engine}, C64={c64}{(ForceC64Model ? " forced" : " auto")}, SID={sid}{(ForceSidModel ? " forced" : " auto")}, {sampling}, digiBoost={(DigiBoost ? "on" : "off")}";
    }
}

public static class SettingsLabels
{
    /// <summary>
    /// Rows in the configuration screen. Shared so the cursor bound and the
    /// renderer cannot disagree about how many options exist.
    /// </summary>
    public const int ConfigOptionCount = 19;

    public static readonly string[] EmulationEngines = ["ReSIDfp / libresidfp", "SIDLite / cRSID"];
    public static readonly string[] C64Models = ["PAL", "NTSC", "Old NTSC", "Drean PAL-N", "PAL-M"];
    public static readonly string[] SidModels = ["MOS 6581", "MOS 8580"];
    public static readonly string[] CiaModels = ["MOS 6526", "MOS 8521", "MOS 6526 4485"];
    public static readonly string[] SamplingMethods = ["Interpolate", "Resample interpolate"];
    public static readonly string[] CombinedWaveforms = ["Average", "Weak", "Strong"];
}
