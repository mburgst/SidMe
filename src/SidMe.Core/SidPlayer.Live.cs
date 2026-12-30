using System.Diagnostics;
using System.Runtime.CompilerServices;
using SidMe.Model;

namespace SidMe;

public sealed partial class SidPlayer
{
    // All lengths are interleaved samples, including for stereo playback.
    private const int Prime = 24_000, VoiceLead = 2 * Prime, Headroom = 16_384;
    private const int ReserveLow = VoiceLead * 3 / 4, ReserveRecovered = VoiceLead * 7 / 8;
    private readonly LiveRing _ring = new();
    private AudioDevice? _device;
    private Thread? _producer;
    private int _lead = VoiceLead;
    private bool _voicesTouched, _leadFilled, _prepared;
    private volatile bool _exhausted;
    private int _seenUnderruns, _underruns, _waits, _pcmUnderruns, _ends, _peak;
    private int _startResult, _bufferBytes, _restarts;
    private long _callbacks, _chunks, _requestedFrames, _lastCallback;
    private uint _maxGap, _maxRender;
    private string _lastError = "";
    private long _windowStart, _windowFrames;
    private int _windowMs, _watchMs = 1500;

    // Scanning, offline rendering and export do not open a sound device.
    private AudioDevice Device => _device ??= new AudioDevice(SampleRate, Stereo, Fill);

    private void StartProducer()
    {
        if (_producer is not null) return;
        var thread = new Thread(static state =>
        {
            var target = (WeakReference<SidPlayer>)state!;
            while (true)
            {
                int delay = RunBlock(target);
                if (delay < 0) return;
                if (delay != 0) Thread.Sleep(delay);
                else Thread.Yield();
            }
        }) { IsBackground = true, Name = "SidMe PCM" };
        if (OperatingSystem.IsWindows()) thread.Priority = ThreadPriority.AboveNormal;
        thread.Start(new WeakReference<SidPlayer>(this));
        _producer = thread;
    }

    // Drop the reference between iterations even if a caller forgot Dispose.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int RunBlock(WeakReference<SidPlayer> target)
    {
        if (!target.TryGetTarget(out var player)) return -1;
        lock (player._control)
        {
            if (player._disposed) return -1;
            try { return player.Produce(); }
            catch (Exception ex)
            {
                player._lastError = ex.Message;
                player._exhausted = true;
                return 25;
            }
        }
    }

    private int Produce()
    {
        WatchDevice();
        if (Volatile.Read(ref _endOfStream) && !Volatile.Read(ref _playing)) StopDevice();
        if (_comparing && _gainPending) MatchPendingGain();

        bool cached = HeardCache is not null;
        int available = _ring.Available;
        bool preparing = cached && _ring.ReadCount == 0 && available < Prime;
        if (!Volatile.Read(ref _playing) || (cached && !preparing) || _engine is null || _exhausted) return 25;
        if (_voicesTouched && !preparing)
        {
            int underruns = Volatile.Read(ref _underruns);
            if (available >= ReserveRecovered) _leadFilled = true;
            if (underruns != _seenUnderruns || available < Prime / 2 || (_leadFilled && available < ReserveLow))
            {
                _lead = Math.Min(2 * _lead, LiveRing.Capacity);
                _leadFilled = false;
            }
            _seenUnderruns = underruns;
            if (available >= _lead) return 5;
        }

        int missing = Headroom - (LiveRing.Capacity - available);
        if (missing > 0) return (int)Math.Clamp(_cache.SamplesToMs((uint)missing), 2u, 50u);
        _prepared = preparing;
        if (!RenderLive() && preparing) _ring.Clear();
        return _ring.Available >= VoiceLead ? 1 : 0;
    }

    private bool RenderLive()
    {
        long start = Stopwatch.GetTimestamp();
        _chunks++;
        try
        {
            var block = _engine!.RenderChunk();
            if (block.IsEmpty) throw new InvalidOperationException("The player produced no samples.");
            _ring.Write(block);
            return true;
        }
        catch (Exception ex)
        {
            _lastError = ex.Message;
            _exhausted = true;
            return false;
        }
        finally
        {
            _maxRender = Math.Max(_maxRender, Microseconds(start, Stopwatch.GetTimestamp()));
        }
    }

    private void PrimeLive()
    {
        if (_exhausted)
        {
            if (_ring.Available != 0) return;
            throw new InvalidOperationException("Live playback stopped after an emulation error. Press S to start the tune again.");
        }
        _prepared = _ring.ReadCount == 0;
        while (_ring.Available < Prime)
        {
            if (RenderLive()) continue;
            if (_prepared) _ring.Clear();
            throw new InvalidOperationException(_lastError);
        }
        _prepared = false;
    }

    private static uint Microseconds(long from, long to) =>
        (uint)Math.Clamp(Stopwatch.GetElapsedTime(from, to).Ticks / 10, 0, uint.MaxValue);

    // Both counts are interleaved samples. Capture the cursor and device demand
    // at one block boundary, including when switching from live to a cache.
    internal (long Position, long Requested) PlaybackSamples
    {
        get
        {
            lock (_boundary)
            {
                EnsureAlive();
                return ((long)(HeardCache?.Position ?? _ring.ReadCount), _requestedFrames * (Stereo ? 2 : 1));
            }
        }
    }

