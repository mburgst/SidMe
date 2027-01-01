using System.Runtime.CompilerServices;
using SidMe.Interop;
using SidMe.Model;

namespace SidMe;

public sealed class SidPlayer : IDisposable
{
    private readonly int _sampleRate;
    private readonly bool _stereo;
    private readonly SidFpHandle _handle;
    private SidTuneInfo _currentInfo = SidTuneInfo.Empty;
    private volatile bool _disposed;
    private SidPlaybackSettings? _settings;
    // The bridge's status buffer only holds 511 UTF-8 bytes.
    // Pair each accepted destination with the native status of that job.
    private readonly Lock _cacheInfoLock = new();
    private string? _wavPath;

    /// <summary>Matches MaxSidDataLength in the bridge. libsidplayfp's own ceiling is 65662.</summary>
    internal const long MaxSidFileBytes = 1L << 20;

    public SidPlayer(RomSet romSet, int sampleRate = 48_000, bool stereo = true)
    {
        _sampleRate = sampleRate > 0 ? sampleRate : 48_000;
        _stereo = stereo;

        VerifyNativeAbi();

        _handle = SidFpNative.sidfp_create(
            _sampleRate,
            stereo ? 1 : 0,
            romSet.Kernal,
            romSet.Kernal?.Length ?? 0,
            romSet.Basic,
            romSet.Basic?.Length ?? 0,
            romSet.Chargen,
            romSet.Chargen?.Length ?? 0);

        if (_handle.IsInvalid)
        {
            // The bridge answered the handshake a moment ago, so this is not a
            // missing-DLL problem. It is almost always the audio device.
            _handle.Dispose();
            string reason = SidFpNative.GetLastCreateError();
            throw new InvalidOperationException(reason.Length > 0
                ? $"Could not create the native SID player: {reason}"
                : "Could not create the native SID player, and the bridge reported no reason.");
        }
    }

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
        }
        catch (EntryPointNotFoundException ex)
        {
            throw new InvalidOperationException(
                "The sidfpbridge library next to the executable predates the ABI handshake. " +
                "Rebuild it with scripts/build-native-msys2.sh and copy it over the old one.", ex);
        }

        int managedSize = Unsafe.SizeOf<NativeSidSettings>();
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
        VerifyStructSize("SidFpTuneInfo", SidFpNative.sidfp_tune_info_size(), Unsafe.SizeOf<NativeTuneInfo>());
        VerifyStructSize("SidFpDebugInfo", SidFpNative.sidfp_debug_info_size(), Unsafe.SizeOf<NativeDebugInfo>());
        VerifyStructSize("SidFpCacheInfo", SidFpNative.sidfp_cache_info_size(), Unsafe.SizeOf<NativeCacheInfo>());
        VerifyStructSize("SidFpCompareInfo", SidFpNative.sidfp_compare_info_size(), Unsafe.SizeOf<NativeCompareInfo>());
    }

    private static void VerifyStructSize(string name, int nativeSize, int managedSize)
    {
        if (nativeSize == managedSize)
            return;

        throw new InvalidOperationException(
            $"sidfpbridge ABI mismatch: {name} is {nativeSize} bytes natively but {managedSize} bytes in this build. " +
            "Rebuild the native bridge and the managed app together.");
    }

    /// <summary>For the checks, to hand the bridge what the managed side never would.</summary>
    internal SidFpHandle NativeHandle => _handle;

    /// <summary>
    /// miniaudio's name for the backend the device was last opened on; "Null" when
    /// no audio device could be opened and playback is silent.
    /// </summary>
    public string AudioBackend { get { EnsureAlive(); return SidFpNative.GetAudioBackend(_handle); } }

    public int SampleRate => _sampleRate;
    public bool Stereo => _stereo;
    public SidTuneInfo CurrentInfo => _currentInfo;
    public bool HasTune => _currentInfo.Songs > 0;
    public bool IsPlaying { get { EnsureAlive(); return SidFpNative.sidfp_is_playing(_handle) != 0; } }
    public TimeSpan CurrentTime { get { EnsureAlive(); return TimeSpan.FromMilliseconds(SidFpNative.sidfp_time_ms(_handle)); } }
    public AudioDebugInfo AudioDebug { get { EnsureAlive(); return GetAudioDebugInfo(); } }
    public AudioCacheInfo CacheInfo { get { EnsureAlive(); return GetCacheInfo(); } }
    /// <summary>
    /// What the bridge runs. Read once after each change, not on every repaint: the
    /// native read takes the lock the render thread holds while it renders.
    /// </summary>
    /// <remarks>A copy each time: callers change it in place before applying it.</remarks>
    public SidPlaybackSettings Settings { get { EnsureAlive(); return (_settings ??= GetSettings()) with { }; } }

    // Keep the exact, bounded input of the successful load. A collection
    // update can replace its file while the engine is still playing it.
    internal ReadOnlyMemory<byte> LoadedData { get; private set; }

    public void LoadSidFile(string path, int subtune = 0)
    {
        EnsureAlive();

        if (!File.Exists(path))
            throw new FileNotFoundException("SID file was not found.", path);

        byte[] data = ReadSidFile(path);
        int result = SidFpNative.sidfp_load_memory(_handle, data, data.Length, subtune);
        RefreshAfter(result);
        if (HasTune)
            LoadedData = data;
    }

    /// <summary>One bounded read for playback, the index and metadata, using the same handle for size and content.</summary>
    internal static byte[] ReadSidFile(string path)
    {
        // Reject by length before reading. libsidplayfp caps a tune at 65662 bytes,
        // so a mis-named large file was read whole and copied again natively only to
        // be refused; a 500 MB one took the process past a gigabyte.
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

    /// <summary>
    /// Throws on a native failure, but refreshes the cached tune info either way.
    /// Some failures come after the bridge has let go of the old tune, so throwing
    /// without refreshing left HasTune true and CurrentInfo describing a tune that
    /// was no longer loaded, and every later call failed with "No SID tune is
    /// loaded." Others leave the old tune in place, and the refresh says so.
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
            if (!HasTune)
                LoadedData = default;
        }
    }

    public void Play() => Play(out _);

    // The bridge distinguishes a failed live prefill (-32) from a
    // playback device that did not start (-31). Only the former may be
    // recoverable by using a complete short PCM track.
    internal void Play(out bool prefillFailed)
    {
        EnsureAlive();
        int result = SidFpNative.sidfp_play(_handle);
        prefillFailed = result == -32;
        ThrowIfNativeError(result);
    }

    public void Pause()
    {
        EnsureAlive();
        ThrowIfNativeError(SidFpNative.sidfp_pause(_handle));
    }

    public void Stop()
    {
        EnsureAlive();
        ThrowIfNativeError(SidFpNative.sidfp_stop(_handle));
    }

    public void SetSubtune(int subtune)
    {
        EnsureAlive();
        RefreshAfter(SidFpNative.sidfp_set_subtune(_handle, subtune));
    }

    public void SetVolume(float volume)
    {
        EnsureAlive();
        SidFpNative.sidfp_set_volume(_handle, Math.Clamp(volume, 0f, 1.5f));
    }

    /// <summary>Applies a changed configuration. Identical settings preserve playback, caches and any export.</summary>
    public void ApplySettings(SidPlaybackSettings settings)
    {
        EnsureAlive();
        NativeSidSettings nativeSettings = settings.ToNative();

        // Forgotten first: a call that fails partway may still have changed them.
        _settings = null;
        RefreshAfter(SidFpNative.sidfp_set_settings(_handle, in nativeSettings));
    }

    /// <summary>
    /// Starts or reuses a PCM render. A matching shorter mix can use the completed
    /// prefix. A memory-only request leaves the last export result available.
    /// </summary>
    /// <exception cref="InvalidOperationException">A different destination is already attached to this render.</exception>
    public void StartCacheRender(TimeSpan targetLength, string? wavPath)
    {
        EnsureAlive();
        if (wavPath?.Contains('\0') == true)
            throw new ArgumentException("A WAV path cannot contain a NUL character.", nameof(wavPath));
        lock (_cacheInfoLock)
        {
            ThrowIfNativeError(SidFpNative.sidfp_cache_start(_handle, TargetMs(targetLength), wavPath));
            // A memory-only request can reuse an attached or finished export.
            if (!string.IsNullOrEmpty(wavPath))
                _wavPath = wavPath;
        }
    }

    private static uint TargetMs(TimeSpan length) => length <= TimeSpan.Zero
        ? 180_000u
        : (uint)Math.Clamp(length.TotalMilliseconds, 1, uint.MaxValue);

    public void CancelCacheRender() => CancelAndCheckForPause();

    /// <summary>True when the cancelled mix had not yet reached the playback cursor.</summary>
    internal bool CancelAndCheckForPause()
    {
        EnsureAlive();
        int result = SidFpNative.sidfp_cache_cancel(_handle);
        ThrowIfNativeError(result);
        return result == 1;
    }

    public void SetCachePlayback(bool enabled)
    {
        EnsureAlive();
        ThrowIfNativeError(SidFpNative.sidfp_cache_set_playback(_handle, enabled ? 1 : 0));
    }

    /// <summary>
    /// Switches from live playback to the cache at exactly the sample being played.
    /// Throws when the cache is empty or has not been rendered that far yet.
    /// </summary>
    public void TakeOverCache()
    {
        EnsureAlive();
        ThrowIfNativeError(SidFpNative.sidfp_cache_take_over(_handle));
    }

    public CompareInfo CompareInfo => ReadComparison().ToManaged();

    internal (bool Active, bool HeardOther) ComparisonSides
    {
        get
        {
            var info = ReadComparison();
            return (info.Active != 0, info.HeardOther != 0);
        }
    }

    private NativeCompareInfo ReadComparison()
    {
        EnsureAlive();
        ThrowIfNativeError(SidFpNative.sidfp_compare_get_info(_handle, out NativeCompareInfo info));
        return info;
    }

    /// <summary>Renders the tune a second time, with other settings, beside the cache. What is heard stays.</summary>
    /// <exception cref="InvalidOperationException">Select A before replacing the settings of an audible B.</exception>
    public void StartCompare(SidPlaybackSettings other, TimeSpan targetLength)
    {
        EnsureAlive();
        NativeSidSettings native = other.ToNative();
        ThrowIfNativeError(SidFpNative.sidfp_compare_start(_handle, in native, TargetMs(targetLength)));
    }

    /// <summary>
    /// Goes on with the other settings, or back to the player's own, at the position
    /// being heard. False while the render it turns to has not come that far; throws
    /// when it never will.
    /// </summary>
    public bool SelectCompared(bool other)
    {
        const int NotYetThatFar = -86;
        EnsureAlive();
        int result = SidFpNative.sidfp_compare_select(_handle, other ? 1 : 0);
        if (result == NotYetThatFar)
            return false;
        ThrowIfNativeError(result);
        return true;
    }

    /// <summary>
    /// Drops B. If A cannot play at the current position, live playback resumes where
    /// it was left. To keep the position, first switch to A with <see cref="SelectCompared"/>.
    /// </summary>
    public void EndCompare()
    {
        EnsureAlive();
        ThrowIfNativeError(SidFpNative.sidfp_compare_end(_handle));
    }

    /// <summary>
    /// Mutes voices: four bits for each chip, voices 1 to 3 and the volume samples,
    /// the first chip's lowest. A load turns all of them on again.
    /// </summary>
    public void SetMutedVoices(uint mask) => SetMutedVoices((ulong)mask);

    /// <summary>Four bits per chip for up to fifteen PSID v5 chips.</summary>
    public void SetMutedVoices(ulong mask)
    {
        EnsureAlive();
        ThrowIfNativeError(SidFpNative.sidfp_set_muted_voices64(_handle, mask));
    }

    public void SeekCache(TimeSpan position)
    {
        EnsureAlive();
        uint ms = position <= TimeSpan.Zero ? 0u : (uint)Math.Clamp(position.TotalMilliseconds, 0, uint.MaxValue);
        ThrowIfNativeError(SidFpNative.sidfp_cache_seek_ms(_handle, ms));
    }

    private SidPlaybackSettings GetSettings()
    {
        int result = SidFpNative.sidfp_get_settings(_handle, out NativeSidSettings nativeSettings);
        ThrowIfNativeError(result);
        return SidPlaybackSettings.FromNative(nativeSettings);
    }

    // The caller has just replaced a cache which was exporting. The bridge
    // joined that worker before clearing it. Preserve the full managed path
    // only if this job actually committed its destination.
    internal AudioCacheInfo LastExport(string destination)
    {
        EnsureAlive();
        ThrowIfNativeError(SidFpNative.sidfp_cache_get_last_export(_handle, out NativeCacheInfo info));
        return info.ToManaged(info.WavPath[0] == 0 ? null : destination);
    }

    private AudioCacheInfo GetCacheInfo()
    {
        lock (_cacheInfoLock)
        {
            ThrowIfNativeError(SidFpNative.sidfp_cache_get_info(_handle, out NativeCacheInfo nativeInfo));
            // Only the worker knows whether a late cancellation preceded or
            // followed the final rename. Also forget failed and replaced jobs.
            if (nativeInfo.WavPath[0] == 0)
                _wavPath = null;
            return nativeInfo.ToManaged(_wavPath);
        }
    }

    private AudioDebugInfo GetAudioDebugInfo()
    {
        ThrowIfNativeError(SidFpNative.sidfp_get_debug_info(_handle, out NativeDebugInfo nativeInfo));
        return nativeInfo.ToManaged();
    }

    private void RefreshInfo()
    {
        ThrowIfNativeError(SidFpNative.sidfp_get_tune_info(_handle, out NativeTuneInfo nativeInfo));
        SidTuneInfo info = nativeInfo.Valid == 0 ? SidTuneInfo.Empty : nativeInfo.ToManaged();
        if (info.InstalledSids > 3)
        {
            // ABI 15 keeps the original three fields in the tune info struct.
            static string Model(int number) => number switch { 6581 => "6581", 8580 => "8580", -1 => "ANY", _ => "UNKNOWN" };
            var extra = new SidChipInfo[info.InstalledSids - 3];
            for (int i = 0; i < extra.Length; i++)
            {
                ThrowIfNativeError(SidFpNative.sidfp_get_chip_info(_handle, (uint)(i + 3),
                    out ushort address, out int requested, out int effective));
                extra[i] = new SidChipInfo(address, Model(requested), Model(effective));
            }
            info = info with { AdditionalSids = Array.AsReadOnly(extra) };
        }
        else if (info.InstalledSids > info.SidChips)
        {
            var bases = new ushort[info.InstalledSids];
            for (int i = 0; i < bases.Length; i++)
                ThrowIfNativeError(SidFpNative.sidfp_get_chip_info(_handle, (uint)i, out bases[i], out _, out _));
            info = info with { ConfiguredBases = Array.AsReadOnly(bases) };
        }
        _currentInfo = info;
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

    /// <summary>
    /// Releases the native player. Idempotent and safe to call from any thread.
    /// </summary>
    /// <remarks>
    /// The SafeHandle does the hard part: a call that is already running on
    /// another thread holds a reference, so sidfp_destroy waits for it to return
    /// instead of pulling the player out from under it. _disposed only turns
    /// later calls into an ObjectDisposedException before they reach the handle.
    /// A player that is never disposed is still released, by the handle's own
    /// critical finalizer, so the device and the render thread cannot outlive it.
    /// </remarks>
    public void Dispose()
    {
        _disposed = true;
        LoadedData = default;
        _handle.Dispose();
    }
}
