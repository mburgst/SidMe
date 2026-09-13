using System.Runtime.InteropServices;

namespace SidFpNet10Player.Interop;

[StructLayout(LayoutKind.Sequential)]
internal unsafe struct NativeCacheInfo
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
    public fixed byte WavPath[512];
    public fixed byte LastError[256];
}
