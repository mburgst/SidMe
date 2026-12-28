namespace SidMe.Text;

/// <summary>What is typed into a filter: a text matches when it holds every word, in any order and letter case.</summary>
internal sealed class WordFilter(string typed)
{
    private readonly string[] _words = typed.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);

    public bool IsEmpty => _words.Length == 0;

    /// <param name="more">A second text, in which a word may be instead.</param>
    public bool Matches(string text, string more = "") => MatchesFields(text, more);

    /// <summary>Search fields separated by blanks without first building the displayed row.</summary>
    public bool MatchesFields(params ReadOnlySpan<string> fields)
    {
        foreach (string word in _words)
        {
            bool found = false;
            foreach (string field in fields)
            {
                if (!field.Contains(word, StringComparison.OrdinalIgnoreCase))
                    continue;
                found = true;
                break;
            }
            if (!found)
                return false;
        }
        return true;
    }
}
