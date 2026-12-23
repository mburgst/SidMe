namespace SidMe.Model;

/// <summary>A named part of the C64's address space, End included.</summary>
public readonly record struct MemoryZone(string Name, int Start, int End)
{
    public bool Overlaps(int start, int end) => start <= End && end >= Start;
}

/// <summary>
/// Where a tune's data lies in the C64's 64 KB. That is what the file loads; what a
/// tune writes beyond it while it plays is not known.
/// </summary>
public sealed record MemoryMap(int Start, int End, int Init, int Play)
{
    public const int Size = 0x10000;

    /// <summary>
    /// What the C64 itself has in its address space: the pages of the 6510 and the
    /// system, and the parts where the PLA can put ROM or the chips over the RAM.
    /// </summary>
    public static IReadOnlyList<MemoryZone> Zones { get; } =
    [
        new("System", 0x0000, 0x03FF),
        new("BASIC", 0xA000, 0xBFFF),
        new("I/O", 0xD000, 0xDFFF),
        new("KERNAL", 0xE000, 0xFFFF),
    ];

    public int Length => End - Start + 1;

    /// <summary>Null without a tune.</summary>
    public static MemoryMap? For(SidTuneInfo info) => info.C64DataLength == 0 ? null
        : new MemoryMap(info.LoadAddress, (int)Math.Min(Size - 1, info.LoadAddress + (long)info.C64DataLength - 1), info.InitAddress, info.PlayAddress);

    /// <summary>"$5000-$5FFF, 4,096 bytes in 16 pages, under BASIC".</summary>
    public string Describe()
    {
        int pages = (End >> 8) - (Start >> 8) + 1;
        string[] shared = [.. Zones.Where(zone => zone.Overlaps(Start, End)).Select(zone => zone.Name)];
        return $"${Start:X4}-${End:X4}, {Length:N0} bytes in {pages} {(pages == 1 ? "page" : "pages")}"
            + (shared.Length > 0 ? $", shared with {string.Join(", ", shared)}" : string.Empty);
    }

    /// <summary>
    /// The address space in <paramref name="cells"/> characters: a full block where
    /// the tune is, a light one for ROM and I/O, a dot for plain RAM.
    /// </summary>
    public string Draw(int cells) => string.Create(cells, this, static (row, map) =>
    {
        for (int i = 0; i < row.Length; i++)
        {
            int start = (int)((long)i * Size / row.Length);
            int end = (int)((long)(i + 1) * Size / row.Length) - 1;
            row[i] = start <= map.End && end >= map.Start ? '█'
                : Zones.Any(zone => zone.Start >= 0xA000 && zone.Overlaps(start, end)) ? '░'
                : '·';
        }
    });
}
