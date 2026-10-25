using System.Text;
using SidFpNet10Player.Model;
using SidFpNet10Player.Text;

namespace SidFpNet10Player.Hvsc;

public sealed record StilInfo(
    string DatabasePath,
    string HvscPath,
    IReadOnlyList<string> EntryLines,
    IReadOnlyList<string> CurrentSubtuneLines,
    IReadOnlyList<string> DirectoryLines)
{
    public bool HasAnyText => EntryLines.Count > 0 || DirectoryLines.Count > 0;
}

public static class StilDatabase
{
    /// <summary>
    /// The tune's STIL text from <paramref name="stilPath"/>, looked up by its HVSC
    /// path, or null when there is none. Both come from the same
    /// <see cref="HvscCollection"/>, so the key always belongs to that database.
    /// </summary>
    public static StilInfo? Lookup(string stilPath, string hvscPath, SidTuneInfo tuneInfo)
    {
        if (string.IsNullOrWhiteSpace(hvscPath))
            return null;

        // The folder header sorts before the files in it, so one pass picks up both.
        int lastSlash = hvscPath.LastIndexOf('/');
        string directoryPath = lastSlash >= 0 ? hvscPath[..(lastSlash + 1)] : string.Empty;

        (List<string> entryLines, List<string> directoryLines) = FindEntries(stilPath, hvscPath, directoryPath);
        if (entryLines.Count == 0 && directoryLines.Count == 0)
            return null;

        IReadOnlyList<string> currentSubtuneLines = ExtractCurrentSubtune(entryLines, tuneInfo.CurrentSong <= 0 ? 1 : tuneInfo.CurrentSong);
        return new StilInfo(stilPath, hvscPath, entryLines, currentSubtuneLines, directoryLines);
    }

    /// <summary>
    /// Collects the tune's own STIL entry and, separately, the entry for the folder
    /// it lives in. 248 folders in the real STIL.txt carry a comment that applies to
    /// every tune inside them, and for many tunes it is the only STIL text there is.
    /// </summary>
    private static (List<string> Entry, List<string> Directory) FindEntries(string stilPath, string hvscPath, string directoryPath)
    {
        List<string> entry = new();
        List<string> directory = new();
        List<string>? capturing = null;

        foreach (string rawLine in File.ReadLines(stilPath, SidCharset.HvscDocuments))
        {
            string line = rawLine.TrimEnd('\r', '\n');

            if (line.StartsWith('/'))
            {
                string header = line.Trim();

                // The tune's own entry is the last thing we need, so stop there.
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

        return (entry, directory);
    }

    internal static IReadOnlyList<string> ExtractCurrentSubtune(IReadOnlyList<string> entryLines, int subtune)
    {
        if (entryLines.Count <= 1)
            return Array.Empty<string>();

        string wantedMarker = $"(#{subtune})";
        int firstBlock = -1;
        int wantedBlock = -1;
        int wantedEnd = entryLines.Count;

        for (int i = 1; i < entryLines.Count; i++)
        {
            string trimmed = entryLines[i].Trim();
            if (IsSubtuneMarker(trimmed))
            {
                if (firstBlock < 0)
                    firstBlock = i;

                if (wantedBlock >= 0)
                {
                    wantedEnd = i;
                    break;
                }

                if (string.Equals(trimmed, wantedMarker, StringComparison.OrdinalIgnoreCase))
                    wantedBlock = i;
            }
        }

        if (firstBlock < 0)
            return entryLines.Skip(1).ToArray();

        List<string> result = new();

        // Preserve file-global lines above the first numbered block.
        for (int i = 1; i < firstBlock; i++)
        {
            if (!string.IsNullOrWhiteSpace(entryLines[i]))
                result.Add(entryLines[i]);
        }

        if (wantedBlock < 0)
            return result;

        for (int i = wantedBlock; i < wantedEnd; i++)
            result.Add(entryLines[i]);

        return result;
    }

    private static bool IsSubtuneMarker(string text)
    {
        if (!text.StartsWith("(#", StringComparison.Ordinal) || !text.EndsWith(')'))
            return false;

        string number = text[2..^1];
        return number.Length > 0 && number.All(char.IsDigit);
    }
}