    private void Fill(Span<short> output)
    {
        Interlocked.Increment(ref _callbacks);
        output.Clear();
        lock (_boundary)
        {
            Interlocked.Add(ref _requestedFrames, output.Length / (Stereo ? 2 : 1));
            if (!Volatile.Read(ref _playing))
            {
                Volatile.Write(ref _peak, 0);
                return;
            }
            long now = Stopwatch.GetTimestamp();
            if (_lastCallback != 0) _maxGap = Math.Max(_maxGap, Microseconds(_lastCallback, now));
            _lastCallback = now;
            float volume = Volatile.Read(ref _volume);
            if (HeardCache is { } heard)
            {
                CacheBlock block = heard.Fill(output, volume, ref _playing, ref _endOfStream);
                switch (block.Status)
                {
                    case CacheFill.Waiting: _waits++; break;
                    case CacheFill.Underrun: _pcmUnderruns++; break;
                    case CacheFill.End: _ends++; break;
                }
                if (_fadeLeft > 0)
                {
                    _fadeFrom!.FadeOut(output[..block.Samples], _fadePosition, volume * _fadeGain,
                        _fadeLeft, (int)_cache.MsToSamples(FadeMs));
                    _fadePosition += (uint)block.Samples;
                    Volatile.Write(ref _fadeLeft, Math.Max(0, _fadeLeft - block.Samples));
                }
            }
            else
            {
                int read = _ring.Read(output);
                if (read < output.Length)
                {
                    if (_exhausted)
                    {
                        Volatile.Write(ref _playing, false);
                        Volatile.Write(ref _endOfStream, true);
                    }
                    else Interlocked.Increment(ref _underruns);
                }
                output = output[..read];
                if (volume != 1)
                    foreach (ref short sample in output) sample = PcmCache.ScaleSample(sample, volume);
            }
            int peak = 0;
            foreach (short sample in output) peak = Math.Max(peak, Math.Abs((int)sample));
            Volatile.Write(ref _peak, peak);
        }
    }

    private void WatchDevice()
    {
        long now = Environment.TickCount64;
        long frames = Volatile.Read(ref _requestedFrames);
        long elapsed = Math.Min(100, now - _windowStart);
        _windowStart = now;
        if (!Volatile.Read(ref _playing))
        {
            _windowFrames = frames;
            _windowMs = 0;
            return;
        }
        _windowMs += (int)elapsed;
        if (_windowMs < _watchMs) return;

        bool slow = (frames - _windowFrames) * 4 < (long)SampleRate * _windowMs / 1000;
        _windowFrames = frames;
        _windowMs = 0;
        _watchMs = slow ? Math.Min(_watchMs * 2, 24_000) : 1500;
        if (slow && Volatile.Read(ref _playing) && Device.Restart()) _restarts++;
    }

    private void StopDevice()
    {
        Volatile.Write(ref _playing, false);
        _device?.Stop();
        _endOfStream = false;
        _lastCallback = 0;
        _peak = 0;
    }

    private void ClearQueue()
    {
        _ring.Clear();
        _prepared = _leadFilled = _exhausted = false;
        _lastError = "";
    }

    private void ResetCounters()
    {
        _callbacks = _chunks = _underruns = _waits = _pcmUnderruns = _ends = _bufferBytes = 0;
    }

    public AudioDebugInfo AudioDebug
    {
        get
        {
            lock (_control)
            {
                EnsureAlive();
                return new AudioDebugInfo((ulong)Volatile.Read(ref _callbacks), (ulong)_chunks,
                    _engine?.LastPlayFrames ?? 0, _engine?.LastMixedSamples ?? 0, _bufferBytes, _startResult,
                    IsPlaying ? 1 : 0, (uint)(_engine?.ChipCount ?? 0), (uint)_ring.Available,
                    (uint)Volatile.Read(ref _underruns), _lastError, Volatile.Read(ref _peak), (uint)_restarts)
                {
                    MaxCallbackGapUs = _maxGap, MaxLiveRenderUs = _maxRender, PcmWaits = (uint)_waits,
                    PcmUnderruns = (uint)_pcmUnderruns, PcmEnds = (uint)_ends
                };
            }
        }
    }

    /// <summary>One producer publishes a complete chunk before the device can consume it.</summary>
    private sealed class LiveRing
    {
        public const int Capacity = 1 << 17;
        private readonly short[] _data = new short[Capacity];
        private long _read, _written;
        public ulong ReadCount => (ulong)Volatile.Read(ref _read);
        public int Available => (int)Math.Clamp(Volatile.Read(ref _written) - Volatile.Read(ref _read), 0, Capacity);

        public void Clear() => _read = _written = 0;

        public void Write(ReadOnlySpan<short> samples)
        {
            if (samples.Length > Capacity - Available) throw new InvalidOperationException("The live audio buffer is full.");
            int start = (int)(_written & (Capacity - 1));
            int first = Math.Min(samples.Length, Capacity - start);
            samples[..first].CopyTo(_data.AsSpan(start));
            samples[first..].CopyTo(_data);
            Volatile.Write(ref _written, _written + samples.Length);
        }

        public int Read(Span<short> output)
        {
            int count = Math.Min(Available, output.Length);
            int start = (int)(_read & (Capacity - 1));
            int first = Math.Min(count, Capacity - start);
            _data.AsSpan(start, first).CopyTo(output);
            _data.AsSpan(0, count - first).CopyTo(output[first..]);
            Volatile.Write(ref _read, _read + count);
            return count;
        }
    }
}
