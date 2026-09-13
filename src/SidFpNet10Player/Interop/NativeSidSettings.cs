using System.Runtime.InteropServices;

namespace SidFpNet10Player.Interop;

[StructLayout(LayoutKind.Sequential)]
internal struct NativeSidSettings
{
    public int EmulationEngine;
    public int DefaultC64Model;
    public int ForceC64Model;
    public int DefaultSidModel;
    public int ForceSidModel;
    public int DigiBoost;
    public int CiaModel;
    public int SamplingMethod;
    public int PowerOnDelay;
    public ushort SecondSidAddress;
    public ushort ThirdSidAddress;
    public double Filter6581Curve;
    public double Filter6581Range;
    public double Filter8580Curve;
    public int EnableOld6581Caps;
    public int CombinedWaveformsStrength;
    // ReSIDfp tunables added in libsidplayfp 3.1. Must stay at the end and in
    // this order: they mirror SidFpSettings in native/sidfpbridge/include/sidfp_bridge.h,
    // which the bridge asserts is 96 bytes with dacLeakage at offset 72.
    public double DacLeakage;
    public double Offset6581;
    public double DcbRes;
}
