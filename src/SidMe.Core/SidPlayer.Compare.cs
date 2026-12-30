using SidMe.Model;

namespace SidMe;

public sealed partial class SidPlayer
{
    private PcmCache? HeardCache => _other.PlaybackActive ? _other : _cache.PlaybackActive ? _cache : null;
    private const int FadeMs = 10;
    private bool _comparing, _gainPending;
    private int _lastGainSteps;
    private (ulong A, ulong B, int Steps, bool Measured, double Db) _difference;
    private PcmCache? _fadeFrom;
    private ulong _fadePosition;
    private float _fadeGain;
    private int _fadeLeft;

    public AudioCacheInfo CacheInfo
    {
        get
        {
            EnsureAlive();
            var info = _cache.Info;
            return _other.PlaybackActive
                ? info with { PlayingFromCache = true, Position = TimeSpan.FromMilliseconds(_other.PositionMs) }
                : info;
        }
    }

    private static uint TargetMs(TimeSpan length) => length <= TimeSpan.Zero
        ? 180_000u : (uint)Math.Clamp(length.TotalMilliseconds, 1, 3_600_000);

    private CacheRenderJob Job(uint ms, SidPlaybackSettings settings, string wavPath)
    {
        var engine = RequireTune();
        ulong total = _cache.MsToSamples(ms);
        if (total == 0) throw new InvalidOperationException("Invalid PCM cache target length.");

        // Use hysteresis so a background render does not starve live playback.
        var owner = new WeakReference<SidPlayer>(this);
        bool waiting = false;
        bool RunningLow() => waiting = owner.TryGetTarget(out var player)
            && Volatile.Read(ref player._playing) && player.HeardCache is null
            && !player._exhausted && player._ring.Available < (waiting ? ReserveRecovered : ReserveLow);
        return new(_data, _roms, settings, _info.CurrentSong, _muted, engine.ChipCount, ms, total, wavPath, RunningLow);
    }

    private static void StartJob(PcmCache cache, CacheRenderJob job)
    {
        switch (cache.Start(job))
        {
            case CacheStart.Ready: return;
            case CacheStart.ExportBusy:
                throw new InvalidOperationException("Another WAV destination is already being written. Wait for it or cancel the export first.");
            default:
                throw new InvalidOperationException("Could not start the PCM cache render thread.");
        }
    }

    public void StartCacheRender(TimeSpan targetLength, string? wavPath)
    {
        lock (_control)
        {
            EnsureAlive();
            if (wavPath?.Contains('\0') == true)
                throw new ArgumentException("A WAV path cannot contain a NUL character.", nameof(wavPath));
            StartJob(_cache, Job(TargetMs(targetLength), EffectiveSettings, wavPath ?? ""));
        }
    }

    public void CancelCacheRender() => CancelAndCheckForPause();

    internal bool CancelAndCheckForPause()
    {
        lock (_control)
        {
            EnsureAlive();
            if (!_cache.Cancel() || HeardCache != _cache) return false;
            StopDevice();
            return true;
        }
    }

    private void ClearCaches()
    {
        _comparing = _gainPending = false;
        _fadeLeft = 0;
        _difference = default;
        _cache.Clear();
        _other.Clear();
    }

    public void SeekCache(TimeSpan position)
    {
        lock (_control)
        {
            EnsureAlive();
            uint ms = (uint)Math.Clamp(position.TotalMilliseconds, 0, uint.MaxValue);
            if (!(HeardCache ?? _cache).SeekMs(ms)) throw EmptyCache();
        }
    }

    public void SetCachePlayback(bool enabled)
    {
        lock (_control)
        {
            EnsureAlive();
            if (enabled)
            {
                if (!_other.PlaybackActive && !_cache.SetPlayback(true)) throw EmptyCache();
                return;
            }
            if (HeardCache is null) return;
            if (_prepared && _exhausted)
                throw new InvalidOperationException("Live preparation failed. Press S to reset the tune.");
            bool playing = IsPlaying;
            if (playing) PrimeLive();
            lock (_boundary)
            {
                _fadeLeft = 0;
                HeardCache?.SetPlayback(false);
                if (playing && _endOfStream)
                {
                    _endOfStream = false;
                    Volatile.Write(ref _playing, true);
                }
            }
        }
    }

    public void TakeOverCache()
    {
        lock (_control)
        {
            EnsureAlive();
            if (HeardCache is null && !SwitchTo(_cache, 1, 1, fade: false))
                throw new InvalidOperationException("The PCM cache has not yet reached the position being played. Try again in a moment.");
        }
    }

    public CompareInfo CompareInfo
    {
        get
        {
            lock (_control)
            {
                EnsureAlive();
                if (!_comparing) return new(false, false, false, false, default, 0, null, "");
                var b = _other.Info;
                return new(true, _other.PlaybackActive, b.Rendering, b.Complete, b.Rendered, b.LastResult,
                    Difference(out double db) ? (float)db : null, b.LastError);
            }
        }
    }

