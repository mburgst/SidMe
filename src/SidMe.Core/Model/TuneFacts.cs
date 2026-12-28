using System.Buffers.Binary;
using System.Globalization;
using SidMe.Players;

namespace SidMe.Model;

/// <summary>What a SID file says to a programmer: where it lies, what it runs on, and which routine plays it.</summary>
/// <param name="Size">The bytes it takes in memory.</param>
/// <param name="Flags">The header's flag word, 0 in a version 1 file.</param>
/// <param name="FreeStart">The page its largest free range starts at; 0 means it stays inside its own.</param>
/// <param name="Sids">How many SID chips the tune declares.</param>
/// <param name="Routine">The id of the recognised play routine, empty when none was.</param>
internal sealed record TuneFacts(ushort Load, int Size, ushort Init, ushort Play, ushort Songs, bool IsRsid, byte Version, ushort Flags,
    byte FreeStart, byte FreePages, uint Speed, byte Sids, string Routine)
{
    public int End => Math.Min(MemoryMap.Size, Load + Size) - 1;

    /// <summary>1 PAL, 2 NTSC, 3 both, 0 not stated.</summary>
    public int Clock => Flags >> 2 & 3;

    /// <summary>1 6581, 2 8580, 3 both, 0 not stated.</summary>
    public int Chip => Flags >> 4 & 3;

    public bool IsBasic => IsRsid && (Flags & 2) != 0;

    /// <summary>
    /// Whether the file promises to leave all of a range alone. One that says nothing
    /// about the memory around it, or names another range, promises nothing.
    /// </summary>
    public bool LeavesFree(int first, int last) =>
        Version >= 2 && (last < Load || first > End)
        && (FreeStart == 0 || (FreeStart != 0xFF && FreePages > 0 && first >= FreeStart << 8 && last < (FreeStart + FreePages) << 8));

    /// <summary>"$1000-$1FFF, 8580, PAL, GoatTracker V2.x"</summary>
    public string Describe()
    {
        var parts = new List<string>
        {
            string.Create(CultureInfo.InvariantCulture, $"${Load:X4}-${End:X4}"),
            Chip switch { 1 => "6581", 2 => "8580", 3 => "6581/8580", _ => string.Empty },
            Clock switch { 1 => "PAL", 2 => "NTSC", 3 => "PAL/NTSC", _ => string.Empty },
            Sids > 1 ? $"{Sids} SIDs" : string.Empty,
            Routine.Replace('_', ' '),
        };
        return string.Join(", ", parts.Where(part => part.Length > 0));
    }

    /// <summary>The facts of a whole file, null when it is no PSID or RSID.</summary>
    public static TuneFacts? Parse(ReadOnlySpan<byte> file) =>
        SidHeader.Parse(file) is SidHeader header ? Parse(file, header, out _, out _) : null;

    /// <summary>The index and the measuring machine use the very same program and chip layout.</summary>
    internal static TuneFacts? Parse(ReadOnlySpan<byte> file, SidHeader header, out ReadOnlySpan<byte> data, out ReadOnlySpan<ushort> sidBases)
    {
        const ushort songLengths = 1 << 10;
        static ushort Word(ReadOnlySpan<byte> from, int at) => BinaryPrimitives.ReadUInt16BigEndian(from[at..]);

        data = default;
        sidBases = default;
        if (header.Version >= 2 && file.Length < 0x7C)
            return null;

        ushort flags = header.Version >= 2 ? Word(file, 0x76) : (ushort)0;
        ushort songs = Word(file, 0x0E);
        // PSID and RSID v5 can end in four bytes per song. Like libsidplayfp,
        // count a zero in the header as one song and take the table off first.
        int trailer = header.Version == 5 && (flags & songLengths) != 0 ? 4 * Math.Max(1, (int)songs) : 0;
        if (file.Length - header.DataOffset <= trailer)
            return null;

        data = file[header.DataOffset..^trailer];
        ushort load = Word(file, 8);
        // A load address of 0 stands for the one the data starts with, as in a program file.
        if (load == 0)
        {
            if (data.Length <= 2)
                return null;
            load = BinaryPrimitives.ReadUInt16LittleEndian(data);
            data = data[2..];
        }

        sidBases = header.SidBases(file, flags);
        if (sidBases.IsEmpty)
            return null;
        ushort init = Word(file, 0x0A);
        return new TuneFacts(load, data.Length, init == 0 ? load : init, Word(file, 0x0C), songs, header.IsRsid,
            (byte)Math.Min(header.Version, 255), flags, header.FreeStartPage, header.FreePages, header.Speed,
            (byte)sidBases.Length, MusicRoutines.Default.Identify(file)?.Id ?? string.Empty);
    }

    public void Write(BinaryWriter to)
    {
        to.Write(Load);
        to.Write(Size);
        to.Write(Init);
        to.Write(Play);
        to.Write(Songs);
        to.Write(IsRsid);
        to.Write(Version);
        to.Write(Flags);
        to.Write(FreeStart);
        to.Write(FreePages);
        to.Write(Speed);
        to.Write(Sids);
        to.Write(Routine);
    }

    public static TuneFacts Read(BinaryReader from) => new(from.ReadUInt16(), from.ReadInt32(), from.ReadUInt16(), from.ReadUInt16(), from.ReadUInt16(),
        from.ReadBoolean(), from.ReadByte(), from.ReadUInt16(), from.ReadByte(), from.ReadByte(), from.ReadUInt32(), from.ReadByte(), from.ReadString());
}
