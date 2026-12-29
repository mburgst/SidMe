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
    public bool LeavesFree(int first, int last)
    {
        if (Version < 2 || (first <= End && last >= Load) || !SidHeader.FitsDriverRam(first, last))
            return false;
        return FreeStart == 0 || (SidHeader.FreeRangeOf(FreeStart, FreePages) is (int from, int to) && first >= from && last <= to);
    }

    /// <summary>"$1000-$1FFF, 8580, PAL, GoatTracker V2.x"</summary>
    public string Describe()
    {
        string chip = Chip switch { 1 => ", 6581", 2 => ", 8580", 3 => ", 6581/8580", _ => "" };
        string clock = Clock switch { 1 => ", PAL", 2 => ", NTSC", 3 => ", PAL/NTSC", _ => "" };
        string chips = Sids > 1 ? $", {Sids} SIDs" : "";
        string separator = Routine.Length > 0 ? ", " : "";
        return string.Create(CultureInfo.InvariantCulture, $"${Load:X4}-${End:X4}{chip}{clock}{chips}{separator}{Routine.Replace('_', ' ')}");
    }

    /// <summary>The facts of a whole file, null when it is no PSID or RSID.</summary>
    public static TuneFacts? Parse(ReadOnlySpan<byte> file) =>
        SidHeader.Parse(file) is SidHeader header ? Parse(file, header, out _, out _) : null;

    /// <summary>The index and the measuring machine use the very same program and chip layout.</summary>
    internal static TuneFacts? Parse(ReadOnlySpan<byte> file, SidHeader header, out ReadOnlySpan<byte> data,
        out ReadOnlySpan<ushort> sidBases, bool identifyRoutine = true)
    {
        const ushort songLengths = 1 << 10;
        static ushort Word(ReadOnlySpan<byte> from, int at) => BinaryPrimitives.ReadUInt16BigEndian(from[at..]);

        data = default;
        sidBases = default;
        if (header.Version >= 2 && file.Length < 0x7C)
            return null;

        ushort flags = header.Flags;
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

        sidBases = header.SidBases(file);
        if (sidBases.IsEmpty)
            return null;
        return new TuneFacts(load, data.Length, Word(file, 0x0A), Word(file, 0x0C), songs, header.IsRsid,
            (byte)Math.Min(header.Version, 255), flags, header.FreeStartPage, header.FreePages, header.Speed,
            (byte)sidBases.Length, identifyRoutine ? MusicRoutines.Default.Identify(file)?.Id ?? string.Empty : string.Empty).Effective();
    }

    // Apply the same conventions to fresh headers and older cached facts. In
    // particular, format 3 used to save a BASIC program's load address as init.
    // A v5 trailer above must still be sized using the original song count.
    private TuneFacts Effective()
    {
        ushort init = IsBasic ? (ushort)0 : Init == 0 ? Load : Init;
        ushort play = Play == 0xFFFF ? (ushort)0 : Play;
        ushort songs = Math.Clamp(Songs, (ushort)1, (ushort)256);
        if (init == Init && play == Play && songs == Songs)
            return this;
        return this with { Init = init, Play = play, Songs = songs, Speed = Songs == 0 ? 0 : Speed };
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

    public static TuneFacts Read(BinaryReader from) => Read(from, from.ReadString);

    internal static TuneFacts Read(BinaryReader from, Func<string> readRoutine) => new TuneFacts(from.ReadUInt16(), from.ReadInt32(), from.ReadUInt16(), from.ReadUInt16(), from.ReadUInt16(),
        from.ReadBoolean(), from.ReadByte(), from.ReadUInt16(), from.ReadByte(), from.ReadByte(), from.ReadUInt32(), from.ReadByte(), readRoutine()).Effective();
}
