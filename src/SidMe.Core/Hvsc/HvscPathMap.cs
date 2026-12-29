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

    public HvscPathMap(Dictionary<string, T> entries)
    {
        _exact = entries;
        _aliases = new Dictionary<string, string?>(entries.Count, StringComparer.OrdinalIgnoreCase);
        foreach (string key in entries.Keys)
            if (!_aliases.TryAdd(key, key))
                _aliases[key] = null; // ambiguous, only an exact spelling can be used
    }

    public bool TryGetValue(string key, [MaybeNullWhen(false)] out T value) =>
        TryGetValue(key, out value, out _);

    public bool TryGetValue(string key, [MaybeNullWhen(false)] out T value, out string? matched)
    {
        matched = key;
        return _exact.TryGetValue(key, out value)
            || (_aliases.TryGetValue(key, out matched) && matched is not null && _exact.TryGetValue(matched, out value));
    }
}
