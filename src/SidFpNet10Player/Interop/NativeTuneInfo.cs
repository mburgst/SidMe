using SidFpNet10Player.Model;

namespace SidFpNet10Player.Interop;

/// <summary>Mirror of SidFpTuneInfo in sidfp_bridge.h, field for field.</summary>
internal struct NativeTuneInfo
{
    public int Valid;

    public NativeText256 Title;
    public NativeText256 Author;
    public NativeText256 Released;
    public NativeText128 Format;
    public NativeText32 Clock;
    public NativeText32 Compatibility;
    public NativeText32 SidModel1;
    public NativeText32 SidModel2;
    public NativeText32 SidModel3;
    public NativeText40 Md5;
    public NativeText64 Speed;
    public NativeText128 KernalRom;
    public NativeText128 BasicRom;
    public NativeText128 ChargenRom;

    public int Songs;
    public int StartSong;
    public int CurrentSong;
    public int SidChips;

    public ushort SidBase1;
    public ushort SidBase2;
    public ushort SidBase3;
    public ushort LoadAddress;
    public ushort InitAddress;
    public ushort PlayAddress;

    public uint DataFileLength;
    public uint C64DataLength;

    // Appended in ABI 5, mirroring the tail of SidFpTuneInfo.
    public int InstalledSids;
    public NativeText32 EffectiveSidModel1;
    public NativeText32 EffectiveSidModel2;
    public NativeText32 EffectiveSidModel3;
    // Appended in ABI 8: the song's length from a PSID v5 file, 0 when it has none.
    public uint SongLengthMs;

    // Every string goes through TuneText, including the ones libsidplayfp itself
    // writes (format, clock, ROM descriptions): ASCII decodes the same either way,
    // and one rule is easier to keep than a list of which field is which.
    public readonly SidTuneInfo ToManaged() => new(
        NativeText.TuneText(Title),
        NativeText.TuneText(Author),
        NativeText.TuneText(Released),
        NativeText.TuneText(Format),
        NativeText.TuneText(Clock),
        NativeText.TuneText(Compatibility),
        NativeText.TuneText(SidModel1),
        NativeText.TuneText(SidModel2),
        NativeText.TuneText(SidModel3),
        NativeText.TuneText(Md5),
        Songs,
        StartSong,
        CurrentSong,
        SidChips,
        SidBase1,
        SidBase2,
        SidBase3,
        LoadAddress,
        InitAddress,
        PlayAddress,
        DataFileLength,
        C64DataLength,
        NativeText.TuneText(Speed),
        NativeText.TuneText(KernalRom),
        NativeText.TuneText(BasicRom),
        NativeText.TuneText(ChargenRom),
        InstalledSids,
        NativeText.TuneText(EffectiveSidModel1),
        NativeText.TuneText(EffectiveSidModel2),
        NativeText.TuneText(EffectiveSidModel3),
        SongLengthMs);
}
