using System.Text;

namespace SidMe.App;

/// <summary>
/// The paths in what a terminal types when files are dropped on it: quoted where a
/// name has spaces, on Unix with backslashes instead in some terminals.
/// </summary>
internal static class DroppedPaths
{
    public static IReadOnlyList<string> Parse(string typed, bool windows)
    {
        var paths = new List<string>();
        var path = new StringBuilder();
        char quote = '\0';

        void End()
        {
            if (path.Length > 0)
                paths.Add(path.ToString());
            path.Clear();
        }

        for (int i = 0; i < typed.Length; i++)
        {
            char c = typed[i];
            if (quote != '\0' && c == quote)
                quote = '\0';
            else if (quote == '\0' && (c == '"' || (c == '\'' && !windows)))
                quote = c;
            else if (quote != '\'' && c == '\\' && !windows && i + 1 < typed.Length)
                path.Append(typed[++i]);
            else if (quote == '\0' && c is ' ' or '\r' or '\n' or '\t')
                End();
            else
                path.Append(c);
        }

        End();
        return paths;
    }
}
