using SidMe.Model;

namespace SidMe;

internal sealed record CacheRenderJob(
    byte[] SidData,
    RomSet Roms,
    SidPlaybackSettings Settings,
    int Subtune,
    ulong MutedVoices,
    int SourceChips,
    uint TargetMs,
    ulong TotalSamples,
    string WavPath,
    Func<bool>? LiveRunningLow = null);

internal enum CacheStart { Ready, ExportBusy, ThreadFailure }
internal enum CacheFill { Normal, Waiting, Underrun, End }
internal readonly record struct CacheBlock(int Samples, CacheFill Status);
internal readonly record struct CacheExtent(
    ulong Samples, ulong Target, bool Growing, int LoudnessSteps, ulong Generation, bool ReleasedSolo);

/// <summary>
/// Renders a subtune into a seekable PCM cache on an independent SID engine.
/// Positions and lengths count interleaved samples, including both channels.
/// </summary>
internal sealed class PcmCache(int sampleRate, bool stereo) : IDisposable
{
    private readonly int _channels = stereo ? 2 : 1;

    // Serialise start, cancellation and source matching. The device callback
    // and worker never take this lock, so it is safe to join the worker here.
    private readonly Lock _workerLock = new();
    private Thread? _worker;
    private CacheRenderJob? _source;
    private volatile bool _cancel;
    private bool _disposed;

    // Only the published prefix and playback state need the callback lock.
    // Block allocation, emulation, loudness analysis and WAV I/O stay outside.
    private readonly Lock _gate = new();
    private PcmSamples _samples = new();
    private PcmSamples? _previous;
    private readonly List<float> _steps = [];
    private ulong _generation;
    private bool _releasedSolo;
    private bool _resumeOnPlay;
    private bool _waitingForSeek;
    private ulong _seekLimit;
    private ulong _cursor;
    private ulong _targetSamples;
    private uint _targetMs;
    private string _wavPath = "";
    private bool _wavPathTaken;
    private string _error = "";
    private int _lastResult;
    private volatile bool _playback;
    private bool _rendering;
    private bool _complete;
    private volatile float _gain = 1;
    private float _lastGain = 1;

    public ulong MsToSamples(uint ms) => (ulong)ms * (uint)sampleRate / 1000 * (uint)_channels;

    // Invert the frame truncation above. At 44.1 kHz, 1 ms starts at frame 44.
    public uint SamplesToMs(ulong n) => sampleRate == 0 ? 0
        : (uint)((n * 1000 + 999ul * (uint)_channels) / ((ulong)sampleRate * (uint)_channels));

    public static short ScaleSample(short sample, float volume) => Clamp(sample * volume);
    private static short Clamp(float sample) => (short)Math.Clamp((int)sample, short.MinValue, short.MaxValue);

    public bool PlaybackActive => _playback;
    public float Gain { get => _gain; set => _gain = value; }
    public bool HasSamples { get { lock (_gate) return Active.Size != 0; } }
    public ulong Position { get { lock (_gate) return _cursor; } }
    public uint PositionMs { get { lock (_gate) return TimeAt(_cursor); } }
    public uint ResumeTarget { get { lock (_gate) return _resumeOnPlay ? _targetMs : 0; } }

    private uint TimeAt(ulong position) => position == _targetSamples ? _targetMs : SamplesToMs(position);
    private PcmSamples Active => _previous ?? _samples;
    private bool Growing => _rendering && !_complete;
    private bool CaughtUp => _samples.Size >= _targetSamples || _samples.Size >= _cursor + MsToSamples(250);

    public CacheExtent Extent
    {
        get
        {
            lock (_gate)
                return new(_samples.Size, _targetSamples, Growing, _steps.Count, _generation, _releasedSolo);
        }
    }

    public AudioCacheInfo Info
    {
        get
        {
            lock (_gate)
                return new(Active.Size != 0 || _rendering || _resumeOnPlay, _rendering, _complete, _playback,
                    TimeSpan.FromMilliseconds(TimeAt(_samples.Size)), TimeSpan.FromMilliseconds(_targetMs),
                    TimeSpan.FromMilliseconds(TimeAt(_cursor)), _samples.Size, _targetSamples,
                    _lastResult, _wavPath, _error);
        }
    }

    private bool SameTune(CacheRenderJob job) =>
        _source is { } source && source.Subtune == job.Subtune && source.Settings == job.Settings
        && source.SidData.AsSpan().SequenceEqual(job.SidData);

    public bool CanRemix(CacheRenderJob job)
    {
        lock (_workerLock)
            return SameTune(job);
    }

