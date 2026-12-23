using System.Globalization;

namespace SidMe.Model;

/// <summary>
/// Where a tune's data sits in the C64's 64 KB. Only the loaded data is known;
/// what the tune writes elsewhere while playing is not, so nothing here claims it.
/// </summary>
public sealed record MemoryMap
{
    public const int Size = 0x10000;

    /// <summary>The parts of the address space where ROM or I/O chips normally hide the RAM.</summary>
    public static IReadOnlyList<(int Start, int End, string Name)> Overlays { get; } =
    [
        (0xA000, 0xBFFF, "BASIC"),
        (0xD000, 0xDFFF, "I/O"),
        (0xE000, 0xFFFF, "KERNAL"),
    ];

    // Private, so that every map has passed the checks in Create.
    private MemoryMap(int start, int end, int init, int play) =>
        (Start, End, Init, Play) = (start, end, init, play);

    public int Start { get; }

    /// <summary>The last occupied address, inclusive.</summary>
    public int End { get; }

    /// <summary>The init routine as given; 0 means it is not known.</summary>
    public int Init { get; }

    /// <summary>The play routine; 0 when init installs its own interrupt.</summary>
    public int Play { get; }

    public int Length => End - Start + 1;

    public static MemoryMap? Create(int loadAddress, long length, int initAddress, int playAddress)
    {
        if (length <= 0 || loadAddress is < 0 or >= Size)
            return null;

        // Compare with the room left rather than adding: a huge length must not overflow.
        int room = Size - loadAddress;
        int end = loadAddress + (int)Math.Min(length, room) - 1;
        return new MemoryMap(loadAddress, end, Address(initAddress), Address(playAddress));

        static int Address(int value) => value is > 0 and < Size ? value : 0;
    }

    /// <summary>The map of a loaded tune, null without one.</summary>
    public static MemoryMap? For(SidTuneInfo info) => Create(info.LoadAddress, info.C64DataLength, info.InitAddress, info.PlayAddress);

    /// <summary>One line for a details list.</summary>
    public string Describe()
    {
        string text = Range();
        string[] hidden = [.. Overlays.Where(o => Start <= o.End && End >= o.Start).Select(o => o.Name)];
        if (hidden.Length > 0)
            text += ", reaches under " + string.Join(" + ", hidden);
        if (Init != 0)
            text += ", init " + Hex(Init);
        return text + (Play != 0 ? ", play " + Hex(Play) : ", plays by its own interrupt");
    }

    /// <summary>Range and size only, e.g. "$1000-$1FFF, 4,096 bytes".</summary>
    public string Range() => string.Create(CultureInfo.InvariantCulture,
        $"{Hex(Start)}-{Hex(End)}, {Length:N0} {(Length == 1 ? "byte" : "bytes")}");

    /// <summary>
    /// The 64 KB as <paramref name="cells"/> characters: '#' holds tune data, '.' does not.
    /// Plain ASCII, because block characters are missing or double width in some terminals.
    /// </summary>
    public string Draw(int cells)
    {
        if (cells <= 0)
            return "";

        // A cell counts as soon as one byte falls into it, so a tiny tune still shows.
        int first = (int)((long)Start * cells / Size);
        int last = (int)((long)End * cells / Size);
        return string.Create(cells, (first, last), static (span, range) =>
        {
            span.Fill('.');
            span[range.first..(range.last + 1)].Fill('#');
        });
    }

    // 48 characters: three to 4 KB, so that every area starts on one.
    private const string Areas = "..............................BASIC.....IO.KERNAL";

    /// <summary>The addresses under <see cref="DrawLabelled"/>, each below the character it belongs to.</summary>
    public const string Scale = "$0000 $2000 $4000 $6000 $8000 $A000 $C000 $E000";

    /// <summary>The map with BASIC, I/O and KERNAL written where they lie, as far as the tune leaves them free.</summary>
    public string DrawLabelled()
    {
        string map = Draw(Areas.Length);
        return string.Create(Areas.Length, map, static (span, map) =>
        {
            for (int i = 0; i < span.Length; i++)
                span[i] = map[i] == '#' ? '#' : Areas[i];
        });
    }

    private static string Hex(int address) => "$" + address.ToString("X4", CultureInfo.InvariantCulture);
}
