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
    internal ushort Flags { get; private init; }

    // The relocation promise covers the RAM available to a player driver.
    // Zero page, stack, system vectors and areas under ROM or I/O are excluded.
    private static readonly (int First, int Last)[] DriverRam = [(0x0400, 0x9FFF), (0xC000, 0xCFFF)];
    internal static ReadOnlySpan<(int First, int Last)> DriverRanges => DriverRam;

    internal static bool FitsDriverRam(int first, int last)
    {
        foreach (var range in DriverRanges)
            if (first >= range.First && last <= range.Last && first <= last)
                return true;
        return false;
    }

    /// <summary>
    /// The bounds the file gives for relocation, null when it gives none.
    /// Only the parts in driver RAM can hold the player.
    /// </summary>
    public (int Start, int End)? FreeRange => FreeRangeOf(FreeStartPage, FreePages);

    internal static (int Start, int End)? FreeRangeOf(byte startPage, byte pages)
    {
        int first = startPage << 8, last = ((startPage + pages) << 8) - 1;
        // libsidplayfp checks the two end pages. A PSID can name a span
        // starting below BASIC ROM and ending in the RAM above it.
        return first <= last && FitsDriverRam(first, first) && FitsDriverRam(last, last) ? (first, last) : null;
    }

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

    internal static bool SupportsVersion(bool rsid, int version) =>
        version >= (rsid ? 2 : 1) && version <= 5;

    internal static bool TryReadVersion(ReadOnlySpan<byte> file, out int version)
    {
        version = 0;
        if (file.Length < LengthV1 || !(file.StartsWith("PSID"u8) || file.StartsWith("RSID"u8)))
            return false;
        version = BinaryPrimitives.ReadUInt16BigEndian(file[4..]);
        return SupportsVersion(file[0] == 'R', version) && (version == 1 || file.Length >= LengthV2);
    }

    public static SidHeader? Parse(ReadOnlySpan<byte> file)
    {
        if (!TryReadVersion(file, out int version))
            return null;
        bool hasPages = version >= 2;
        // libsidplayfp builds the speed table before correcting a zero song
        // count to one. In that case the first song keeps the VBI default.
        bool hasSongs = BinaryPrimitives.ReadUInt16BigEndian(file[0x0E..]) != 0;
        return new SidHeader(
            file[0] == 'P' ? "PSID" : "RSID",
            version,
            BinaryPrimitives.ReadUInt16BigEndian(file[6..]),
            hasSongs ? BinaryPrimitives.ReadUInt32BigEndian(file[0x12..]) : 0,
            hasPages ? file[0x78] : (byte)0,
            hasPages ? file[0x79] : (byte)0)
        {
            Flags = hasPages ? BinaryPrimitives.ReadUInt16BigEndian(file[0x76..]) : (ushort)0,
        };
    }

    /// <summary>PSID v5 stores one BCD MM:SS.0mmm entry per song at the end of the file.</summary>
    internal TimeSpan? SongLength(ReadOnlySpan<byte> file, int song)
    {
        if (Version != 5 || (Flags & (1 << 10)) == 0 || file.Length < LengthV2)
            return null;
        int count = Math.Max(1, (int)BinaryPrimitives.ReadUInt16BigEndian(file[0x0E..]));
        if (song < 1 || song > Math.Min(count, 256) || file.Length - DataOffset < count * 4)
            return null;
        var entry = file.Slice(file.Length - (count - song + 1) * 4, 4);
        foreach (byte value in entry)
            if (value >> 4 > 9 || (value & 15) > 9)
                return null;
        if (entry[1] >= 0x60 || entry[2] > 9)
            return null;
        static int DecimalPair(byte b) => (b >> 4) * 10 + (b & 15);
        int ms = (DecimalPair(entry[0]) * 60 + DecimalPair(entry[1])) * 1000 + entry[2] * 100 + DecimalPair(entry[3]);
        return ms == 0 ? null : TimeSpan.FromMilliseconds(ms);
    }

    /// <summary>Chip addresses in the order used by libsidplayfp. Empty for an impossible v5 layout.</summary>
    internal ReadOnlySpan<ushort> SidBases(ReadOnlySpan<byte> file)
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
            if (address > 0xDFE0 || (address >= 0xDF00 && (Flags & fmOpl) != 0))
                return [];
            addresses[i] = (ushort)address;
        }
        return addresses;
    }

    /// <summary>What the file says about the memory around the tune.</summary>
    public string DescribeFree()
    {
        if (Version < 2)
            return "not stated (version 1 file)";
        if (FreeStartPage == 0)
            return "the tune stays inside its own range in driver RAM";
        if (FreeRange is not (int start, int end))
            return "no free driver range";
        if (FitsDriverRam(start, end))
            return $"${start:X4}-${end:X4} is left free ({end - start + 1:N0} bytes)";
        return $"${start:X4}-${DriverRam[0].Last:X4} and ${DriverRam[1].First:X4}-${end:X4} are left free";
    }

    /// <summary>PlaySID repeats the speed word. Later PSIDs extend its final bit instead.</summary>
    internal bool UsesTimer(int song)
    {
        int index = Math.Max(1, song) - 1;
        int bit = Version == 1 || (Flags & 2) != 0 ? index & 31 : Math.Min(index, 31);
        return (Speed & (1u << bit)) != 0;
    }

    /// <summary>What calls the play routine, song by song. An RSID sets its own timer.</summary>
    public string DescribeTiming(int songs)
    {
        if (IsRsid)
            return "the tune's own interrupt";

        List<int> cia = [], vbi = [];
        for (int song = 1; song <= songs; song++)
            (UsesTimer(song) ? cia : vbi).Add(song);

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
