using System.Runtime.InteropServices;

namespace SidMe.Interop;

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
    public int Caps6581;
    public int CombinedWaveformsStrength;
    // ReSIDfp tunables added in libsidplayfp 3.1, then 3.2. Must stay at the end
    // and in this order: they mirror SidFpSettings in
    // native/sidfpbridge/include/sidfp_bridge.h, which the bridge asserts is 104
    // bytes with dacLeakage at offset 72 and noiseLevel at 96 and
    // strongPulseSaw at 100.
    public double DacLeakage;
    public double Offset6581;
    public double DcbRes;
    public int NoiseLevel;
    public int StrongPulseSaw;
}
