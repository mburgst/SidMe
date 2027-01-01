using System.IO.Enumeration;

namespace SidMe.App;

internal static class Paths
{
    /// <summary>
    /// The first candidate that names an existing directory, as given, or the
    /// current directory when none does. Blank candidates are skipped.
    /// </summary>
    public static string FirstExistingDirectory(params string?[] candidates)
    {
        foreach (string? candidate in candidates)
        {
            if (!string.IsNullOrWhiteSpace(candidate) && Directory.Exists(candidate))
                return candidate;
        }

        return Environment.CurrentDirectory;
    }

    /// <summary>The folder a file is in, or null for a blank or rootless path.</summary>
    public static string? DirectoryOf(string? file) =>
        string.IsNullOrWhiteSpace(file) ? null : Path.GetDirectoryName(file);

    /// <summary>
    /// Where <paramref name="path"/> is in <paramref name="paths"/>, -1 when it is
    /// not. An exact match first; then, because macOS and many mounted volumes
    /// ignore letter case, the one entry that differs only in case. A tune opened
    /// as commando.sid on such a volume is listed as Commando.sid, and auto-advance
    /// then thought it had reached the end of the folder. Blank entries are skipped.
    /// </summary>
    public static int IndexOf(IReadOnlyList<string?> paths, string path)
    {
        string full = Path.GetFullPath(path);
        int caseless = -1;
        for (int i = 0; i < paths.Count; i++)
        {
            if (string.IsNullOrEmpty(paths[i]))
                continue;

            string candidate = Path.GetFullPath(paths[i]!);
            if (string.Equals(candidate, full, StringComparison.Ordinal))
                return i;
            if (string.Equals(candidate, full, StringComparison.OrdinalIgnoreCase))
                caseless = caseless == -1 ? i : -2;   // ambiguous unless an exact match follows
        }

        return Math.Max(caseless, -1);
    }

