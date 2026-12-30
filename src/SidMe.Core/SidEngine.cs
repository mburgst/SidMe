using System.Numerics;
using System.Text;
using ReSidFp;
using SidMe.Model;
using SidMe.Text;
using SidPlayFp;
using SidPlayFp.C64;

namespace SidMe;

/// <summary>Retain the failure stage reported by the cache and comparison status.</summary>
internal sealed class SidEngineException(int cacheErrorCode, string message, Exception? inner = null)
    : InvalidOperationException(message, inner)
{
    internal int CacheErrorCode { get; } = cacheErrorCode;
}

/// <summary>
/// A single C64 and mixer, owned by a live player or one background renderer.
/// Each instance has its own SID builder, so different A/B settings can run concurrently.
/// </summary>
internal sealed class SidEngine : IDisposable
{
    private const int EventsPerStep = 2_000;
    private const int StepsPerChunk = 10;

    private readonly SidPlayFp.SidPlayer _player;
    private readonly SidBuilder _builder;
    private readonly bool _strongPulseSaw;
    private readonly short[] _chunk;

    internal SidTuneInfo Info { get; }
    internal int ChipCount => _player.ChipCount;
    internal bool ReleasedSolo { get; }
    internal int LastPlayFrames { get; private set; }
    internal int LastMixedSamples { get; private set; }
    internal string Error => _player.Error;
    internal int PowerOnDelay { get; }

    // The existing debug field is named BufferBytes. getBufSize counts interleaved samples.
    internal int BufferBytes { get; }

    internal SidEngine(byte[] data, int subtune, RomSet roms, int sampleRate, bool stereo,
        SidPlaybackSettings settings, ulong mutedVoices, int sourceChips = 0)
        : this(Parse(data, roms), subtune, roms, sampleRate, stereo, settings, mutedVoices, sourceChips)
    {
    }

