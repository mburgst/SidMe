using SidFpNet10Player.Text;

namespace SidFpNet10Player.Checks.Harness;

/// <summary>
/// The top-down scans the app used before it indexed the HVSC databases, kept as
/// the reference the index is checked against. The STIL scan carries the one
/// change made to both since: an entry also ends at a section banner, and the
/// blank lines after it are not part of it.
/// </summary>
internal static class LinearHvscScan
{
    /// <summary>The first line whose key is in <paramref name="wanted"/>, with the path comment before it.</summary>
    public static (string Md5, string? HvscPath, string Values)? FindSongLengths(string databasePath, HashSet<string> wanted)
    {
        string? lastHvscPath = null;

        foreach (string rawLine in File.ReadLines(databasePath, SidCharset.HvscDocuments))
        {
            string line = rawLine.Trim();
            if (line.Length == 0 || line.StartsWith('['))
                continue;

            if (line.StartsWith(';'))
            {
                string comment = line[1..].Trim();
                if (comment.StartsWith('/'))
                    lastHvscPath = comment;
                continue;
            }

            int separator = line.IndexOf('=');
            if (separator <= 0)
                continue;

            string key = line[..separator].Trim();
            if (!wanted.Contains(key))
                continue;

            return (key, lastHvscPath, line[(separator + 1)..].Trim());
        }

        return null;
    }

    /// <summary>The tune's STIL entry and its folder's, both header lines included.</summary>
    public static (List<string> Entry, List<string> Directory) FindStil(string stilPath, string hvscPath, string directoryPath)
    {
        List<string> entry = new();
        List<string> directory = new();
        List<string>? capturing = null;

        foreach (string rawLine in File.ReadLines(stilPath, SidCharset.HvscDocuments))
        {
            string line = rawLine.TrimEnd('\r', '\n');

            // "### /DEMOS/A-F ####" ends an entry just as the next header does.
            if (line.StartsWith('#'))
            {
                if (capturing is not null && ReferenceEquals(capturing, entry))
                    break;
                capturing = null;
                continue;
            }

            if (line.StartsWith('/'))
            {
                string header = line.Trim();

                // The tune's own entry is the last thing needed, so stop there.
                if (capturing is not null && ReferenceEquals(capturing, entry))
                    break;

                capturing = null;

                if (string.Equals(header, hvscPath, StringComparison.OrdinalIgnoreCase))
                    capturing = entry;
                else if (directoryPath.Length > 0 && string.Equals(header, directoryPath, StringComparison.OrdinalIgnoreCase))
                    capturing = directory;

                capturing?.Add(line);
                continue;
            }

            capturing?.Add(line);
        }

        foreach (List<string> lines in new[] { entry, directory })
        {
            while (lines.Count > 1 && string.IsNullOrWhiteSpace(lines[^1]))
                lines.RemoveAt(lines.Count - 1);
        }

        return (entry, directory);
    }
}
