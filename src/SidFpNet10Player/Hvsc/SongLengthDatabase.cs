using System.Globalization;
using System.Security.Cryptography;
using SidFpNet10Player.Model;
using SidFpNet10Player.Text;

namespace SidFpNet10Player.Hvsc;

/// <param name="Lengths">
/// One entry per subtune, in order. Null where the database has a token that
/// does not parse, so every later subtune keeps its own length.
/// </param>
public sealed record SongLengthInfo(
    string DatabasePath,
    string? HvscPath,
    string MatchedMd5,
    IReadOnlyList<TimeSpan?> Lengths)
{
    public TimeSpan? GetLengthForSubtune(int subtune)
    {
        if (subtune <= 0 || subtune > Lengths.Count)
            return null;

        return Lengths[subtune - 1];
    }

    public string FormatLengthList()
    {
        if (Lengths.Count == 0)
            return "-";

        return string.Join("  ", Lengths.Select((length, index) => $"#{index + 1}: {(length is TimeSpan l ? TimeFormat.SongLength(l) : "?")}"));
    }
}

public static class SongLengthDatabase
{
    /// <summary>
    /// The tune's entry in <paramref name="databasePath"/>, or null when it has none.
    /// Matched in one pass on either key: the whole-file MD5 that HVSC indexes by,
    /// and the one libsidplayfp computed for the tune. They agreed on 1500 of 1500
    /// HVSC tunes tried, but hashing a file of at most 64 KB costs nothing next to
    /// the scan, so neither is trusted alone.
    /// </summary>
    public static SongLengthInfo? Lookup(string databasePath, string sidFilePath, SidTuneInfo tuneInfo)
    {
        HashSet<string> wanted = new(StringComparer.OrdinalIgnoreCase) { ComputeFullFileMd5(sidFilePath) };
        if (IsMd5(tuneInfo.Md5))
            wanted.Add(tuneInfo.Md5);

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

            return new SongLengthInfo(databasePath, lastHvscPath, key, ParseLengthList(line[(separator + 1)..].Trim()));
        }

        return null;
    }

    internal static IReadOnlyList<TimeSpan?> ParseLengthList(string values)
    {
        List<TimeSpan?> result = new();

        foreach (string rawToken in values.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            string token = rawToken;
            int attributeStart = token.IndexOf('(');
            if (attributeStart >= 0)
                token = token[..attributeStart];

            // Keep a slot even for a token that does not parse. Skipping it shifted
            // every later subtune onto its neighbour's length.
            result.Add(TryParseLength(token, out TimeSpan length) ? length : null);
        }

        return result;
    }

    private static bool TryParseLength(string text, out TimeSpan length)
    {
        length = TimeSpan.Zero;
        string[] parts = text.Split(':', 2);
        if (parts.Length != 2)
            return false;

        if (!int.TryParse(parts[0], NumberStyles.None, CultureInfo.InvariantCulture, out int minutes))
            return false;

        string secondsPart = parts[1];
        string[] secondsParts = secondsPart.Split('.', 2);
        if (!int.TryParse(secondsParts[0], NumberStyles.None, CultureInfo.InvariantCulture, out int seconds))
            return false;

        int milliseconds = 0;
        if (secondsParts.Length == 2)
        {
            string fraction = secondsParts[1];
            if (fraction.Length == 0 || fraction.Length > 3)
                return false;

            while (fraction.Length < 3)
                fraction += "0";

            if (!int.TryParse(fraction, NumberStyles.None, CultureInfo.InvariantCulture, out milliseconds))
                return false;
        }

        length = new TimeSpan(0, 0, minutes, seconds, milliseconds);
        return true;
    }

    private static string ComputeFullFileMd5(string path)
    {
        byte[] hash = MD5.HashData(File.ReadAllBytes(path));
        return Convert.ToHexString(hash).ToLowerInvariant();
    }

    /// <summary>True for a 32-character hex string, the shape of an HVSC song-length key.</summary>
    internal static bool IsMd5(string value) => value.Length == 32 && value.All(char.IsAsciiHexDigit);
}
