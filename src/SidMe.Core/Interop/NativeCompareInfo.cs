using System.Runtime.InteropServices;
using SidMe.Model;

namespace SidMe.Interop;

[StructLayout(LayoutKind.Sequential)]
internal struct NativeCompareInfo
{
    public int Active;
    public int HeardOther;
    public int Rendering;
    public int Complete;
    public uint RenderedMs;
    public int LastResult;
    public int Measured;
    public float DifferenceDb;
    public NativeText256 LastError;

    public readonly CompareInfo ToManaged() => new(
        Active != 0,
        HeardOther != 0,
        Rendering != 0,
        Complete != 0,
        TimeSpan.FromMilliseconds(RenderedMs),
        LastResult,
        Measured != 0 ? DifferenceDb : null,
        NativeText.Utf8(LastError));
}
