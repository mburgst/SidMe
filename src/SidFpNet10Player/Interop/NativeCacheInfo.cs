using System.Runtime.InteropServices;
using SidFpNet10Player.Model;

namespace SidFpNet10Player.Interop;

[StructLayout(LayoutKind.Sequential)]
internal struct NativeCacheInfo
{
    public int Enabled;
    public int Rendering;
    public int Complete;
    public int PlayingFromCache;
    public uint RenderedMs;
    public uint TotalMs;
    public uint PositionMs;
    public ulong RenderedSamples;
    public ulong TotalSamples;
    public int LastResult;
    public NativeText512 WavPath;
    public NativeText256 LastError;

    public readonly AudioCacheInfo ToManaged() => new(
        Enabled != 0,
        Rendering != 0,
        Complete != 0,
        PlayingFromCache != 0,
        TimeSpan.FromMilliseconds(RenderedMs),
        TimeSpan.FromMilliseconds(TotalMs),
        TimeSpan.FromMilliseconds(PositionMs),
        RenderedSamples,
        TotalSamples,
        LastResult,
        NativeText.Utf8(WavPath),
        NativeText.Utf8(LastError));
}
