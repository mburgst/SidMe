using System.Runtime.InteropServices;
using SidFpNet10Player.Interop;
using SidFpNet10Player.Model;

namespace SidFpNet10Player;

public sealed class SidPlayer : IDisposable
{
    private readonly int _sampleRate;
    private readonly bool _stereo;
    private IntPtr _handle;
    private SidTuneInfo _currentInfo = SidTuneInfo.Empty;
    private volatile bool _disposed;

    /// <summary>Matches MaxSidDataLength in the bridge. libsidplayfp's own ceiling is 65662.</summary>
    private const long MaxSidFileBytes = 1L << 20;

    public SidPlayer(RomSet romSet, int sampleRate = 48_000, bool stereo = true)
    {
        _sampleRate = sampleRate;
        _stereo = stereo;

        VerifyNativeAbi();

        _handle = SidFpNative.sidfp_create(
            sampleRate,
            stereo ? 1 : 0,
            romSet.Kernal,
            romSet.Kernal?.Length ?? 0,
            romSet.Basic,
            romSet.Basic?.Length ?? 0,
            romSet.Chargen,
            romSet.Chargen?.Length ?? 0);

        if (_handle == IntPtr.Zero)
        {
            // The bridge answered the handshake a moment ago, so this is not a
            // missing-DLL problem. It is almost always the audio device.
            string reason = SidFpNative.GetLastCreateError();
            throw new InvalidOperationException(reason.Length > 0
                ? $"Could not create the native SID player: {reason}"
                : "Could not create the native SID player, and the bridge reported no reason.");
        }
    }

    /// <summary>
    /// True when the loaded bridge was built against libsidplayfp 3.1 or newer, so
    /// DAC leakage, 6581 wave offset and DC-blocker resistance actually reach ReSIDfp.
    /// Older bridges still round-trip those settings but ignore them.
    /// </summary>
    public static bool HasReSidFp31Tunables { get; private set; }

    /// <summary>
    /// Catches a stale sidfpbridge next to the executable. The settings struct is
    /// passed by raw pointer with no length, so a mismatched build would read past
    /// the end of the managed struct and misbehave in ways nothing reports.
    /// </summary>
    private static void VerifyNativeAbi()
    {
        int abi;
        int nativeSize;
        try
        {
            abi = SidFpNative.sidfp_abi_version();
            nativeSize = SidFpNative.sidfp_settings_size();
            HasReSidFp31Tunables = SidFpNative.sidfp_has_residfp31_tunables() != 0;
        }
        catch (EntryPointNotFoundException ex)
        {
            throw new InvalidOperationException(
                "The sidfpbridge library next to the executable predates the ABI handshake. " +
                "Rebuild it with scripts/build-native-msys2.sh and copy it over the old one.", ex);
        }

        int managedSize = Marshal.SizeOf<NativeSidSettings>();
        if (abi != SidFpNative.ExpectedAbiVersion || nativeSize != managedSize)
        {
            throw new InvalidOperationException(
                $"sidfpbridge ABI mismatch: native reports version {abi} with a {nativeSize}-byte settings struct, " +
                $"this build expects version {SidFpNative.ExpectedAbiVersion} with {managedSize} bytes. " +
                "Rebuild the native bridge and the managed app together.");
        }

        // Every struct the bridge fills through a raw pointer, not just the settings.
        // The bridge memsets each one to its own sizeof, so a layout disagreement
        // writes past the end of the managed struct with nothing reporting it.
        VerifyStructSize("SidFpTuneInfo", SidFpNative.sidfp_tune_info_size(), Marshal.SizeOf<NativeTuneInfo>());
        VerifyStructSize("SidFpDebugInfo", SidFpNative.sidfp_debug_info_size(), Marshal.SizeOf<NativeDebugInfo>());
        VerifyStructSize("SidFpCacheInfo", SidFpNative.sidfp_cache_info_size(), Marshal.SizeOf<NativeCacheInfo>());
    }

    private static void VerifyStructSize(string name, int nativeSize, int managedSize)
    {
        if (nativeSize == managedSize)
            return;

        throw new InvalidOperationException(
            $"sidfpbridge ABI mismatch: {name} is {nativeSize} bytes natively but {managedSize} bytes in this build. " +
            "Rebuild the native bridge and the managed app together.");
    }

