using System.Globalization;
using SidMe.Model;
using SidMe.Players;

namespace SidMe.Hvsc;

/// <summary>
/// A word of a search that asks about the file instead of its texts, such as
/// "size:&lt;4k", "routine:goattracker" or "free:$1000-$1fff".
/// </summary>
/// <param name="Matches">Null while what follows the colon says nothing yet; such a word is passed over.</param>
/// <param name="Expected">What should follow the colon, for a note.</param>
internal sealed record TechnicalTerm(string Name, Func<TuneFacts, bool>? Matches, string Expected)
{
    /// <summary>The words there are, for help texts.</summary>
    public const string Help = "routine:goattracker  size:<4k  load:$1000  free:$c000-$cfff  chip:8580  clock:ntsc  sids:2  songs:>9  format:rsid  speed:cia";

    /// <summary>What a word typed so far is missing, empty when nothing is.</summary>
    public static string NoteOn(string query) => NoteOn(query, out _);

    public string Hint => $"{Name}: takes {Expected}";

    // While only paths are available there is no TuneIndex to parse the query.
    public static string NoteOn(string query, out bool technical)
    {
        string hint = string.Empty;
        technical = false;
        foreach (string word in query.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries))
        {
            if (Parse(word) is not TechnicalTerm term)
                continue;
            if (term.Matches is not null)
                technical = true;
            else if (hint.Length == 0)
                hint = term.Hint;
        }
        return hint;
    }

    /// <summary>The term a word stands for, null when it is one to look for in the texts.</summary>
    public static TechnicalTerm? Parse(string word)
    {
        int colon = word.IndexOf(':');
        if (colon <= 0)
            return null;

        string value = word[(colon + 1)..].ToLowerInvariant();
        switch (word[..colon].ToLowerInvariant())
        {
            case "routine" or "player":
                return new("routine", Routine(value), "a name such as goattracker, or none");
            case "size":
                return Number("size", value, facts => facts.Size, "bytes such as <4k, 2k-4k or $800");
            case "load":
                return Number("load", value, facts => facts.Load, "an address such as $1000 or $1000-$1fff");
            case "init":
                return Number("init", value, facts => facts.Init, "an address such as $1000 or $1000-$1fff");
            case "play":
                return Number("play", value, facts => facts.Play, "an address such as $1003, or 0 for a tune with its own interrupt");
            case "songs":
                return Number("songs", value, facts => facts.Songs, "a number such as 1 or >9");
            case "sids":
                return Number("sids", value, facts => facts.Sids, "a number such as 1, 2 or >3");
            case "free":
                Func<TuneFacts, bool>? free = Range(value) is (int first, int last) && first >= 0 && last < MemoryMap.Size
                    ? facts => facts.LeavesFree(first, last) : null;
                return new("free", free, "a range such as $c000-$cfff");
            case "chip" or "sid":
                return Choice("chip", value, "6581, 8580 or both",
                    ("6581", facts => facts.Chip == 1), ("8580", facts => facts.Chip == 2), ("both", facts => facts.Chip == 3));
            case "clock":
                return Choice("clock", value, "pal, ntsc or both",
                    ("pal", facts => facts.Clock == 1), ("ntsc", facts => facts.Clock == 2), ("both", facts => facts.Clock == 3));
            case "format":
                return Choice("format", value, "psid, rsid or basic",
                    ("psid", facts => !facts.IsRsid), ("rsid", facts => facts.IsRsid), ("basic", facts => facts.IsBasic));
            case "speed":
                // What the first 32 songs are called by; an RSID sets its own timer.
                return Choice("speed", value, "vbi or cia",
                    ("vbi", facts => !facts.IsRsid && !AnyCia(facts)), ("cia", facts => !facts.IsRsid && AnyCia(facts)));
            default:
                return null;
        }
    }

    private static bool AnyCia(TuneFacts facts) => (facts.Speed & (facts.Songs >= 32 ? uint.MaxValue : (1u << facts.Songs) - 1)) != 0;

    private static TechnicalTerm Choice(string name, string value, string expected, params (string Word, Func<TuneFacts, bool> Matches)[] choices) =>
        new(name, choices.FirstOrDefault(choice => choice.Word == value).Matches, expected);

    private static TechnicalTerm Number(string name, string value, Func<TuneFacts, int> of, string expected) =>
        new(name, Range(value) is (int first, int last) ? facts => of(facts) >= first && of(facts) <= last : null, expected);

    // The embedded catalogue is immutable. Normalise it once, and only if a
    // routine search needs it, instead of rebuilding every description per key.
    private static readonly Lazy<(string Id, string Name, string Description)[]> RoutineKeys = new(() =>
        [.. MusicRoutines.Default.All.Select(routine => (routine.Id, Letters(routine.Id), Letters(routine.Describe())))]);

    private static Func<TuneFacts, bool>? Routine(string value)
    {
        if (value == "none")
            return facts => facts.Routine.Length == 0;

        string wanted = Letters(value);
        if (wanted.Length == 0)
            return null;

        // By its id, its written-out name or its author, as the info page shows them.
        var ids = new HashSet<string>(StringComparer.Ordinal);
        foreach (var key in RoutineKeys.Value)
            if (key.Name.Contains(wanted, StringComparison.Ordinal) || key.Description.Contains(wanted, StringComparison.Ordinal))
                ids.Add(key.Id);
        return facts => ids.Contains(facts.Routine);
    }

    private static string Letters(string text) => string.Concat(text.Where(char.IsLetterOrDigit)).ToLowerInvariant();

    /// <summary>"4k", "$1000", "$1000-$1fff", "&lt;4k", "&lt;=4k", "&gt;$8000", "&gt;=9"; null for anything else.</summary>
    internal static (int First, int Last)? Range(string text)
    {
        if (text.StartsWith("<=", StringComparison.Ordinal))
            return Value(text[2..]) is int most ? (0, most) : null;
        if (text.StartsWith('<'))
            return Value(text[1..]) is int below ? (0, below - 1) : null;
        if (text.StartsWith(">=", StringComparison.Ordinal))
            return Value(text[2..]) is int least ? (least, int.MaxValue) : null;
        if (text.StartsWith('>'))
            return Value(text[1..]) is int above ? (above + 1, int.MaxValue) : null;

        int dash = text.IndexOf('-');
        if (dash < 0)
            return Value(text) is int only ? (only, only) : null;
        return Value(text[..dash]) is int first && Value(text[(dash + 1)..]) is int last && last >= first ? (first, last) : null;
    }

    /// <summary>Decimal, hexadecimal after $ or 0x, and a k for 1,024.</summary>
    private static int? Value(string text)
    {
        string digits = text.StartsWith('$') ? text[1..] : text.StartsWith("0x", StringComparison.Ordinal) ? text[2..] : string.Empty;
        if (digits.Length is > 0 and <= 5)
            return int.TryParse(digits, NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out int hex) ? hex : null;

        bool kilo = text.EndsWith('k');
        return double.TryParse(kilo ? text[..^1] : text, kilo ? NumberStyles.AllowDecimalPoint : NumberStyles.None, CultureInfo.InvariantCulture, out double number)
            && number < 1_000_000 ? (int)(number * (kilo ? 1024 : 1)) : null;
    }
}
