using System.Globalization;

namespace SidFpNet10Player.Text;

/// <summary>The three ways the player writes a duration, in one place.</summary>
public static class TimeFormat
{
    /// <summary>mm:ss.t, the playback clock.</summary>
    public static string ClockTenths(TimeSpan time) => $"{(int)time.TotalMinutes:00}:{time.Seconds:00}.{time.Milliseconds / 100:0}";

    /// <summary>mm:ss, the PCM cache positions.</summary>
    public static string Clock(TimeSpan time) => $"{(int)time.TotalMinutes:00}:{time.Seconds:00}";

    /// <summary>
    /// m:ss with the fraction trimmed, the way HVSC's Songlengths.md5 writes them:
    /// 3:55.594, 0:03.5, 0:06.
    /// </summary>
    public static string SongLength(TimeSpan length)
    {
        int totalMinutes = (int)length.TotalMinutes;
        if (length.Milliseconds == 0)
            return $"{totalMinutes}:{length.Seconds:00}";

        string fractional = length.Milliseconds.ToString("000", CultureInfo.InvariantCulture).TrimEnd('0');
        return $"{totalMinutes}:{length.Seconds:00}.{fractional}";
    }
}