    /// <summary>
    /// Two actual entries may differ only by case, even on a volume mounted
    /// on Windows or macOS. Inspect the differing components only when a pair
    /// of spellings collides. Keep both when the files cannot be checked.
    /// </summary>
    public static bool SameFile(string left, string right, NameScan? scan = null)
    {
        if (left == right)
            return true;
        if (!string.Equals(left, right, StringComparison.OrdinalIgnoreCase)
            || !(File.Exists(left) || Directory.Exists(left)) || !(File.Exists(right) || Directory.Exists(right)))
            return false;

        try
        {
            left = Path.GetFullPath(left);
            right = Path.GetFullPath(right);
            while (left != right && Path.GetDirectoryName(left) is string parent && Path.GetDirectoryName(right) is string other)
            {
                string a = Path.GetFileName(left), b = Path.GetFileName(right);
                if (a != b && !(scan?.IsUnique(parent, a) ?? IsUnique(parent, a)))
                    return false;
                (left, right) = (parent, other);
            }
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private static bool IsUnique(string parent, string name)
    {
        // An alias must be checked again after a drive reconnects. Compare
        // names in the enumeration buffer, without materialising a path for
        // every neighbour on each window refresh. Include hidden files too.
        var entries = new FileSystemEnumerable<byte>(parent, static (ref FileSystemEntry _) => 1,
            new EnumerationOptions { AttributesToSkip = 0, IgnoreInaccessible = false })
        {
            ShouldIncludePredicate = (ref FileSystemEntry entry) =>
                entry.FileName.Equals(name.AsSpan(), StringComparison.OrdinalIgnoreCase)
        };
        int matches = 0;
        foreach (byte _ in entries)
            if (++matches > 1)
                return false;
        return matches == 1;
    }

    /// <summary>One directory pass per spelling, scoped to a single playlist comparison.</summary>
    internal sealed class NameScan
    {
        private readonly Dictionary<string, Dictionary<string, bool>> _folders = new(StringComparer.Ordinal);
        private readonly HashSet<string>? _wanted;

        public NameScan() { }

        // A case difference can also be in a parent component. Include
        // each parent chain once, keeping the scan independent of the
        // number of unrelated entries beside the files being merged.
        internal NameScan(IEnumerable<string> paths)
        {
            _wanted = new(StringComparer.OrdinalIgnoreCase);
            var parents = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (string path in paths)
            {
                _wanted.Add(Path.GetFileName(path));
                string? parent = Path.GetDirectoryName(path);
                while (parent is not null && parents.Add(parent))
                {
                    _wanted.Add(Path.GetFileName(parent));
                    parent = Path.GetDirectoryName(parent);
                }
            }
        }

        // A refresh knows all the names it needs. Keep only those names in
        // the scan, including hidden files and ambiguous case variants.
        public static NameScan ForNames(string parent, IEnumerable<string> names)
        {
            var scan = new NameScan();
            scan._folders.Add(parent, Selected(parent, new(names, StringComparer.OrdinalIgnoreCase)));
            return scan;
        }

        private static Dictionary<string, bool> Selected(string parent, HashSet<string> wanted)
        {
            var unique = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
            var entries = new FileSystemEnumerable<string?>(parent,
                (ref FileSystemEntry entry) => wanted.GetAlternateLookup<ReadOnlySpan<char>>()
                    .TryGetValue(entry.FileName, out string? name) ? name : null,
                new EnumerationOptions { AttributesToSkip = 0, IgnoreInaccessible = false });
            foreach (string? name in entries)
                if (name is not null && !unique.TryAdd(name, true))
                    unique[name] = false;
            return unique;
        }

        public bool IsUnique(string parent, string name)
        {
            if (!_folders.TryGetValue(parent, out var unique))
            {
                if (_wanted is not null)
                    unique = Selected(parent, _wanted);
                else
                {
                    unique = new(StringComparer.OrdinalIgnoreCase);
                    foreach (string entry in Directory.EnumerateFileSystemEntries(parent))
                    {
                        string child = Path.GetFileName(entry);
                        if (!unique.TryAdd(child, true))
                            unique[child] = false;
                    }
                }
                _folders.Add(parent, unique);
            }
            return unique.GetValueOrDefault(name);
        }
    }

    internal static readonly IEqualityComparer<string> FileNames = EqualityComparer<string>.Create(
        static (a, b) => a == b || (a is not null && b is not null && SameFile(a, b)),
        StringComparer.OrdinalIgnoreCase.GetHashCode);

    /// <summary>A malformed entry must not prevent opening the rest of a list. A missing file may just be offline.</summary>
    internal static string? FullPath(string? file)
    {
        if (string.IsNullOrWhiteSpace(file))
            return null;
        try { return Path.GetFullPath(file); }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return null;
        }
    }

    /// <summary>Share directory scans only within one read of a list.</summary>
    internal static IEqualityComparer<string> ScannedFileNames(IEnumerable<string> candidates)
    {
        NameScan? scan = null;
        return EqualityComparer<string>.Create(
            (a, b) => a == b || (a is not null && b is not null &&
                SameFile(a, b, scan ??= new(candidates))),
            StringComparer.OrdinalIgnoreCase.GetHashCode);
    }

    /// <summary>One full path per file, preserving the input order.</summary>
    public static IEnumerable<string> UniqueFiles(IEnumerable<string> files, int limit = int.MaxValue)
    {
        // Keep ordinary lists streaming. After a case collision a batch
        // contains every name we may need to compare, including against
        // earlier batches, since the two full paths agree apart from case.
        var batch = new List<string>();
        NameScan? scan = null;
        bool compared = false;
        bool Equal(string? a, string? b)
        {
            if (a == b) return true;
            if (a is null || b is null || !a.Equals(b, StringComparison.OrdinalIgnoreCase)) return false;
            // A lone pair needs neither a table nor the neighbouring names.
            if (compared) scan ??= new NameScan(batch);
            compared = true;
            return SameFile(a, b, scan);
        }

        var seen = new HashSet<string>(EqualityComparer<string>.Create(Equal, StringComparer.OrdinalIgnoreCase.GetHashCode));
        using var input = files.GetEnumerator();
        while (seen.Count < limit)
        {
            if (!compared)
            {
                if (!input.MoveNext())
                    yield break;
                if (FullPath(input.Current) is string first && seen.Add(first))
                    yield return first;
                continue;
            }
            // Never read past a full drop, even inside a recursive listing.
            batch.Clear();
            int capacity = Math.Min(4096, limit - seen.Count);
            while (batch.Count < capacity && input.MoveNext())
                if (FullPath(input.Current) is string path)
                    batch.Add(path);
            scan = null;
            foreach (string path in batch)
                if (seen.Add(path))
                    yield return path;
            if (batch.Count < capacity)
                yield break;
        }
    }
}