    public int SampleRate => _sampleRate;
    public bool Stereo => _stereo;
    public SidTuneInfo CurrentInfo => _currentInfo;
    public bool HasTune => _currentInfo.Songs > 0;
    public bool IsPlaying { get { EnsureAlive(); return SidFpNative.sidfp_is_playing(_handle) != 0; } }
    public TimeSpan CurrentTime { get { EnsureAlive(); return TimeSpan.FromMilliseconds(SidFpNative.sidfp_time_ms(_handle)); } }
    public AudioDebugInfo AudioDebug { get { EnsureAlive(); return GetAudioDebugInfo(); } }
    public AudioCacheInfo CacheInfo { get { EnsureAlive(); return GetCacheInfo(); } }
    public SidPlaybackSettings Settings { get { EnsureAlive(); return GetSettings(); } }

    public void LoadSidFile(string path, int subtune = 0)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        if (!File.Exists(path))
            throw new FileNotFoundException("SID file was not found.", path);

        // Reject by length before reading. libsidplayfp caps a tune at 65662 bytes,
        // so a mis-named large file was read whole and copied again natively only to
        // be refused; a 500 MB one took the process past a gigabyte.
        long length = new FileInfo(path).Length;
        if (length > MaxSidFileBytes)
        {
            throw new InvalidDataException(
                $"\"{Path.GetFileName(path)}\" is {length:N0} bytes. A SID tune is at most {MaxSidFileBytes:N0}.");
        }