    public void StartCompare(SidPlaybackSettings other, TimeSpan targetLength)
    {
        lock (_control)
        {
            EnsureAlive();
            var settings = SidEngine.Normalize(other);
            if (settings.PowerOnDelay < 0) settings.PowerOnDelay = EffectiveSettings.PowerOnDelay;
            var job = Job(TargetMs(targetLength), settings, "");
            if (_other.PlaybackActive && !_other.CanRemix(job))
                throw new InvalidOperationException("Select A before replacing the settings of B.");
            StartJob(_other, job);
            _gainPending = _comparing && HeardCache is not null;
            _lastGainSteps = 0;
            _comparing = true;
        }
    }

    /// <summary>Returns false if this mix can still catch up to the position being heard.</summary>
    public bool SelectCompared(bool other)
    {
        lock (_control)
        {
            EnsureAlive();
            if (!_comparing) throw new InvalidOperationException("No comparison was started.");
            if (other == _other.PlaybackActive) return true;
            bool measured = Difference(out double db);
            if (!SwitchTo(other ? _other : _cache, Attenuate(-db), Attenuate(db), fade: true)) return false;
            _gainPending = !measured;
            _lastGainSteps = 0;
            return true;
        }
    }

    private static InvalidOperationException EmptyCache() =>
        new("PCM cache is empty. Start cache rendering first.");

    // A block boundary makes the sampled cursor and the change of source atomic.
    // The device keeps running and both mixes use the same interleaved sample index.
    private bool SwitchTo(PcmCache target, float a, float b, bool fade)
    {
        ulong reserve = fade ? _cache.MsToSamples(250) : 0;
        CacheExtent extent;
        lock (_boundary)
        {
            var from = HeardCache;
            ulong position = from?.Position ?? _ring.ReadCount;
            extent = target.Extent;
            if (extent.Samples == 0 && !extent.Growing) throw EmptyCache();
            bool pausedEnd = false;
            if (position != 0 && position == extent.Target && !IsPlaying && from is not null && from != target)
            {
                var old = from.Extent;
                if (old.Target == position)
                {
                    if (old.Growing || extent.Growing) return false;
                    pausedEnd = position == old.Samples && position == extent.Samples;
                }
            }
            if ((pausedEnd || (position < extent.Samples && (!extent.Growing || position + reserve <= extent.Samples)))
                && target.TakeOverAt(position, target == _cache ? a : b, pausedEnd))
            {
                if (fade && IsPlaying)
                {
                    _fadeFrom = from ?? _cache;
                    _fadeGain = from?.Gain ?? 1;
                    _fadePosition = position;
                    _fadeLeft = (int)_cache.MsToSamples(FadeMs);
                }
                _cache.Gain = a;
                _other.Gain = b;
                if (from != target) from?.SetPlayback(false);
                return true;
            }
            if (extent.Growing && position < extent.Target) return false;
        }

        string name = target == _cache ? "The PCM cache" : "The render with the other settings";
        uint end = _cache.SamplesToMs(extent.Growing ? extent.Target : extent.Samples);
        string time = end < 1000 ? $"00:00.{end:000}" : $"{end / 60000:00}:{end / 1000 % 60:00}";
        throw new InvalidOperationException(extent.Growing
            ? $"{name} will end at {time}, at or before the position being played."
            : $"{name} ends at {time}, at or before the position being played, and renders no further.");
    }

    private static float Attenuate(double db) => db <= 0 ? 1 : (float)Math.Pow(10, -db / 20);

    private bool Difference(out double db)
    {
        var a = _cache.Extent;
        var b = _other.Extent;
        if (b.ReleasedSolo) { db = 0; return false; }
        int steps = Math.Min(a.LoudnessSteps, b.LoudnessSteps);
        if (_difference.A != a.Generation || _difference.B != b.Generation || _difference.Steps != steps)
        {
            bool measured = _other.LouderThan(_cache, steps, out double value);
            _difference = (a.Generation, b.Generation, steps, measured, value);
        }
        db = _difference.Db;
        return _difference.Measured;
    }

    private void MatchPendingGain()
    {
        var a = _cache.Extent;
        var b = _other.Extent;
        if (b.ReleasedSolo)
        {
            _cache.Gain = _other.Gain = 1;
            _gainPending = false;
            return;
        }
        int steps = Math.Min(a.LoudnessSteps, b.LoudnessSteps);
        if (steps == _lastGainSteps) return;
        _lastGainSteps = steps;
        if (Difference(out double db))
        {
            _cache.Gain = Attenuate(-db);
            _other.Gain = Attenuate(db);
            _gainPending = false;
        }
        else if (!a.Growing && !b.Growing) _gainPending = false;
    }

    public void EndCompare()
    {
        lock (_control)
        {
            EnsureAlive();
            if (!_comparing) return;
            if (_other.PlaybackActive)
            {
                bool switched;
                try { switched = SelectCompared(false); }
                catch (InvalidOperationException) { switched = false; }
                if (!switched) SetCachePlayback(false);
            }
            long deadline = Environment.TickCount64 + 100;
            while (IsPlaying && Volatile.Read(ref _fadeLeft) > 0 && Environment.TickCount64 < deadline)
                Thread.Sleep(1);
            lock (_boundary) _fadeLeft = 0;
            _comparing = _gainPending = false;
            _other.Clear();
            _cache.Gain = 1;
        }
    }
}
