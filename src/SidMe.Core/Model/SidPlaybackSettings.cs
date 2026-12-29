using System.Text.Json.Serialization;
using SidMe.Interop;

namespace SidMe.Model;

/// <summary>
/// Every libsidplayfp/ReSIDfp option the bridge exposes, as saved in settings.json.
/// </summary>
/// <remarks>
/// A record for value equality: applying settings is destructive on the native
/// side (it cancels the PCM render, rebuilds the engine and restarts the tune), so
/// the config screen compares against the original and applies nothing when the
/// user changed nothing. Every instance property takes part in that comparison
/// automatically, so derived or cached data must not be stored on this type.
///
/// Deliberately nominal, with settable properties and initializers, and not a
/// positional record. System.Text.Json fills a positional record through its
/// constructor and gives missing members the parameter defaults, so the 3.1
/// tunables in a settings.json written before they existed would load as 0.0
/// instead of ReSIDfpBuilder's defaults and silently change the sound. With
/// initializers, absent members keep the values below.
/// </remarks>
public sealed record SidPlaybackSettings : IJsonOnDeserializing, IJsonOnDeserialized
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

    /// <summary>libsidplayfp's SidConfig::MAX_POWER_ON_DELAY.</summary>
    public const int MaxPowerOnDelay = 0x1fff;

    /// <summary>libresidfp's background noise, 0 for none.</summary>
    public const int MinNoiseLevel = 0, MaxNoiseLevel = 8, DefaultNoiseLevel = 5;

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
    /// <summary>The 6581's filter caps, an index into <see cref="SettingsLabels.Caps6581"/>.</summary>
    public int Caps6581 { get => _caps6581 ?? 0; set => _caps6581 = value; }
    public int CombinedWaveformsStrength { get; set; }

    // Only while reading JSON, null means "no explicit value yet". Even an
    // explicit zero beats the old switch, in either property order. Restore
    // the default for record equality when neither property was present.
    private int? _caps6581 = 0;
    void IJsonOnDeserializing.OnDeserializing() => _caps6581 = null;
    void IJsonOnDeserialized.OnDeserialized() => _caps6581 ??= 0;

    /// <summary>
    /// The on/off switch for the old 2200pF caps that a settings.json written
    /// before the 330pF ones existed holds instead of <see cref="Caps6581"/>. Read
    /// so that choice survives, folded into Caps6581 on load,
    /// and never written back. Internal, so it is no setting of its own.
    /// </summary>
    [JsonInclude]
    [JsonPropertyName("EnableOld6581Caps")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    internal bool? LegacyEnableOld6581Caps
    {
        get => null;
        set { if (value is true) _caps6581 ??= 1; }
    }

    // ReSIDfp tunables from libsidplayfp 3.1. The initializers carry
    // ReSIDfpBuilder's own defaults, which is also what makes a settings.json
    // written before these existed load correctly: System.Text.Json leaves
    // absent members at their initializer value instead of zeroing them.
    public double DacLeakage { get; set; } = 1.0;
    public double Offset6581 { get; set; } = 1.0;
    public double DcbRes { get; set; }

    // libsidplayfp 3.2 with libresidfp 1.3: the background noise that replaced
    // libresidfp's dithering. The initializer is libresidfp's own default.
    public int NoiseLevel { get; set; } = DefaultNoiseLevel;

    /// <summary>The stronger 6581 pulse and sawtooth combination of libresidfp 1.3.</summary>
    public bool StrongPulseSaw { get; set; }

    /// <summary>Off plays every voice past the SID's filter, on either engine.</summary>
    public bool FilterEnabled { get; set; } = true;

    /// <summary>Clears X and Y before a tune's init routine, for the few that wrongly rely on it.</summary>
    public bool ClearXyBeforeInit { get; set; }

    /// <summary>
    /// A clamped copy. The index bounds come from <see cref="SettingsLabels"/>, so the
    /// config screen and this cannot disagree about how many choices exist.
    /// </summary>
    public static SidPlaybackSettings Normalize(SidPlaybackSettings? source)
    {
        SidPlaybackSettings s = source ?? new SidPlaybackSettings();
        return s with
        {
            EmulationEngine = Math.Clamp(s.EmulationEngine, 0, SettingsLabels.EmulationEngines.Length - 1),
            DefaultC64Model = Math.Clamp(s.DefaultC64Model, 0, SettingsLabels.C64Models.Length - 1),
            DefaultSidModel = Math.Clamp(s.DefaultSidModel, 0, SettingsLabels.SidModels.Length - 1),
            CiaModel = Math.Clamp(s.CiaModel, 0, SettingsLabels.CiaModels.Length - 1),
            SamplingMethod = Math.Clamp(s.SamplingMethod, 0, SettingsLabels.SamplingMethods.Length - 1),
            PowerOnDelay = s.PowerOnDelay < 0 ? -1 : Math.Clamp(s.PowerOnDelay, 0, MaxPowerOnDelay),
            // 0 means "use the address encoded in the tune". A tune that declares its
            // own base always wins over these, and the selectable addresses are a
            // subset of what libsidplayfp's c64::addExtraSid accepts, so neither can
            // be rejected.
            SecondSidAddress = NormalizeExtraSidAddress(s.SecondSidAddress),
            ThirdSidAddress = s.ThirdSidAddress == s.SecondSidAddress ? (ushort)0 : NormalizeExtraSidAddress(s.ThirdSidAddress),
            Filter6581Curve = Math.Clamp(s.Filter6581Curve, 0.0, 1.0),
            Filter6581Range = Math.Clamp(s.Filter6581Range, 0.0, 1.0),
            Filter8580Curve = Math.Clamp(s.Filter8580Curve, 0.0, 1.0),
            Caps6581 = Math.Clamp(s.Caps6581, 0, SettingsLabels.Caps6581.Length - 1),
            CombinedWaveformsStrength = Math.Clamp(s.CombinedWaveformsStrength, 0, SettingsLabels.CombinedWaveforms.Length - 1),
            // Clamp only. 0.0 is a legal value the user can dial in, so do not try to
            // rescue it back to the default here; that job belongs to the property
            // initializers above.
            DacLeakage = Math.Clamp(s.DacLeakage, 0.0, 1.0),
            Offset6581 = Math.Clamp(s.Offset6581, 0.0, 1.0),
            DcbRes = Math.Clamp(s.DcbRes, 0.0, 1.0),
            NoiseLevel = Math.Clamp(s.NoiseLevel, MinNoiseLevel, MaxNoiseLevel),
        };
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
        Caps6581 = native.Caps6581,
        CombinedWaveformsStrength = native.CombinedWaveformsStrength,
        DacLeakage = native.DacLeakage,
        Offset6581 = native.Offset6581,
        DcbRes = native.DcbRes,
        NoiseLevel = native.NoiseLevel,
        StrongPulseSaw = native.StrongPulseSaw != 0,
        FilterEnabled = native.FilterEnabled != 0,
        ClearXyBeforeInit = native.ClearXyBeforeInit != 0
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
            Caps6581 = s.Caps6581,
            CombinedWaveformsStrength = s.CombinedWaveformsStrength,
            DacLeakage = s.DacLeakage,
            Offset6581 = s.Offset6581,
            DcbRes = s.DcbRes,
            NoiseLevel = s.NoiseLevel,
            StrongPulseSaw = s.StrongPulseSaw ? 1 : 0,
            FilterEnabled = s.FilterEnabled ? 1 : 0,
            ClearXyBeforeInit = s.ClearXyBeforeInit ? 1 : 0
        };
    }

    public string ToOneLineSummary()
    {
        string engine = SettingsLabels.Pick(SettingsLabels.EmulationEngines, EmulationEngine);
        string c64 = SettingsLabels.Pick(SettingsLabels.C64Models, DefaultC64Model);
        string sid = SettingsLabels.Pick(SettingsLabels.SidModels, DefaultSidModel);
        string sampling = SettingsLabels.Pick(SettingsLabels.SamplingMethods, SamplingMethod);
        return $"Engine={engine}, C64={c64}{(ForceC64Model ? " forced" : " auto")}, SID={sid}{(ForceSidModel ? " forced" : " auto")}, {sampling}, digiBoost={(DigiBoost ? "on" : "off")}";
    }
}

/// <summary>Display names for the index-valued settings, in index order.</summary>
public static class SettingsLabels
{
    public static readonly string[] EmulationEngines = ["ReSIDfp / libresidfp", "SIDLite / cRSID"];
    public static readonly string[] C64Models = ["PAL", "NTSC", "Old NTSC", "Drean PAL-N", "PAL-M"];
    public static readonly string[] SidModels = ["MOS 6581", "MOS 8580"];
    public static readonly string[] CiaModels = ["MOS 6526", "MOS 8521", "MOS 6526 4485"];
    public static readonly string[] SamplingMethods = ["Interpolate", "Resample interpolate"];
    public static readonly string[] CombinedWaveforms = ["Average", "Weak", "Strong"];
    public static readonly string[] Caps6581 = ["470pF (standard)", "2200pF (old)", "330pF (Galway)"];

    /// <summary>The label for an index, clamped so an out-of-range saved value still shows something.</summary>
    public static string Pick(string[] labels, int index) => labels[Math.Clamp(index, 0, labels.Length - 1)];
}
