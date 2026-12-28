using System.Buffers;
using System.Globalization;
using System.Reflection;
using System.Text;

namespace SidMe.Players;

/// <summary>A recognised play routine and what the notes say about it.</summary>
public sealed record MusicRoutine(string Id, IReadOnlyDictionary<string, string> Notes)
{
    /// <summary>One line for a details list: readable name, author and release where known.</summary>
    public string Describe()
    {
        // Ids are single tokens and use underscores in place of spaces.
        string name = Note("NAME") is { Length: > 0 } given ? given : Id.Replace('_', ' ');

        // Many routines are simply called after their author; saying it once is enough.
        string author = Note("AUTHOR");
        return Join(" - ", name, author == name ? "" : author, Note("RELEASED"));
    }

    /// <summary>Comment and reference; empty when neither is known.</summary>
    public string About => Join(Environment.NewLine, Note("COMMENT"), Note("REFERENCE"));

    private string Note(string key) => Notes.TryGetValue(key, out string? value) ? value : "";

    private static string Join(string separator, params string[] parts) =>
        string.Join(separator, parts.Where(part => part.Length > 0));
}

/// <summary>Recognises play routines by byte signatures. Immutable, so safe to share between threads.</summary>
internal sealed class MusicRoutines
{
    private const int PairCount = 65536;

    private static readonly string[] NoteKeys = ["NAME", "AUTHOR", "RELEASED", "REFERENCE", "COMMENT"];
    private static readonly char[] Blanks = [' ', '\t', '\r', '\n', '\f', '\v', '\uFEFF'];
    private static readonly Lazy<MusicRoutines> LazyDefault =
        new(() => new MusicRoutines(ReadResource("sidid.cfg"), ReadResource("sidid.nfo")));

    // In file order, which is the order of precedence.
    private readonly List<Signature> _signatures = [];

    public MusicRoutines(string signatures, string notes)
    {
        ReadSignatures(signatures, ReadNotes(notes));
        Count = _signatures.Select(signature => signature.Routine.Id).Distinct(StringComparer.Ordinal).Count();
    }

    public static MusicRoutines Default => LazyDefault.Value;

    /// <summary>The routines that can be recognised, some of them by several signatures.</summary>
    public IEnumerable<MusicRoutine> All => _signatures.Select(signature => signature.Routine).DistinctBy(routine => routine.Id);

    /// <summary>Number of different routines that have at least one usable signature.</summary>
    public int Count { get; }

    public static MusicRoutine? IdentifyFile(string path)
    {
        byte[] file;
        try
        {
            file = SidPlayer.ReadSidFile(path);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            return null;
        }

        return Default.Identify(file);
    }

    public MusicRoutine? Identify(ReadOnlySpan<byte> file)
    {
        // Counting the byte pairs once rules out most signatures without a search,
        // and lets the remaining ones search for their rarest pair.
        int[] pairs = ArrayPool<int>.Shared.Rent(PairCount);
        try
        {
            Array.Clear(pairs, 0, PairCount);
            Span<int> singles = stackalloc int[256];
            singles.Clear();
            for (int i = 0; i < file.Length; i++)
            {
                singles[file[i]]++;
                if (i > 0)
                {
                    pairs[(file[i - 1] << 8) | file[i]]++;
                }
            }

            foreach (Signature signature in _signatures)
            {
                if (Matches(signature.Parts, file, singles, pairs))
                {
                    return signature.Routine;
                }
            }

            return null;
        }
        finally
        {
            ArrayPool<int>.Shared.Return(pairs);
        }
    }

    private static bool Matches(Part[] parts, ReadOnlySpan<byte> file, ReadOnlySpan<int> singles, ReadOnlySpan<int> pairs)
    {
        foreach (Part part in parts)
        {
            if (!part.CanOccur(singles, pairs))
            {
                return false;
            }
        }

        // The earliest place for each part leaves the most room for the next ones,
        // so a part that was found never has to be moved again.
        foreach (Part part in parts)
        {
            int end = part.FindEnd(file, singles, pairs);
            if (end < 0)
            {
                return false;
            }

            file = file[end..];
        }

        return true;
    }

    private void ReadSignatures(string text, Dictionary<string, Dictionary<string, string>> notes)
    {
        MusicRoutine? routine = null;
        List<Part> parts = [];
        List<short> bytes = [];

        void EndPart()
        {
            // Empty when AND stands first, last or twice in a row: it then adds nothing.
            if (bytes.Count > 0)
            {
                parts.Add(new Part([.. bytes]));
                bytes.Clear();
            }
        }

        foreach (string token in text.Split(Blanks, StringSplitOptions.RemoveEmptyEntries))
        {
            if (token == "??")
            {
                bytes.Add(Part.Any);
            }
            else if (token == "AND")
            {
                EndPart();
            }
            else if (token == "END")
            {
                EndPart();

                // A signature without a single fixed byte would claim every file.
                if (routine is not null && parts.Exists(part => part.HasFixedByte))
                {
                    _signatures.Add(new Signature(routine, [.. parts]));
                }

                parts.Clear();
            }
            else if (token.Length == 2 && char.IsAsciiHexDigit(token[0]) && char.IsAsciiHexDigit(token[1]))
            {
                bytes.Add(byte.Parse(token, NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture));
            }
            else
            {
                // A signature cut off before its END is dropped: a shortened one would match too much.
                parts.Clear();
                bytes.Clear();
                routine = new MusicRoutine(token, notes.TryGetValue(token, out var found) ? found : []);
            }
        }
    }

