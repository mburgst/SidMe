using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using SidFpNet10Player.Model;
using SidFpNet10Player.Text;

namespace SidFpNet10Player.Hvsc;

public sealed record SongLengthInfo(
    string DatabasePath,
    string? HvscPath,
    string MatchedMd5,
    IReadOnlyList<TimeSpan> Lengths)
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

        return string.Join("  ", Lengths.Select((length, index) => $"#{index + 1}: {SongLengthDatabase.FormatLength(length)}"));
    }
}

public static class SongLengthDatabase
{
    public static SongLengthInfo? FindForSid(string sidFilePath, SidTuneInfo tuneInfo, string? hvscRootFolder)
    {
        string? databasePath = HvscDatabaseLocator.FindSonglengthsDatabase(sidFilePath, hvscRootFolder);
        if (databasePath is null)
            return null;

        string fullFileMd5 = ComputeFullFileMd5(sidFilePath);
        List<string> md5Candidates = new()
        {
            fullFileMd5
        };

        if (IsMd5(tuneInfo.Md5) && !md5Candidates.Contains(tuneInfo.Md5, StringComparer.OrdinalIgnoreCase))
            md5Candidates.Add(tuneInfo.Md5.ToLowerInvariant());

        LookupResult? result = TryLookup(databasePath, md5Candidates);
        if (result is null)
            return null;

        return new SongLengthInfo(
            databasePath,
            result.HvscPath,
            result.Md5,
            result.Lengths);
    }

    public static string FormatLength(TimeSpan length)
    {
        int totalMinutes = (int)length.TotalMinutes;
        if (length.Milliseconds == 0)
            return $"{totalMinutes}:{length.Seconds:00}";

        string fractional = length.Milliseconds.ToString("000", CultureInfo.InvariantCulture).TrimEnd('0');
        return $"{totalMinutes}:{length.Seconds:00}.{fractional}";
    }

    private sealed record LookupResult(string Md5, string? HvscPath, IReadOnlyList<TimeSpan> Lengths);

    private static LookupResult? TryLookup(string databasePath, IReadOnlyList<string> md5Candidates)
    {
        HashSet<string> wanted = new(md5Candidates, StringComparer.OrdinalIgnoreCase);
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

            string md5 = line[..separator].Trim();
            if (!wanted.Contains(md5))
                continue;

            string values = line[(separator + 1)..].Trim();
            IReadOnlyList<TimeSpan> lengths = ParseLengthList(values);
            return new LookupResult(md5, lastHvscPath, lengths);
        }

        return null;
    }

    private static IReadOnlyList<TimeSpan> ParseLengthList(string values)
    {
        List<TimeSpan> result = new();

        foreach (string rawToken in values.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            string token = rawToken;
            int attributeStart = token.IndexOf('(');
            if (attributeStart >= 0)
                token = token[..attributeStart];

            if (TryParseLength(token, out TimeSpan length))
                result.Add(length);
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
    internal static bool IsMd5(string value) =>
        value.Length == 32 && value.All(c => char.IsDigit(c) || c is >= 'a' and <= 'f' || c is >= 'A' and <= 'F');
}
