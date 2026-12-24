namespace SidMe.Media;

/// <summary>What a media key, a headset button or the system's media panel asks for.</summary>
internal enum MediaCommand { Play, Pause, Toggle, Stop, Next, Previous }

/// <summary>What the system's media panel shows.</summary>
internal readonly record struct NowPlaying(bool HasTune, bool Playing, string Title, string Artist, TimeSpan Length)
{
    public static NowPlaying Nothing => new(false, false, string.Empty, string.Empty, TimeSpan.Zero);
}

/// <summary>
/// The operating system's media controls. Commands may arrive on any thread, so
/// they go to the callback given on creation, which only queues them.
/// </summary>
internal interface ISystemMedia : IDisposable
{
    void Show(NowPlaying now);

    /// <summary>Called often with the clock of the song, so it must cost nothing.</summary>
    void At(TimeSpan position);
}

internal static class SystemMedia
{
    /// <summary>
    /// Joins the system's media controls: Windows' media transport controls, MPRIS
    /// on Linux. Null on macOS, whose equivalent is not implemented. The connection
    /// is made in the background, and one that cannot be made is silent: the player
    /// does everything else without it.
    /// </summary>
    public static ISystemMedia? Open(Action<MediaCommand> command) =>
        OperatingSystem.IsWindowsVersionAtLeast(10, 0, 10240) ? new WindowsMedia(command)
        : OperatingSystem.IsLinux() ? new LinuxMedia(command)
        : null;
}
