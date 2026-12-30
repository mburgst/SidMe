using SidMe.Model;
using SidPlayFp;

namespace SidMe;

/// <summary>One SID transport shared by the GUI and TUI. Only device output needs miniaudio.</summary>
public sealed partial class SidPlayer : IDisposable
{
    internal const long MaxSidFileBytes = 1L << 20;
    private readonly Lock _control = new();
    // Serializes a change of source with a device block. The callback never needs
    // _control, and no engine, disk operation or worker join runs under _boundary.
    private readonly Lock _boundary = new();
    private readonly RomSet _roms;
    private readonly PcmCache _cache, _other;
    private SidEngine? _engine;
    private volatile SidTuneInfo _info = SidTuneInfo.Empty;
    private SidPlaybackSettings _settings = new();
    private byte[] _data = [];
    private ulong _muted;
    private int _powerOnDelay;
    private volatile bool _disposed;
    private bool _playing, _endOfStream;
    private float _volume = 1;

    public SidPlayer(RomSet romSet, int sampleRate = 48_000, bool stereo = true)
    {
        SampleRate = sampleRate > 0 ? sampleRate : 48_000;
        Stereo = stereo;
        _roms = new(CopyRom(romSet.Kernal, 8192), CopyRom(romSet.Basic, 8192),
            CopyRom(romSet.Chargen, 4096), romSet.SourceDirectory);
        _cache = new(SampleRate, stereo);
        _other = new(SampleRate, stereo);

        static byte[]? CopyRom(byte[]? rom, int length) => rom?.Length == length ? [.. rom] : null;
    }

    public int SampleRate { get; }
    public bool Stereo { get; }
    public SidTuneInfo CurrentInfo => _info;
    public bool HasTune => _info.Songs > 0;
    internal ReadOnlyMemory<byte> LoadedData => _data;
    public string AudioBackend { get { lock (_control) { EnsureAlive(); return Device.Backend; } } }
    public bool IsPlaying { get { EnsureAlive(); return Volatile.Read(ref _playing); } }
    public SidPlaybackSettings Settings { get { lock (_control) { EnsureAlive(); return _settings with { }; } } }

    public TimeSpan CurrentTime
    {
        get
        {
            EnsureAlive();
            return TimeSpan.FromMilliseconds(HeardCache?.PositionMs ?? _cache.SamplesToMs(_ring.ReadCount));
        }
    }

    private SidPlaybackSettings EffectiveSettings => _settings.PowerOnDelay < 0
        ? _settings with { PowerOnDelay = _powerOnDelay } : _settings;

    public void LoadSidFile(string path, int subtune = 0)
    {
        EnsureAlive();
        if (!File.Exists(path))
            throw new FileNotFoundException("SID file was not found.", path);

        byte[] data = ReadSidFile(path);
        // Reject bad input before touching playback, including a running export.
        var tune = SidEngine.Parse(data, _roms);
        int song = ResolveSong(subtune, tune.StartSong, tune.Songs);
        lock (_control)
        {
            EnsureAlive();
            _muted = 0;
            _voicesTouched = false;
            // Each file gets one power-on delay. Resets, cache jobs and the B mix share it.
            _powerOnDelay = Random.Shared.Next(SidPlaybackSettings.MaxPowerOnDelay + 1);
            Load(data, song, resetCounters: true, tune);
        }
    }

    private static int ResolveSong(int requested, int first, int songs)
    {
        int song = requested <= 0 ? first : requested;
        if (song < 1 || song > songs)
            throw new InvalidOperationException("Invalid subtune selection.");
        return song;
    }

    /// <summary>One bounded read for playback, the index and metadata, using the same handle for size and content.</summary>
    internal static byte[] ReadSidFile(string path)
    {
        using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete, bufferSize: 0);
        long length = file.Length;
        if (length > MaxSidFileBytes)
        {
            throw new InvalidDataException(
                $"\"{Path.GetFileName(path)}\" is {length:N0} bytes. A SID tune is at most {MaxSidFileBytes:N0}.");
        }

