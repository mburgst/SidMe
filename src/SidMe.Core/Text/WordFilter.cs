namespace SidMe.Text;

/// <summary>What is typed into a filter: a text matches when it holds every word, in any order and letter case.</summary>
internal sealed class WordFilter(string typed)
{
    private readonly string[] _words = typed.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);

    public bool IsEmpty => _words.Length == 0;

    /// <param name="more">A second text, in which a word may be instead.</param>
    public bool Matches(string text, string more = "") => _words.All(word =>
        text.Contains(word, StringComparison.OrdinalIgnoreCase) || more.Contains(word, StringComparison.OrdinalIgnoreCase));
}
