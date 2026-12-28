using System.Buffers.Binary;

namespace SidMe.Model;

/// <summary>
/// The fields of a PSID or RSID header that libsidplayfp reads but does not hand
/// on, above all the pages a tune leaves free. Other formats have no such header.
/// </summary>
public sealed record SidHeader(string Magic, int Version, int DataOffset, uint Speed, byte FreeStartPage, byte FreePages)
{
    private const int LengthV1 = 0x76;
    private const int LengthV2 = 0x7C;

    public bool IsRsid => Magic == "RSID";

    /// <summary>
    /// The largest free range the file names, for a player's own code: null when it
    /// says nothing, or says there is none.
    /// </summary>
    public (int Start, int End)? FreeRange =>
        FreeStartPage is 0 or 0xFF || FreePages == 0 ? null
        : (FreeStartPage << 8, Math.Min(0xFFFF, ((FreeStartPage + FreePages) << 8) - 1));

    /// <summary>The header of a file, null when it has none or cannot be read: only details depend on it.</summary>
    public static SidHeader? Read(string path)
    {
        try
        {
            using FileStream file = File.OpenRead(path);
            byte[] start = new byte[LengthV2];
            return Parse(start.AsSpan(0, file.ReadAtLeast(start, LengthV2, throwOnEndOfStream: false)));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    public static SidHeader? Parse(ReadOnlySpan<byte> file)
    {
        if (file.Length < LengthV1 || !(file.StartsWith("PSID"u8) || file.StartsWith("RSID"u8)))
            return null;

        int version = BinaryPrimitives.ReadUInt16BigEndian(file[4..]);
        bool hasPages = version >= 2 && file.Length >= LengthV2;
        return new SidHeader(
            file[0] == 'P' ? "PSID" : "RSID",
            version,
            BinaryPrimitives.ReadUInt16BigEndian(file[6..]),
            BinaryPrimitives.ReadUInt32BigEndian(file[0x12..]),
            hasPages ? file[0x78] : (byte)0,
            hasPages ? file[0x79] : (byte)0);
    }

    /// <summary>Chip addresses in the order used by libsidplayfp. Empty for an impossible v5 layout.</summary>
    internal ReadOnlySpan<ushort> SidBases(ReadOnlySpan<byte> file, ushort flags)
    {
        static bool Valid(byte value) => (value & 1) == 0 && value is (>= 0x42 and < 0x80) or >= 0xE0;
        static ushort Address(byte value) => (ushort)(0xD000 | value << 4);

        if (Version < 3)
            return [0xD400];

        byte a = file[0x7A], b = file[0x7B];
        if (Version != 5)
        {
            bool second = Valid(a), third = Version >= 4 && b != a && Valid(b);
            if (second && third)
                return new ushort[] { 0xD400, Address(a), Address(b) };
            if (second || third)
                return new ushort[] { 0xD400, Address(second ? a : b) };
            return [0xD400];
        }

        // V5 uses the first byte for count and spacing and the second for an
        // optional starting address. Spacing alternates from that start.
        int count = a & 15, layout = a >> 4;
        if (count < 2)
            return [0xD400];
        if (layout > 6)
            return [];
        (int first, int next) = layout switch
        {
            0 => (0x20, 0x20),
            1 => (0x40, 0x40),
            2 => (0x80, 0x80),
            3 => (0x100, 0x100),
            4 => (0x20, 0x60),
            5 => (0x20, 0xE0),
            _ => (0x100, 0x300),
        };
        bool customStart = Valid(b);
        var addresses = new ushort[count];
        addresses[0] = 0xD400;
        for (int i = 1; i < count; i++)
        {
            int address;
            if (i == 1 && customStart)
                address = Address(b);
            else
            {
                address = addresses[i - 1] + first;
                (first, next) = (next, first);
                if (address is >= 0xD800 and < 0xDE00)
                    address += 0x600;
            }
            const ushort fmOpl = 1 << 11;
            if (address > 0xDFE0 || (address >= 0xDF00 && (flags & fmOpl) != 0))
                return [];
            addresses[i] = (ushort)address;
        }
        return addresses;
    }

    /// <summary>What the file says about the memory around the tune.</summary>
    public string DescribeFree() =>
        Version < 2 ? "not stated (version 1 file)"
        : FreeStartPage == 0 ? "the tune stays inside its own range"
        : FreeRange is (int start, int end) ? $"${start:X4}-${end:X4} is left free ({end - start + 1:N0} bytes)"
        : "none, the tune uses all of it";

    /// <summary>
    /// What calls the play routine, song by song. The speed word has 32 bits; the
    /// last one stands for every song after the 32nd. An RSID sets its own timer.
    /// </summary>
    public string DescribeTiming(int songs)
    {
        if (IsRsid)
            return "the tune's own interrupt";

        List<int> cia = [], vbi = [];
        for (int song = 1; song <= songs; song++)
            ((Speed >> Math.Min(song - 1, 31) & 1) != 0 ? cia : vbi).Add(song);

        if (cia.Count == 0)
            return "screen refresh (VBI)";
        return vbi.Count == 0 ? "CIA timer" : $"CIA timer: {Ranges(cia)}; screen refresh (VBI): {Ranges(vbi)}";
    }

    private static string Ranges(List<int> songs)
    {
        List<string> parts = [];
        for (int i = 0; i < songs.Count;)
        {
            int last = i;
            while (last + 1 < songs.Count && songs[last + 1] == songs[last] + 1)
                last++;
            parts.Add(last == i ? $"{songs[i]}" : $"{songs[i]}-{songs[last]}");
            i = last + 1;
        }
        return string.Join(", ", parts);
    }
}
