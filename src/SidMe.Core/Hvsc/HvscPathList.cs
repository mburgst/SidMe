namespace SidMe.Hvsc;

/// <summary>
/// Every tune HVSC lists, by its path in Songlengths.md5, for finding one by name.
/// A collection holds some 60,000 tunes, and reaching one meant knowing which
/// composer's folder it was in.
/// </summary>
internal sealed class HvscPathList
{
    private readonly string[] _paths;

    public HvscPathList(string[] paths) => _paths = paths;

    // Fingerprint of the bytes these exact paths came from, including the
    // declared keys. The on-disk title index is bound to this catalogue.
    internal string CatalogueId { get; init; } = string.Empty;
    // A v4 checkpoint stores titles, not the digest of a row without a
    // valid declaration. Verify just these exceptions before joining STIL.
    internal int[] Unkeyed { get; init; } = [];
    // For just a few exceptions, a linear scan of the declared keys is
    // cheaper than building a second index of every length and folder.
    internal UInt128[]? NamedKeys { get; init; }

    // Keep the catalogue's original ordinals for cache rows and offsets.
    // Only names occurring more than once (including case variants) need
    // extra state. Two differently spelled paths can have unrelated keys.
    internal sealed class Collisions
    {
        private readonly Dictionary<string, UInt128?> _keys = new(StringComparer.Ordinal);
        public HashSet<string> Repeated { get; } = new(StringComparer.Ordinal);
        public HashSet<int> ExtraRows { get; } = [];

        public void Add(string path, int row, UInt128? key)
        {
            if (_keys.TryAdd(path, key))
                return;
            _keys[path] ??= key;
            Repeated.Add(path);
            ExtraRows.Add(row);
        }

        public bool Allows(string path, string? matched, UInt128? actual = null) =>
            matched is null || matched == path || _keys.GetValueOrDefault(matched) is not { } other
            || (actual ?? _keys.GetValueOrDefault(path)) == other;
    }

    internal Collisions? Names { get; init; }

    public int Count => _paths.Length;

    public string this[int index] => _paths[index];

    /// <summary>
    /// The paths holding every word of <paramref name="query"/>, in any order and
    /// letter case: first those whose file name holds them all, then those matched
    /// through a folder's name as well, each in the database's order. At most
    /// <paramref name="max"/> are returned; <c>Total</c> counts them all. An empty
    /// query matches everything.
    /// </summary>
    public (List<string> Shown, int Total) Find(string query, int max)
    {
        string[] terms = query.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        var inName = new List<string>();
        var inPath = new List<string>();
        int total = 0;

        for (int i = 0; i < _paths.Length; i++)
        {
            if (Names?.ExtraRows.Contains(i) == true)
                continue;
            string path = _paths[i];
            ReadOnlySpan<char> whole = path;
            ReadOnlySpan<char> name = whole[(whole.LastIndexOf('/') + 1)..];
            bool matches = true;
            bool allInName = true;
            foreach (string term in terms)
            {
                if (!whole.Contains(term, StringComparison.OrdinalIgnoreCase))
                {
                    matches = false;
                    break;
                }
                allInName = allInName && name.Contains(term, StringComparison.OrdinalIgnoreCase);
            }

            if (!matches)
                continue;

            total++;
            if (allInName && inName.Count < max)
                inName.Add(path);
            else if (!allInName && inPath.Count < max)
                inPath.Add(path);
        }

        inName.AddRange(inPath.Take(max - inName.Count));
        return (inName, total);
    }
}