    private static Dictionary<string, Dictionary<string, string>> ReadNotes(string text)
    {
        Dictionary<string, Dictionary<string, StringBuilder>> blocks = new(StringComparer.Ordinal);
        Dictionary<string, StringBuilder>? block = null;
        StringBuilder? value = null;
        bool afterBlank = true;

        foreach (ReadOnlySpan<char> line in text.AsSpan().TrimStart('\uFEFF').EnumerateLines())
        {
            ReadOnlySpan<char> content = line.Trim();
            if (content.IsEmpty)
            {
                afterBlank = true;
                continue;
            }

            // Only the first line of a block is a name: keys are right-aligned,
            // so the longest one, REFERENCE, starts at column 0 as well.
            if (afterBlank && !char.IsWhiteSpace(line[0]))
            {
                string name = content.ToString();
                if (!blocks.TryGetValue(name, out block))
                {
                    blocks[name] = block = new(StringComparer.Ordinal);
                }

                value = null;
            }
            else if (block is not null)
            {
                // Only the known keys count, since comments contain words with a colon too.
                string? key = KeyOf(content);
                if (key is not null)
                {
                    content = content[(key.Length + 1)..].Trim();
                    if (!block.TryGetValue(key, out value))
                    {
                        block[key] = value = new StringBuilder();
                    }
                }

                if (value is not null && !content.IsEmpty)
                {
                    if (value.Length > 0)
                    {
                        value.Append(' ');
                    }

                    value.Append(content);
                }
            }

            afterBlank = false;
        }

        return blocks.ToDictionary(
            entry => entry.Key,
            entry => entry.Value.ToDictionary(note => note.Key, note => note.Value.ToString(), StringComparer.Ordinal),
            StringComparer.Ordinal);
    }

    private static string? KeyOf(ReadOnlySpan<char> content)
    {
        foreach (string key in NoteKeys)
        {
            if (content.Length > key.Length && content[key.Length] == ':' && content.StartsWith(key, StringComparison.Ordinal))
            {
                return key;
            }
        }

        return null;
    }

    private static string ReadResource(string name)
    {
        using Stream? stream = Assembly.GetExecutingAssembly().GetManifestResourceStream(name);
        if (stream is null)
        {
            return "";
        }

        using StreamReader reader = new(stream, Encoding.UTF8);
        return reader.ReadToEnd();
    }

    private sealed record Signature(MusicRoutine Routine, Part[] Parts);

    /// <summary>The bytes between two ANDs: fixed length, some of them arbitrary.</summary>
    private sealed class Part
    {
        public const short Any = -1;

        private readonly short[] _bytes;

        // Offsets of fixed bytes, and of those followed directly by another fixed byte.
        private readonly int[] _fixed;
        private readonly int[] _pairs;

        public Part(short[] bytes)
        {
            _bytes = bytes;
            _fixed = [.. Enumerable.Range(0, bytes.Length).Where(i => bytes[i] != Any)];
            _pairs = [.. _fixed.Where(i => i + 1 < bytes.Length && bytes[i + 1] != Any)];
        }

        public bool HasFixedByte => _fixed.Length > 0;

        public bool CanOccur(ReadOnlySpan<int> singles, ReadOnlySpan<int> pairs)
        {
            foreach (int offset in _pairs)
            {
                if (pairs[PairAt(offset)] == 0)
                {
                    return false;
                }
            }

            foreach (int offset in _fixed)
            {
                if (singles[_bytes[offset]] == 0)
                {
                    return false;
                }
            }

            return true;
        }

        /// <summary>Position after the first occurrence, or -1.</summary>
        public int FindEnd(ReadOnlySpan<byte> file, ReadOnlySpan<int> singles, ReadOnlySpan<int> pairs)
        {
            int lastStart = file.Length - _bytes.Length;
            if (lastStart < 0)
            {
                return -1;
            }

            if (!HasFixedByte)
            {
                return _bytes.Length;
            }

            // Look for the rarest piece only and compare the rest where it occurs.
            int anchor = _fixed[0];
            int length = 1;
            int rarest = int.MaxValue;
            foreach (int offset in _fixed)
            {
                if (singles[_bytes[offset]] < rarest)
                {
                    rarest = singles[_bytes[offset]];
                    anchor = offset;
                }
            }

            foreach (int offset in _pairs)
            {
                if (pairs[PairAt(offset)] < rarest)
                {
                    rarest = pairs[PairAt(offset)];
                    anchor = offset;
                    length = 2;
                }
            }

            Span<byte> wanted = [(byte)_bytes[anchor], length == 2 ? (byte)_bytes[anchor + 1] : (byte)0];
            wanted = wanted[..length];

            // Cut off where the part would no longer fit before the end of the file.
            ReadOnlySpan<byte> searched = file[..(lastStart + anchor + length)];
            int from = anchor;
            while (true)
            {
                int found = searched[from..].IndexOf(wanted);
                if (found < 0)
                {
                    return -1;
                }

                int start = from + found - anchor;
                if (IsAt(file.Slice(start, _bytes.Length)))
                {
                    return start + _bytes.Length;
                }

                from += found + 1;
            }
        }

        private int PairAt(int offset) => (_bytes[offset] << 8) | (ushort)_bytes[offset + 1];

        private bool IsAt(ReadOnlySpan<byte> place)
        {
            foreach (int offset in _fixed)
            {
                if (place[offset] != _bytes[offset])
                {
                    return false;
                }
            }

            return true;
        }
    }
}