        byte[] data = File.ReadAllBytes(path);
        int result = SidFpNative.sidfp_load_memory(_handle, data, data.Length, subtune);
        RefreshAfter(result);
    }

    /// <summary>
    /// Throws on a native failure, but refreshes the cached tune info either way.
    /// The bridge tears the old tune down before it can fail, so throwing without
    /// refreshing left HasTune true and CurrentInfo describing a tune that is no
    /// longer loaded, and every later call failed with "No SID tune is loaded."
    /// </summary>
    private void RefreshAfter(int result)
    {
        try
        {
            ThrowIfNativeError(result);
        }
        finally
        {
            try
            {
                RefreshInfo();
            }
            catch
            {
                _currentInfo = SidTuneInfo.Empty;
            }
        }
    }

    public void Play()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ThrowIfNativeError(SidFpNative.sidfp_play(_handle));
    }

    public void Pause()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ThrowIfNativeError(SidFpNative.sidfp_pause(_handle));
    }

    public void Stop()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ThrowIfNativeError(SidFpNative.sidfp_stop(_handle));
    }

    public void SetSubtune(int subtune)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        RefreshAfter(SidFpNative.sidfp_set_subtune(_handle, subtune));
    }

    public void SetVolume(float volume)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        SidFpNative.sidfp_set_volume(_handle, Math.Clamp(volume, 0f, 1.5f));
    }

    public void ApplySettings(SidPlaybackSettings settings)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        NativeSidSettings nativeSettings = settings.ToNative();
        RefreshAfter(SidFpNative.sidfp_set_settings(_handle, ref nativeSettings));
    }


    public void StartCacheRender(TimeSpan targetLength, string? wavPath)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        uint targetMs = targetLength <= TimeSpan.Zero
            ? 180_000u
            : (uint)Math.Clamp(targetLength.TotalMilliseconds, 1000, uint.MaxValue);
        ThrowIfNativeError(SidFpNative.sidfp_cache_start(_handle, targetMs, wavPath));
    }

    public void CancelCacheRender()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ThrowIfNativeError(SidFpNative.sidfp_cache_cancel(_handle));
    }

    public void SetCachePlayback(bool enabled)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ThrowIfNativeError(SidFpNative.sidfp_cache_set_playback(_handle, enabled ? 1 : 0));
    }

    public void SeekCache(TimeSpan position)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        uint ms = position <= TimeSpan.Zero ? 0u : (uint)Math.Clamp(position.TotalMilliseconds, 0, uint.MaxValue);
        ThrowIfNativeError(SidFpNative.sidfp_cache_seek_ms(_handle, ms));
    }

    private SidPlaybackSettings GetSettings()
    {
        int result = SidFpNative.sidfp_get_settings(_handle, out NativeSidSettings nativeSettings);
        ThrowIfNativeError(result);
        return SidPlaybackSettings.FromNative(nativeSettings);
    }

    private AudioCacheInfo GetCacheInfo()
    {
        unsafe
        {
            int result = SidFpNative.sidfp_cache_get_info(_handle, out NativeCacheInfo nativeInfo);
            ThrowIfNativeError(result);

            byte* wavPath = nativeInfo.WavPath;
            byte* lastError = nativeInfo.LastError;

            return new AudioCacheInfo(
                nativeInfo.Enabled != 0,
                nativeInfo.Rendering != 0,
                nativeInfo.Complete != 0,
                nativeInfo.PlayingFromCache != 0,
                TimeSpan.FromMilliseconds(nativeInfo.RenderedMs),
                TimeSpan.FromMilliseconds(nativeInfo.TotalMs),
                TimeSpan.FromMilliseconds(nativeInfo.PositionMs),
                nativeInfo.RenderedSamples,
                nativeInfo.TotalSamples,
                nativeInfo.LastResult,
                FixedUtf8ToString(wavPath, 512),
                FixedUtf8ToString(lastError, 256));
        }
    }

    private AudioDebugInfo GetAudioDebugInfo()
    {
        int result = SidFpNative.sidfp_get_debug_info(_handle, out NativeDebugInfo nativeInfo);
        ThrowIfNativeError(result);

        return new AudioDebugInfo(
            nativeInfo.CallbackCount,
            nativeInfo.RenderChunkCount,
            nativeInfo.LastPlayFrames,
            nativeInfo.LastMixedSamples,
            nativeInfo.LastBufferBytes,
            nativeInfo.LastDeviceStartResult,
            nativeInfo.Playing,
            nativeInfo.InstalledSids,
            nativeInfo.QueueSamples,
            nativeInfo.Underruns,
            nativeInfo.LastErrorString);
    }

    private void RefreshInfo()
    {
        unsafe
        {
            int result = SidFpNative.sidfp_get_tune_info(_handle, out NativeTuneInfo nativeInfo);
            ThrowIfNativeError(result);
            _currentInfo = nativeInfo.Valid == 0 ? SidTuneInfo.Empty : nativeInfo.ToManaged();
        }
    }

    private void ThrowIfNativeError(int result)
    {
        if (result >= 0)
            return;

        throw new InvalidOperationException(SidFpNative.GetLastError(_handle));
    }

    /// <summary>
    /// Guard for the property getters. This replaced a NotDisposed(Func&lt;T&gt;)
    /// helper that allocated a delegate on every read; the render loop reads four
    /// of these per repaint and the check runner spins on three of them, so those
    /// allocations were the most likely cause of a spurious gen0 pause inside the
    /// very check that asserts zero audio underruns.
    /// </summary>
    private void EnsureAlive() => ObjectDisposedException.ThrowIf(_disposed, this);

    private static unsafe string FixedUtf8ToString(byte* buffer, int maxLength)
    {
        int length = 0;
        while (length < maxLength && buffer[length] != 0)
            length++;

        return length == 0
            ? string.Empty
            : System.Text.Encoding.UTF8.GetString(buffer, length);
    }

    /// <summary>
    /// Releases the native player. Idempotent and safe to call from any thread.
    /// </summary>
    /// <remarks>
    /// The handle is taken atomically and _disposed is set BEFORE the native free,
    /// so a concurrent caller sees the object as disposed rather than passing the
    /// guard and then calling into memory sidfp_destroy has already deleted. The
    /// bridge's asPlayer is a bare reinterpret_cast with no validity registry, so
    /// there is no second line of defence over there.
    /// </remarks>
    public void Dispose()
    {
        _disposed = true;
        GC.SuppressFinalize(this);
        DestroyHandle();
    }

    /// <summary>
    /// Backstop for a player that was never disposed. Without it the miniaudio
    /// device and the native render thread outlive the managed object.
    /// </summary>
    ~SidPlayer() => DestroyHandle();

    private void DestroyHandle()
    {
        IntPtr handle = Interlocked.Exchange(ref _handle, IntPtr.Zero);
        if (handle != IntPtr.Zero)
            SidFpNative.sidfp_destroy(handle);
    }
}
