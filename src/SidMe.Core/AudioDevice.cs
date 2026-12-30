using Microsoft.Win32.SafeHandles;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

[assembly: DisableRuntimeMarshalling]

namespace SidMe;

/// <summary>One miniaudio playback device. The callback receives all interleaved
/// samples in a device buffer and must never call back into the device.</summary>
internal sealed unsafe partial class AudioDevice : IDisposable
{
    private const string Library = "sidfpbridge";
    private readonly Action<Span<short>> _fill;
    private readonly DeviceHandle _device;

    static AudioDevice()
    {
        NativeLibrary.SetDllImportResolver(typeof(AudioDevice).Assembly, static (name, _, _) =>
        {
            if (name != Library)
                return 0;

            string file = OperatingSystem.IsWindows() ? "sidfpbridge.dll" :
                OperatingSystem.IsMacOS() ? "libsidfpbridge.dylib" : "libsidfpbridge.so";
            string path = Path.Combine(AppContext.BaseDirectory, "native", file);
            return File.Exists(path) ? NativeLibrary.Load(path) : 0;
        });
    }

    internal AudioDevice(int sampleRate, bool stereo, Action<Span<short>> fill)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(sampleRate);
        ArgumentNullException.ThrowIfNull(fill);
        _fill = fill;
        bool nullDevice = Environment.GetEnvironmentVariable("SIDME_NULL_AUDIO") == "1";
        _device = new DeviceHandle(this, sampleRate, stereo ? 2 : 1, nullDevice);
    }

    internal string Backend => Marshal.PtrToStringUTF8(GetBackend(_device)) ?? "none";

    internal int Start() => StartDevice(_device);

    internal void Stop() => StopDevice(_device);

    internal bool Restart() => RestartDevice(_device) != 0;

    public void Dispose() => _device.Dispose();

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void Fill(nint context, short* buffer, uint count)
    {
        var samples = new Span<short>(buffer, (int)count);
        try
        {
            if (GCHandle.FromIntPtr(context).Target is AudioDevice device)
                device._fill(samples);
            else
                samples.Clear();
        }
        catch
        {
            // An exception must never unwind through miniaudio's device thread.
            samples.Clear();
        }
    }

    // SafeHandle keeps the native device alive during concurrent control calls.
    // The callback holds only a weak reference back to the owner so an abandoned
    // device can be finalized even when the fill delegate captures its player.
    private sealed class DeviceHandle : SafeHandleZeroOrMinusOneIsInvalid
    {
        private GCHandle _context;

        internal DeviceHandle(AudioDevice owner, int rate, int channels, bool nullDevice) : base(true)
        {
            _context = GCHandle.Alloc(owner, GCHandleType.Weak);
            try
            {
                SetHandle(Open(rate, channels, nullDevice ? 1 : 0, &Fill, GCHandle.ToIntPtr(_context)));
                if (IsInvalid)
                    throw new InvalidOperationException("Could not open a miniaudio playback device.");
            }
            catch
            {
                _context.Free();
                throw;
            }
        }

        protected override bool ReleaseHandle()
        {
            AudioDevice.Close(handle); // Wait for the final callback before releasing its context.
            _context.Free();
            return true;
        }
    }

    [LibraryImport(Library, EntryPoint = "sidfp_audio_open")]
    private static partial nint Open(int rate, int channels, int nullDevice,
        delegate* unmanaged[Cdecl]<nint, short*, uint, void> fill, nint context);

    [LibraryImport(Library, EntryPoint = "sidfp_audio_start")]
    private static partial int StartDevice(DeviceHandle device);

    [LibraryImport(Library, EntryPoint = "sidfp_audio_stop")]
    private static partial void StopDevice(DeviceHandle device);

    [LibraryImport(Library, EntryPoint = "sidfp_audio_restart")]
    private static partial int RestartDevice(DeviceHandle device);

    [LibraryImport(Library, EntryPoint = "sidfp_audio_backend")]
    private static partial nint GetBackend(DeviceHandle device);

    [LibraryImport(Library, EntryPoint = "sidfp_audio_close")]
    private static partial void Close(nint device);
}