    internal SidEngine(SidTune tune, int subtune, RomSet roms, int sampleRate, bool stereo,
        SidPlaybackSettings settings, ulong mutedVoices, int sourceChips = 0)
    {
        // SidPlayFpNet falls back to the start song for an out-of-range
        // selection. SidMe treats only zero and negative values as automatic.
        if (subtune > tune.Songs)
            throw new SidEngineException(-90, "Invalid subtune selection.");

        SidPlaybackSettings s = Normalize(settings);
        // The player pins a shared delay for live, cache and comparison. When used
        // on its own this engine must also keep the same delay across resets.
        PowerOnDelay = s.PowerOnDelay < 0 ? Random.Shared.Next(PlaybackOptions.MaxPowerOnDelay + 1) : s.PowerOnDelay;
        _strongPulseSaw = s.StrongPulseSaw;
        _builder = CreateBuilder(s);
        _player = new SidPlayFp.SidPlayer();
        try
        {
            if (!_player.Configure(CreateOptions(s, sampleRate, stereo, roms, tune)))
                throw new SidEngineException(-92, _player.Error);
            if (!_player.Load(tune, subtune))
                throw new SidEngineException(-91, _player.Error);
            if (ChipCount == 0)
                throw new SidEngineException(-92, "SidPlayFpNet installed zero SID emulation devices.");

            AfterReset();
            // The comparison may have fewer SIDs. Release only a solo whose
            // chip disappeared. A deliberate mute-all must stay silent.
            if (sourceChips > ChipCount && sourceChips <= VoiceSet.MaxChips)
            {
                ulong heard = ~mutedVoices & ((1UL << (sourceChips * Voice.PerChip)) - 1);
                ReleasedSolo = BitOperations.IsPow2(heard) && (heard >> (ChipCount * Voice.PerChip)) != 0;
            }
            SetMutedVoices(ReleasedSolo ? 0 : mutedVoices);
            for (int chip = 0; chip < ChipCount; chip++)
                _player.Filter(chip, s.FilterEnabled);

            BufferBytes = _player.GetBufferSize(EventsPerStep * StepsPerChunk);
            _chunk = new short[StepsPerChunk * (_player.GetBufferSize(EventsPerStep) + 64)];
            Info = ReadInfo(tune);
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    internal static SidTune Parse(byte[] data, RomSet roms)
    {
        if (data.Length == 0)
            throw new SidEngineException(-90, "No SID data was supplied.");

        SidTune tune;
        try
        {
            tune = SidTune.Parse(data);
        }
        catch (Exception ex) when (ex is InvalidDataException or ArgumentException)
        {
            throw new SidEngineException(-90, ex.Message, ex);
        }

        if (tune.Compatibility == SidCompatibility.Basic &&
            (roms.Kernal?.Length != 8192 || roms.Basic?.Length != 8192))
            throw new SidEngineException(-90, "This tune is a C64 BASIC program and needs the KERNAL and BASIC ROMs " +
                "(kernal-901227-03.bin, basic-901226-01.bin) in the roms folder.");
        return tune;
    }

    internal static SidPlaybackSettings Normalize(SidPlaybackSettings settings) =>
        SidPlaybackSettings.Normalize(settings);

    private static SidBuilder CreateBuilder(SidPlaybackSettings s)
    {
        if (s.EmulationEngine == 1)
            return new SidLiteBuilder();

        return new ReSidFpBuilder
        {
            FilterCurve6581 = s.Filter6581Curve,
            FilterRange6581 = s.Filter6581Range,
            FilterCurve8580 = s.Filter8580Curve,
            Capacitors6581 = s.Caps6581 switch
            {
                1 => CapsType.Pf2200,
                2 => CapsType.Pf330,
                _ => CapsType.Pf470
            },
            NoiseLevel = s.NoiseLevel,
            StrongPulseSaw = s.StrongPulseSaw,
            WaveformStrength = s.CombinedWaveformsStrength switch
            {
                1 => CombinedWaveforms.Weak,
                2 => CombinedWaveforms.Strong,
                _ => CombinedWaveforms.Average
            },
            DacLeakage = s.DacLeakage,
            Offset6581 = s.Offset6581,
            DcBlockerResistance = s.DcbRes
        };
    }

    private PlaybackOptions CreateOptions(SidPlaybackSettings s, int sampleRate, bool stereo,
        RomSet roms, SidTune tune) => new()
    {
        Builder = _builder,
        SampleRate = sampleRate,
        Stereo = stereo,
        DefaultC64Model = (C64Model)s.DefaultC64Model,
        ForceC64Model = s.ForceC64Model,
        DefaultSidModel = s.DefaultSidModel == 1 ? SidModel.Mos8580 : SidModel.Mos6581,
        ForceSidModel = s.ForceSidModel,
        DigiBoost = s.DigiBoost,
        CiaModel = s.CiaModel switch
        {
            1 => CiaModel.Mos8521,
            2 => CiaModel.Mos6526W4485,
            _ => CiaModel.Mos6526
        },
        Sampling = s.SamplingMethod == 0 ? SamplingMethod.Decimate : SamplingMethod.Resample,
        PowerOnDelay = PowerOnDelay,
        ZeroXY = s.ClearXyBeforeInit,
        SecondSidAddress = s.SecondSidAddress,
        // A declared SID takes precedence over user overrides. In particular,
        // never map a third SID onto the address of the file's second one.
        ThirdSidAddress = tune.GetChip(1).Address == s.ThirdSidAddress ? (ushort)0 : s.ThirdSidAddress,
        KernalRom = roms.Kernal is { Length: 8192 } kernal ? kernal : default,
        BasicRom = roms.Basic is { Length: 8192 } basic ? basic : default,
        CharacterRom = roms.Chargen is { Length: 4096 } chargen ? chargen : default
    };

    internal bool Reset()
    {
        if (!_player.Reset())
            return false;
        AfterReset();
        return true;
    }

    private void AfterReset()
    {
        // A chip reset clears this setting. Voice masks and filter overrides survive.
        if (_builder is ReSidFpBuilder fp)
            fp.StrongPulseSaw = _strongPulseSaw;
    }

    internal void SetMutedVoices(ulong mask)
    {
        for (int chip = 0; chip < ChipCount; chip++)
            for (int voice = 0; voice < Voice.PerChip; voice++)
                _player.Mute(chip, voice, (mask & new Voice(chip, voice).Bit) != 0);
    }

    /// <summary>Interleaved PCM valid until the next render on this instance.</summary>
    internal ReadOnlySpan<short> RenderChunk()
    {
        LastPlayFrames = LastMixedSamples = 0;
        int count = 0;
        // Preserve the ten separate mixer updates of SidMe's render loop.
        // Play has already mixed each step, including any FM expansion.
        for (int step = 0; step < StepsPerChunk; step++)
        {
            bool success = _player.TryPlay(EventsPerStep, out int frames);
            LastPlayFrames = frames;
            if (!success)
                throw new SidEngineException(-93, _player.Error);
            if (frames == 0)
                break;

            ReadOnlySpan<short> samples = _player.MixedSamples;
            LastMixedSamples = samples.Length;
            if (!samples.TryCopyTo(_chunk.AsSpan(count)))
                throw new SidEngineException(-94, "SidPlayFpNet mixed more samples than the allocated buffer.");
            count += samples.Length;
        }

        if (count == 0)
            throw new SidEngineException(-95, "SidPlayFpNet produced no PCM samples.");
        return _chunk.AsSpan(0, count);
    }

    private SidTuneInfo ReadInfo(SidTune tune)
    {
        // Header strings in SidPlayFpNet are Latin-1 projections of the bytes.
        // Recover those bytes for SidMe's UTF-8-first, Latin-1-fallback decoder.
        static string Header(string value) =>
            value.Length == 0 ? "-" : SidCharset.DecodeTuneText(Encoding.Latin1.GetBytes(value));
        static string Description(string value) => value.Length == 0 ? "-" : value;
        static string Model(SidModel model) => model switch
        {
            SidModel.Mos6581 => "6581",
            SidModel.Mos8580 => "8580",
            SidModel.Any => "ANY",
            _ => "UNKNOWN"
        };

        SidInfo installed = _player.Info;
        string Requested(int chip) => Model(tune.GetChip(chip).Model);
        string Effective(int chip) => chip < ChipCount ? Model(installed.GetSidModel(chip)) : "-";

        IReadOnlyList<SidChipInfo> additional = [];
        IReadOnlyList<ushort> configured = [];
        if (ChipCount > 3)
        {
            var chips = new SidChipInfo[ChipCount - 3];
            for (int i = 3; i < ChipCount; i++)
                chips[i - 3] = new SidChipInfo(_player.GetSidAddress(i), Requested(i), Effective(i));
            additional = Array.AsReadOnly(chips);
        }
        else if (ChipCount > tune.Chips.Count)
        {
            var bases = new ushort[ChipCount];
            for (int i = 0; i < bases.Length; i++)
                bases[i] = _player.GetSidAddress(i);
            configured = Array.AsReadOnly(bases);
        }

        return new SidTuneInfo(
            Header(tune.GetInfoString(0)), Header(tune.GetInfoString(1)), Header(tune.GetInfoString(2)),
            Description(tune.Format),
            tune.Clock switch
            {
                SidClock.Pal => "PAL",
                SidClock.Ntsc => "NTSC",
                SidClock.Any => "ANY",
                _ => "UNKNOWN"
            },
            tune.Compatibility switch
            {
                SidCompatibility.C64 => "C64",
                SidCompatibility.Psid => "PSID",
                SidCompatibility.R64 => "Real C64",
                SidCompatibility.Basic => "BASIC",
                _ => "UNKNOWN"
            },
            Requested(0), Requested(1), Requested(2), tune.CreateMd5New() ?? "-",
            tune.Songs, tune.StartSong, _player.Song, tune.Chips.Count,
            tune.GetChip(0).Address, tune.GetChip(1).Address, tune.GetChip(2).Address,
            tune.LoadAddress, tune.InitAddress, tune.PlayAddress, (uint)tune.FileLength, (uint)tune.C64Data.Length,
            Description(installed.SpeedString), Description(installed.KernalDescription),
            Description(installed.BasicDescription), Description(installed.ChargenDescription),
            ChipCount, Effective(0), Effective(1), Effective(2), (uint)tune.GetSongLength(_player.Song))
        {
            AdditionalSids = additional,
            ConfiguredBases = configured
        };
    }

    public void Dispose()
    {
        _player.Dispose();
        _builder.Dispose();
    }
}