        byte[] data = new byte[(int)length];
        file.ReadExactly(data);
        return data;
    }

    private void Load(byte[] data, int song, bool resetCounters, SidTune? parsed = null)
    {
        StopDevice();
        ClearCaches();
        ClearQueue();
        if (resetCounters) ResetCounters();
        _engine?.Dispose();
        _engine = null;
        _info = SidTuneInfo.Empty;
        _data = [];
        try
        {
            _engine = new SidEngine(parsed ?? SidEngine.Parse(data, _roms), song, _roms, SampleRate, Stereo, EffectiveSettings, _muted);
            _bufferBytes = _engine.BufferBytes;
            _data = data;
            _info = _engine.Info;
            _lastError = "";
        }
        catch (Exception ex) when (ex is InvalidOperationException or InvalidDataException or ArgumentException)
        {
            _lastError = ex.Message;
            throw new InvalidOperationException(ex.Message, ex);
        }
    }

    public void SetSubtune(int subtune)
    {
        lock (_control)
        {
            RequireTune();
            Load(_data, ResolveSong(subtune, _info.StartSong, _info.Songs), resetCounters: true);
        }
    }

    /// <summary>Reconfigure only on a real change. An unchanged profile keeps the current audio and export.</summary>
    public void ApplySettings(SidPlaybackSettings settings)
    {
        lock (_control)
        {
            EnsureAlive();
            SidPlaybackSettings next = SidEngine.Normalize(settings);
            if (_settings == next) return;
            _settings = next;
            if (_engine is not null) Load(_data, _info.CurrentSong, resetCounters: false);
        }
    }

    public void Play()
    {
        lock (_control)
        {
            RequireTune();
            if (HeardCache is { } heard)
            {
                uint resume = heard.ResumeTarget;
                if (resume != 0)
                    StartJob(_cache, Job(resume, EffectiveSettings, ""));
                else if (!heard.HasSamples && !heard.Extent.Growing)
                    throw EmptyCache();
                heard.RewindIfFinished();
            }
            else PrimeLive();

            var device = Device;
            StartProducer();
            Volatile.Write(ref _playing, true);
            _startResult = device.Start();
            if (_startResult != 0)
            {
                Volatile.Write(ref _playing, false);
                throw new InvalidOperationException("ma_device_start failed.");
            }
        }
    }

    public void Pause()
    {
        lock (_control) { EnsureAlive(); StopDevice(); }
    }

    public void Stop()
    {
        lock (_control)
        {
            EnsureAlive();
            StopDevice();
            ClearQueue();
            _fadeLeft = 0;
            _cache.SetPlayback(false);
            _other.SetPlayback(false);
            _cache.Rewind();
            _other.Rewind();
            if (_engine is not null && !_engine.Reset())
                throw new InvalidOperationException(_engine.Error);
        }
    }

    public void SetVolume(float volume)
    {
        EnsureAlive();
        Volatile.Write(ref _volume, Math.Clamp(volume, 0, 1.5f));
    }

    public void SetMutedVoices(uint mask) => SetMutedVoices((ulong)mask);

    /// <summary>Four bits per chip for up to fifteen PSID v5 chips.</summary>
    public void SetMutedVoices(ulong mask)
    {
        lock (_control)
        {
            var engine = RequireTune();
            mask &= (1UL << (VoiceSet.MaxChips * 4)) - 1;
            if (_prepared && mask != _muted)
            {
                ClearQueue();
                if (!engine.Reset())
                {
                    _lastError = engine.Error;
                    _exhausted = true;
                    throw new InvalidOperationException(_lastError);
                }
            }
            _muted = mask;
            if (!_voicesTouched)
            {
                _voicesTouched = true;
                _lead = VoiceLead;
                _leadFilled = false;
                _seenUnderruns = Volatile.Read(ref _underruns);
            }
            engine.SetMutedVoices(mask);
        }
    }

    private void EnsureAlive() => ObjectDisposedException.ThrowIf(_disposed, this);

    private SidEngine RequireTune()
    {
        EnsureAlive();
        return _engine ?? throw new InvalidOperationException("No SID tune is loaded.");
    }

    public void Dispose()
    {
        lock (_control)
        {
            if (_disposed) return;
            _disposed = true;
            StopDevice();
        }
        _producer?.Join();
        _device?.Dispose();
        _cache.Dispose();
        _other.Dispose();
        _engine?.Dispose();
        _data = [];
        _info = SidTuneInfo.Empty;
    }
}
