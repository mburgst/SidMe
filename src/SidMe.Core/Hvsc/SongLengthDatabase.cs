using System.Buffers;
using System.Globalization;
using System.Security.Cryptography;
using SidMe.Model;
using SidMe.Text;

namespace SidMe.Hvsc;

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
    public static SongLengthInfo? Lookup(string databasePath, string sidFilePath, SidTuneInfo tuneInfo) =>
        Lookup(databasePath, sidFilePath, tuneInfo, null);

    internal static SongLengthInfo? Lookup(string databasePath, string sidFilePath, SidTuneInfo tuneInfo,
        ReadOnlyMemory<byte>? loadedData) => Lookup(databasePath, sidFilePath, tuneInfo, loadedData, out _);

    internal static SongLengthInfo? Lookup(string databasePath, string sidFilePath, SidTuneInfo tuneInfo,
        ReadOnlyMemory<byte>? loadedData, out string? fileKey, string? preferredPath = null,
        HvscDatabaseIndex.LookupBatch? batch = null)
    {
        HashSet<string> wanted = new(StringComparer.OrdinalIgnoreCase);
        fileKey = TryComputeFullFileMd5(sidFilePath, loadedData);
        if (fileKey is not null)
            wanted.Add(fileKey);
        if (IsMd5(tuneInfo.Md5))
            wanted.Add(tuneInfo.Md5);
        if (wanted.Count == 0)
            return null;

        if (HvscDatabaseIndex.FindSongLengthLine(databasePath, wanted, preferredPath, batch) is not { } hit)
            return null;

        int separator = hit.Line.IndexOf('=');
        return new SongLengthInfo(databasePath, hit.HvscPath, hit.Line[..separator].Trim(), ParseLengthList(hit.Line[(separator + 1)..].Trim()));
    }

    internal static IReadOnlyList<TimeSpan?> ParseLengthList(string values)
    {
        List<TimeSpan?> result = new();

        foreach (string rawToken in values.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries))
        {
            string token = rawToken;
            int attributeStart = token.IndexOf('(');
            if (attributeStart >= 0)
                token = token[..attributeStart];

            // Keep a slot even for a token that does not parse. Skipping it shifted
            // every later subtune onto its neighbour's length.
            result.Add(TryParseLength(token, out TimeSpan length) && length > TimeSpan.Zero ? length : null);
        }

        return result;
    }

    /// <summary>
    /// A downloaded Songlengths.md5 uses m:ss with optional milliseconds.
    /// Existing local databases remain readable even when individual slots
    /// are missing or carry an old-style attribute.
    /// </summary>
    internal static bool ValidLengths(ReadOnlySpan<char> values)
    {
        bool any = false;
        foreach (Range range in values.SplitAny(" \t"))
        {
            ReadOnlySpan<char> token = values[range];
            if (token.IsEmpty)
                continue;
            int colon = token.IndexOf(':');
            if (colon < 1 || token.Length < colon + 3 || (token.Length > colon + 3 && token[colon + 3] != '.')
                || !TryParseLength(token, out TimeSpan length) || length == TimeSpan.Zero)
                return false;
            any = true;
        }
        return any;
    }

    private static bool TryParseLength(ReadOnlySpan<char> text, out TimeSpan length)
    {
        length = TimeSpan.Zero;
        int colon = text.IndexOf(':');
        if (colon < 1 || !int.TryParse(text[..colon], NumberStyles.None, CultureInfo.InvariantCulture, out int minutes))
            return false;

        ReadOnlySpan<char> tail = text[(colon + 1)..];
        int point = tail.IndexOf('.');
        if (!int.TryParse(point < 0 ? tail : tail[..point], NumberStyles.None, CultureInfo.InvariantCulture, out int seconds) || seconds >= 60)
            return false;

        int milliseconds = 0;
        if (point >= 0)
        {
            ReadOnlySpan<char> fraction = tail[(point + 1)..];
            if (fraction.Length is < 1 or > 3 || !int.TryParse(fraction, NumberStyles.None, CultureInfo.InvariantCulture, out milliseconds))
                return false;
            milliseconds *= fraction.Length switch { 1 => 100, 2 => 10, _ => 1 };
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
    internal static string? TryComputeFullFileMd5(string path, ReadOnlyMemory<byte>? loadedData)
    {
        try
        {
            if (loadedData is { } data)
                return Convert.ToHexStringLower(MD5.HashData(data.Span));

            // A folder relying on another collection may need every hash.
            // Read only the original bounded length, reusing one buffer per worker.
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete, 0);
            long length = stream.Length;
            if (length > SidPlayer.MaxSidFileBytes)
                return null;
            byte[] rented = ArrayPool<byte>.Shared.Rent((int)length);
            try
            {
                Span<byte> bytes = rented.AsSpan(0, (int)length);
                stream.ReadExactly(bytes);
                return Convert.ToHexStringLower(MD5.HashData(bytes));
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(rented);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or CryptographicException or PlatformNotSupportedException or InvalidDataException or ArgumentException)
        {
            return null;
        }
    }

    /// <summary>True for a 32-character hex string, the shape of an HVSC song-length key.</summary>
    internal static bool IsMd5(string value)
    {
        if (value.Length != 32)
            return false;
        // Every folder row goes through here. Iterate the string directly
        // so checking 32 characters needs no enumerator allocation.
        foreach (char digit in value)
            if (!char.IsAsciiHexDigit(digit))
                return false;
        return true;
    }
}
