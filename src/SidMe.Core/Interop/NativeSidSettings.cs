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
    // From here on in the order they were added, which the end of SidFpSettings in
    // native/sidfpbridge/include/sidfp_bridge.h keeps to as well: 112 bytes, with
    // dacLeakage at offset 72, noiseLevel at 96 and filterEnabled at 104.
    public double DacLeakage;
    public double Offset6581;
    public double DcbRes;
    public int NoiseLevel;
    public int StrongPulseSaw;
    public int FilterEnabled;
    public int ClearXyBeforeInit;
}