    public CacheStart Start(CacheRenderJob job)
    {
        lock (_workerLock)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            bool compatible = SameTune(job);
            bool sameMix = compatible && _source!.MutedVoices == job.MutedVoices;
            bool sameSource = sameMix && _source!.TotalSamples == job.TotalSamples;
            bool export = job.WavPath.Length != 0;
            bool canShorten;
            lock (_gate)
            {
                if (sameSource && !export && (_rendering || _complete))
                    return CacheStart.Ready;

                if (sameSource && export && _rendering)
                {
                    if (_wavPath == job.WavPath)
                        return CacheStart.Ready;
                    if (_wavPath.Length != 0)
                        return CacheStart.ExportBusy;

                    // An export requested during prerender can join that job
                    // until the worker has picked up its destination.
                    if (!_complete && !_wavPathTaken)
                    {
                        _wavPath = job.WavPath;
                        return CacheStart.Ready;
                    }
                }
                canShorten = !_rendering && _complete && sameMix && job.TotalSamples < _targetSamples;
            }

            CancelLocked();
            if (canShorten)
            {
                Shorten(job);
                return export ? StartExport(job) : CacheStart.Ready;
            }

            // After Join only Start and Clear can change the completed mix.
            if (sameSource && export && _complete)
                return StartExport(job);

            bool resume = !_complete && sameSource;
            var incoming = resume ? _samples : new PcmSamples(job.TotalSamples);
            job = job with { Settings = job.Settings with { } };
            _source = job with { LiveRunningLow = null, WavPath = "" };
            lock (_gate)
            {
                bool playOn = compatible && _playback;
                if (!resume)
                {
                    // A remix may still be catching up when the next voice
                    // change arrives. Retain only the mix the listener hears.
                    var active = Active;
                    ulong range = Math.Max(_seekLimit, active.Size);
                    _seekLimit = playOn ? Math.Min(job.TotalSamples, range) : 0;
                    if (playOn && job.TotalSamples > _targetSamples)
                        _seekLimit = job.TotalSamples;

                    _previous = playOn && active.Size != 0 ? active : null;
                    _samples = incoming;
                    _steps.Clear();
                    _releasedSolo = false;
                    _generation++;
                }
                _cursor = playOn ? Math.Min(_cursor, job.TotalSamples) : 0;
                _waitingForSeek = playOn && (_waitingForSeek || _resumeOnPlay) && _cursor >= Active.Size;
                _resumeOnPlay = false;
                _targetMs = job.TargetMs;
                _targetSamples = job.TotalSamples;
                _playback = playOn;
                _complete = false;
                BeginJob(job.WavPath);
            }
            return Spawn(job, exportOnly: false);
        }
    }

    private void Shorten(CacheRenderJob job)
    {
        var prefix = _samples.Prefix(job.TotalSamples);
        _source = _source! with { TotalSamples = job.TotalSamples, TargetMs = job.TargetMs };
        lock (_gate)
        {
            _samples = prefix;
            _targetSamples = job.TotalSamples;
            _targetMs = job.TargetMs;
            _cursor = Math.Min(_cursor, _targetSamples);
            _seekLimit = Math.Min(_seekLimit, _targetSamples);
            _waitingForSeek = false;
            ulong step = (ulong)Math.Max(1, sampleRate / 10) * (uint)_channels;
            int keep = (int)Math.Min((ulong)_steps.Count, _samples.Size / step);
            _steps.RemoveRange(keep, _steps.Count - keep);
            _generation++;
            _wavPath = "";
            _wavPathTaken = false;
            _error = "";
            _lastResult = 0;
        }
    }

    private void BeginJob(string path)
    {
        _wavPath = path;
        _wavPathTaken = false;
        _error = "";
        _lastResult = 0;
        _rendering = true;
    }

    private CacheStart StartExport(CacheRenderJob job)
    {
        lock (_gate)
            BeginJob(job.WavPath);
        return Spawn(job, exportOnly: true);
    }

    private CacheStart Spawn(CacheRenderJob job, bool exportOnly)
    {
        _cancel = false;
        try
        {
            _worker = new Thread(() => Run(job, exportOnly)) { IsBackground = true, Name = "SidMe PCM cache" };
            _worker.Start();
            return CacheStart.Ready;
        }
        catch (Exception ex) when (ex is ThreadStartException or OutOfMemoryException or ThreadStateException)
        {
            _worker = null;
            lock (_gate)
                _rendering = false;
            return CacheStart.ThreadFailure;
        }
    }

    private void CancelLocked()
    {
        _cancel = true;
        _worker?.Join();
        _worker = null;
        lock (_gate)
            _rendering = false;
    }

    public bool Cancel()
    {
        lock (_workerLock)
        {
            CancelLocked();
            lock (_gate)
            {
                // A cancelled remix must never bring back the old voices. A
                // cursor past the new prefix waits here for an explicit Play.
                _previous = null;
                _resumeOnPlay = _playback && _seekLimit != 0
                    && _cursor >= _samples.Size && _samples.Size < _targetSamples;
                return _resumeOnPlay;
            }
        }
    }

    public void Clear()
    {
        lock (_workerLock)
        {
            CancelLocked();
            _source = null;
            lock (_gate)
            {
                _previous = null;
                _resumeOnPlay = _waitingForSeek = false;
                _seekLimit = _cursor = _targetSamples = 0;
                _targetMs = 0;
                _generation++;
                _playback = _complete = _cancel = false;
                _samples = new();
                _steps.Clear();
                _releasedSolo = false;
                _gain = _lastGain = 1;
                _wavPath = _error = "";
                _wavPathTaken = false;
                _lastResult = 0;
            }
        }
    }

    public void Dispose()
    {
        lock (_workerLock)
        {
            if (_disposed)
                return;
            _disposed = true;
            Clear();
        }
    }

    public bool SeekMs(uint positionMs)
    {
        lock (_gate)
        {
            ulong prior = _rendering ? _seekLimit : 0;
            ulong rendered = Math.Min(_targetSamples, Math.Max(prior, Math.Max(_samples.Size, Active.Size)));
            if (rendered == 0)
                return false;
            _cursor = Math.Min(MsToSamples(positionMs), rendered);
            if (_cursor < _samples.Size)
                _resumeOnPlay = false;
            if (_previous != null && CaughtUp)
                _previous = null;
            _waitingForSeek = _cursor >= Active.Size && _cursor < _targetSamples;
            return true;
        }
    }

    public void Rewind()
    {
        lock (_gate)
        {
            _cursor = 0;
            _waitingForSeek = false;
        }
    }

    public bool RewindIfFinished()
    {
        lock (_gate)
        {
            if (_targetSamples == 0 || (_cursor < _targetSamples && (Growing || _cursor < Active.Size)))
                return false;

            _cursor = 0;
            _previous = null;
            _waitingForSeek = _samples.Size == 0 && Growing;
            return true;
        }
    }

    public bool SetPlayback(bool enabled)
    {
        lock (_gate)
        {
            if (!enabled)
            {
                _previous = null;
                _resumeOnPlay = _waitingForSeek = false;
            }
            else if (Active.Size == 0 && !_playback)
                return false;

            _playback = enabled;
            return true;
        }
    }

    public bool TakeOverAt(ulong sample, float level, bool pausedEnd)
    {
        lock (_gate)
        {
            // Validate at the actual device boundary. Only a paused switch
            // can select the exact end and defer rewinding to the next Play.
            if (sample >= _samples.Size && !(pausedEnd && _complete
                && sample == _targetSamples && sample == _samples.Size))
                return false;

            _previous = null;
            _resumeOnPlay = _waitingForSeek = false;
            _cursor = sample - sample % (uint)_channels;
            _gain = _lastGain = level;
            _playback = true;
            return true;
        }
    }

    public CacheBlock Fill(Span<short> output, float volume, ref bool playing, ref bool endOfStream)
    {
        lock (_gate)
        {
            if (_resumeOnPlay)
                return new(0, CacheFill.Normal);

            var source = Active;
            ulong end = Math.Min(source.Size, _targetSamples);
            int count = _cursor >= end ? 0 : (int)Math.Min(end - _cursor, (ulong)output.Length);
            if (count > 0)
            {
                CopyScaled(source, output[..count], volume);
                _waitingForSeek = false;
                _cursor += (uint)count;
            }
            if (count == output.Length)
                return new(count, CacheFill.Normal);
            if (_cursor < _targetSamples && Growing)
                return new(count, _waitingForSeek ? CacheFill.Waiting : CacheFill.Underrun);

            // Publish the end under the same lock as seek. An intervening
            // seek and restart would otherwise be undone by this callback.
            Volatile.Write(ref playing, false);
            Volatile.Write(ref endOfStream, true);
            return new(count, CacheFill.End);
        }
    }

    private void CopyScaled(PcmSamples source, Span<short> output, float volume)
    {
        float gain = _gain;
        if (_lastGain != gain)
        {
            // A late A/B loudness measurement takes effect over one callback,
            // keeping both channels of a frame at exactly the same gain.
            float step = (gain - _lastGain) / output.Length;
            for (int i = 0; i < output.Length; i++)
            {
                float level = _lastGain + step * (i - i % _channels);
                output[i] = ScaleSample(source[_cursor + (uint)i], volume * level);
            }
            _lastGain = gain;
            return;
        }

        float scale = volume * gain;
        for (int position = 0; position < output.Length;)
        {
            var run = source.Read(_cursor + (uint)position, output.Length - position);
            if (scale == 1)
                run.CopyTo(output[position..]);
            else
                for (int i = 0; i < run.Length; i++)
                    output[position + i] = ScaleSample(run[i], scale);
            position += run.Length;
        }
    }

    public void FadeOut(Span<short> output, ulong sample, float volume, int left, int total)
    {
        lock (_gate)
        {
            var from = Active;
            for (int i = 0; i < output.Length && i < left && sample + (uint)i < from.Size; i++)
            {
                float weight = (left - (i - i % _channels)) / (float)total;
                float old = from[sample + (uint)i] * volume;
                output[i] = Clamp(output[i] * (1f - weight) + old * weight);
            }
        }
    }

    public bool LouderThan(PcmCache other, int common, out double db)
    {
        db = 0;
        if (common < 4)
            return false;

        // Snapshot the shared duration without ever holding both locks.
        var mine = new float[common];
        var theirs = new float[common];
        if (!CopySteps(mine) || !other.CopySteps(theirs)
            || !LoudnessMeter.TryLoudness(mine, out double myLufs)
            || !LoudnessMeter.TryLoudness(theirs, out double theirLufs))
            return false;
        db = myLufs - theirLufs;
        return true;
    }

    private bool CopySteps(float[] destination)
    {
        lock (_gate)
        {
            if (_steps.Count < destination.Length)
                return false;
            _steps.CopyTo(0, destination, 0, destination.Length);
            return true;
        }
    }

    private void Run(CacheRenderJob job, bool exportOnly)
    {
        int result = 0;
        string? error = null;
        string path = "";
        try
        {
            if (exportOnly)
                path = job.WavPath;
            else if (Render(job))
            {
                lock (_gate)
                {
                    _wavPathTaken = true;
                    path = _wavPath;
                }
            }

            // The samples are stable until this thread has been joined.
            error = PcmWavWriter.Write(path, _samples, sampleRate, _channels, () => _cancel);
            if (error != null)
                result = -96;
        }
        catch (SidEngineException ex)
        {
            result = ex.CacheErrorCode;
            error = ex.Message;
        }
        catch (Exception ex)
        {
            result = -97;
            error = ex.Message;
        }
        Publish(job, result, error, path);
    }

    private bool Render(CacheRenderJob job)
    {
        using var engine = new SidEngine(job.SidData, job.Subtune, job.Roms, sampleRate, _channels == 2,
            job.Settings, job.MutedVoices, job.SourceChips);
        ulong replay = _samples.Size;
        lock (_gate)
        {
            _releasedSolo = engine.ReleasedSolo;
            _steps.EnsureCapacity((int)(job.TargetMs / 100) + 1);
        }

        var meter = new LoudnessMeter(sampleRate, _channels);
        var steps = new List<float>();
        while (!_cancel && _samples.Size < job.TotalSamples)
        {
            // Let the live engine refill its reserve, but bound the delay so
            // that a stalled device cannot starve the background render.
            for (int retry = 0; retry < 4 && job.LiveRunningLow?.Invoke() == true; retry++)
            {
                Thread.Sleep(4);
                if (_cancel)
                    return false;
            }

            var chunk = engine.RenderChunk();
            steps.Clear();
            if (replay != 0)
            {
                // A cancelled prefix consists of whole emulation chunks.
                // Recreate chip and meter state without duplicating any steps.
                if ((ulong)chunk.Length > replay)
                    throw new SidEngineException(-95, "PCM render changed while resuming a partial cache.");
                meter.Add(chunk, steps);
                replay -= (uint)chunk.Length;
                continue;
            }

            int count = (int)Math.Min(job.TotalSamples - _samples.Size, (ulong)chunk.Length);
            meter.Add(chunk[..count], steps);
            _samples.Stage(chunk[..count]);
            lock (_gate)
            {
                _samples.Publish();
                _steps.AddRange(steps);
                if (_previous != null && (CaughtUp || _samples.Size >= _previous.Size))
                    _previous = null;
            }
        }
        return !_cancel;
    }

    private void Publish(CacheRenderJob job, int result, string? error, string path)
    {
        lock (_gate)
        {
            // Failure or cancellation while writing the WAV leaves a complete
            // in-memory mix. A successful rename wins over a late cancellation.
            _complete = job.TotalSamples > 0 && _samples.Size >= job.TotalSamples;
            if (_complete && result == 0)
            {
                _lastResult = 0;
                _error = "";
                _wavPath = path;
            }
            else if (_cancel || result == 0)
            {
                _lastResult = 1;
                _error = _complete ? "WAV export cancelled." : "Cache render cancelled.";
                _wavPath = "";
            }
            else
            {
                _lastResult = result;
                _error = string.IsNullOrEmpty(error) ? "PCM cache render failed." : error;
                _wavPath = "";
            }
            _rendering = false;
        }
    }
}
