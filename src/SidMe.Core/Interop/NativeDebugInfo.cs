using System.Runtime.InteropServices;
using SidMe.Model;

namespace SidMe.Interop;

// Natural alignment, matching the native SidFpDebugInfo. The old Pack = 1 gave
// the same offsets only because no field in that struct needs padding; it would
// have diverged silently the first time a field was reordered.
[StructLayout(LayoutKind.Sequential)]
internal struct NativeDebugInfo
{
    public ulong CallbackCount;
    public ulong RenderChunkCount;
    public int LastPlayFrames;
    public int LastMixedSamples;
    public int LastBufferBytes;
    public int LastDeviceStartResult;
    public int Playing;
    public uint InstalledSids;
    public uint QueueSamples;
    public uint Underruns;
    public NativeText256 LastError;
    // Appended in ABI 6, mirroring the tail of SidFpDebugInfo.
    public int OutputPeak;
    // Appended in ABI 11.
    public uint DeviceRestarts;
    // Appended in ABI 16.
    public uint MaxCallbackGapUs;
    public uint MaxLiveRenderUs;
    // Appended in ABI 17.
    public uint PcmWaits;
    public uint PcmUnderruns;
    public uint PcmEnds;

    public readonly AudioDebugInfo ToManaged() => new(
        CallbackCount,
        RenderChunkCount,
        LastPlayFrames,
        LastMixedSamples,
        LastBufferBytes,
        LastDeviceStartResult,
        Playing,
        InstalledSids,
        QueueSamples,
        Underruns,
        NativeText.Utf8(LastError),
        OutputPeak,
        DeviceRestarts)
    {
        MaxCallbackGapUs = MaxCallbackGapUs,
        MaxLiveRenderUs = MaxLiveRenderUs,
        PcmWaits = PcmWaits,
        PcmUnderruns = PcmUnderruns,
        PcmEnds = PcmEnds,
    };
}
