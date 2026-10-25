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
        HashSet<string> wanted = new(StringComparer.OrdinalIgnoreCase);
        if (TryComputeFullFileMd5(sidFilePath) is string fileMd5)
            wanted.Add(fileMd5);
        if (IsMd5(tuneInfo.Md5))
            wanted.Add(tuneInfo.Md5);
        if (wanted.Count == 0)
            return null;

        if (HvscDatabaseIndex.FindSongLengthLine(databasePath, wanted) is not { } hit)
            return null;

        int separator = hit.Line.IndexOf('=');
        return new SongLengthInfo(databasePath, hit.HvscPath, hit.Line[..separator].Trim(), ParseLengthList(hit.Line[(separator + 1)..].Trim()));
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

    /// <summary>
    /// The whole-file MD5, or null when the tune cannot be hashed: a moved or
    /// locked file, or an MD5 the platform refuses (FIPS mode). The tune's own key
    /// from libsidplayfp still matches then. A failure here used to be reported as
    /// the database being unreadable, or, for the FIPS case, broke every load.
    /// </summary>
    private static string? TryComputeFullFileMd5(string path)
    {
        try
        {
            byte[] hash = MD5.HashData(File.ReadAllBytes(path));
            return Convert.ToHexString(hash).ToLowerInvariant();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or CryptographicException or PlatformNotSupportedException)
        {
            return null;
        }
    }

    /// <summary>True for a 32-character hex string, the shape of an HVSC song-length key.</summary>
    internal static bool IsMd5(string value) => value.Length == 32 && value.All(char.IsAsciiHexDigit);
}
