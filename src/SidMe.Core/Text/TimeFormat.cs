using System.Globalization;

namespace SidMe.Text;

/// <summary>The ways the player writes a duration, in one place.</summary>
public static class TimeFormat
{
    /// <summary>mm:ss.t, the playback clock.</summary>
    public static string ClockTenths(TimeSpan time) => $"{(int)time.TotalMinutes:00}:{time.Seconds:00}.{time.Milliseconds / 100:0}";

    // Match the precision of the main clock in status lines, including a
    // position of zero on a short sound effect.
    internal static string Position(TimeSpan time, TimeSpan? length, bool wholeSeconds = false) =>
        length is TimeSpan end && end > TimeSpan.Zero && end < TimeSpan.FromSeconds(1)
            ? $"{Clock(time)}.{time.Milliseconds:000}"
            : wholeSeconds ? Clock(time) : ClockTenths(time);

    internal static string Duration(TimeSpan time) => Position(time, time);

    /// <summary>mm:ss, the PCM cache positions.</summary>
    public static string Clock(TimeSpan time) => $"{(int)time.TotalMinutes:00}:{time.Seconds:00}";

    /// <summary>m:ss, a song's length in a list.</summary>
    public static string Length(TimeSpan length) => $"{(int)length.TotalMinutes}:{length.Seconds:00}";

    /// <summary>
    /// m:ss with the fraction trimmed, the way HVSC's Songlengths.md5 writes them:
    /// 3:55.594, 0:03.5, 0:06.
    /// </summary>
    public static string SongLength(TimeSpan length)
    {
        if (length.Milliseconds == 0)
            return Length(length);

        string fractional = length.Milliseconds.ToString("000", CultureInfo.InvariantCulture).TrimEnd('0');
        return $"{Length(length)}.{fractional}";
    }
}
