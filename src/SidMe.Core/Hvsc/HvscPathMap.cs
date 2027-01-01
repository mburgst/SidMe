using System.Diagnostics.CodeAnalysis;

namespace SidMe.Hvsc;

/// <summary>
/// Data keyed by the paths in HVSC documents. A change of case in one document
/// should not hide an entry, but two distinct spellings must remain distinct.
/// </summary>
internal sealed class HvscPathMap<T>
{
    private readonly Dictionary<string, T> _exact;
    private readonly Dictionary<string, string?> _aliases;
    private readonly Dictionary<string, List<T>>? _variants;

    public HvscPathMap(Dictionary<string, T> entries)
    {
        _exact = entries;
        _aliases = new Dictionary<string, string?>(entries.Count, StringComparer.OrdinalIgnoreCase);
        foreach (string key in entries.Keys)
        {
            if (_aliases.TryAdd(key, key))
                continue;
            var variants = _variants ??= new(StringComparer.OrdinalIgnoreCase);
            if (_aliases[key] is string first)
            {
                variants.Add(key, [entries[first]]);
                _aliases[key] = null; // ambiguous, only an exact spelling can be used
            }
            variants[key].Add(entries[key]);
        }
    }

    public bool TryGetValue(string key, [MaybeNullWhen(false)] out T value) =>
        TryGetValue(key, out value, out _);

    public bool TryGetValue(string key, [MaybeNullWhen(false)] out T value, out string? matched)
    {
        matched = key;
        return _exact.TryGetValue(key, out value)
            || (_aliases.TryGetValue(key, out matched) && matched is not null && _exact.TryGetValue(matched, out value));
    }

    // Same rule as DeclaresPath, using the already decoded catalogue. An
    // exact declaration wins. A third spelling must agree with every alias.
    public bool Conflicts<TKey>(string name, TKey key, Func<T, TKey, bool> differs)
    {
        if (TryGetValue(name, out T? value))
            return differs(value, key);
        if (_variants is not null && _variants.TryGetValue(name, out var variants))
            foreach (T variant in variants)
                if (differs(variant, key))
                    return true;
        return false;
    }
}
