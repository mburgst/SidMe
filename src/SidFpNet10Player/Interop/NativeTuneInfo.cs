using SidFpNet10Player.Model;

namespace SidFpNet10Player.Interop;

public unsafe struct NativeTuneInfo
{
    public int Valid;

    public fixed byte Title[256];
    public fixed byte Author[256];
    public fixed byte Released[256];
    public fixed byte Format[128];
    public fixed byte Clock[32];
    public fixed byte Compatibility[32];
    public fixed byte SidModel1[32];
    public fixed byte SidModel2[32];
    public fixed byte SidModel3[32];
    public fixed byte Md5[40];
    public fixed byte Speed[64];
    public fixed byte KernalRom[128];
    public fixed byte BasicRom[128];
    public fixed byte ChargenRom[128];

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
    public fixed byte EffectiveSidModel1[32];
    public fixed byte EffectiveSidModel2[32];
    public fixed byte EffectiveSidModel3[32];

    public SidTuneInfo ToManaged()
    {
        fixed (byte* title = Title)
        fixed (byte* author = Author)
        fixed (byte* released = Released)
        fixed (byte* format = Format)
        fixed (byte* clock = Clock)
        fixed (byte* compatibility = Compatibility)
        fixed (byte* sidModel1 = SidModel1)
        fixed (byte* sidModel2 = SidModel2)
        fixed (byte* sidModel3 = SidModel3)
        fixed (byte* md5 = Md5)
        fixed (byte* speed = Speed)
        fixed (byte* kernal = KernalRom)
        fixed (byte* basic = BasicRom)
        fixed (byte* chargen = ChargenRom)
        fixed (byte* effective1 = EffectiveSidModel1)
        fixed (byte* effective2 = EffectiveSidModel2)
        fixed (byte* effective3 = EffectiveSidModel3)
        {
            return new SidTuneInfo(
                Utf8Z(title, 256),
                Utf8Z(author, 256),
                Utf8Z(released, 256),
                Utf8Z(format, 128),
                Utf8Z(clock, 32),
                Utf8Z(compatibility, 32),
                Utf8Z(sidModel1, 32),
                Utf8Z(sidModel2, 32),
                Utf8Z(sidModel3, 32),
                Utf8Z(md5, 40),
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
                Utf8Z(speed, 64),
                Utf8Z(kernal, 128),
                Utf8Z(basic, 128),
                Utf8Z(chargen, 128),
                InstalledSids,
                Utf8Z(effective1, 32),
                Utf8Z(effective2, 32),
                Utf8Z(effective3, 32));
        }
    }

    private static string Utf8Z(byte* data, int maxLength)
    {
        int length = 0;
        while (length < maxLength && data[length] != 0)
            length++;

        if (length == 0)
            return "-";

        // Not UTF-8: libsidplayfp copies PSID/RSID header strings through as raw
        // bytes, and the format specifies ISO-8859-1.
        return SidFpNet10Player.Text.SidCharset.DecodeTuneText(new ReadOnlySpan<byte>(data, length));
    }
}
