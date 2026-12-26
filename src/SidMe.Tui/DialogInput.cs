namespace SidMe.Tui;

/// <summary>
/// What a full-screen dialog needs from the player while it waits for a key. Every
/// dialog used to block in Console.ReadKey: auto-advance, render reports and the
/// screen's self-heal waited until it closed, and a song that ended while the
/// browser was open played on past its length.
/// </summary>
internal interface IDialogHost
{
    /// <summary>
    /// What the main loop does between keys: watch playback (auto-advance
    /// included), observe renders, write a settled volume. It never opens a dialog,
    /// and keeps what it would report for when the dialog closes.
    /// </summary>
    void Idle();

    /// <summary>
    /// Runs a command of the session for an open dialog, as the main screen runs its
    /// own, and returns what it said, a failure included.
    /// </summary>
    string? Run(Func<string?> command);

    /// <summary>One line on what is playing, for the dialog's bottom row.</summary>
    string NowPlaying { get; }
}

/// <summary>Key input for the dialogs, with the player kept running in between.</summary>
internal static class DialogInput
{
    private static readonly TimeSpan IdlePoll = TimeSpan.FromMilliseconds(40);

    /// <summary>How often a dialog waiting for a key redraws: a resize or the now-playing line.</summary>
    private static readonly TimeSpan Redraw = TimeSpan.FromMilliseconds(250);

    /// <summary>As on the main screen: no row goes longer than this without being rewritten.</summary>
    private static readonly TimeSpan FullRepaint = TimeSpan.FromSeconds(2);

    /// <summary>
    /// Every dialog leaves the bottom row free from this height on; the config
    /// screen's notes reach it below that.
    /// </summary>
    private const int MinHeightForNowPlaying = 15;

    private static DateTime _rowsForgottenUtc = DateTime.MinValue;

    /// <summary>
    /// The next key, or null when <see cref="Redraw"/> passed without one, for the
    /// dialog to redraw; unchanged rows cost nothing. Without a host it blocks, as
    /// every dialog used to.
    /// </summary>
    public static ConsoleKeyInfo? ReadKey(IDialogHost? host)
    {
        if (host is null)
            return Console.ReadKey(intercept: true);

        PaintNowPlaying(host);
        DateTime until = DateTime.UtcNow + Redraw;
        while (!Console.KeyAvailable)
        {
            host.Idle();
            if (DateTime.UtcNow >= until)
            {
                if (DateTime.UtcNow - _rowsForgottenUtc >= FullRepaint)
                {
                    Screen.ForgetRows();
                    _rowsForgottenUtc = DateTime.UtcNow;
                }
                return null;
            }
            Thread.Sleep(IdlePoll);
        }

        return Console.ReadKey(intercept: true);
    }

    private static void PaintNowPlaying(IDialogHost host)
    {
        int height = Console.WindowHeight;
        if (height < MinHeightForNowPlaying)
            return;

        string line;
        try
        {
            line = host.NowPlaying;
        }
        catch (Exception)
        {
            // A failing native read is the main screen's to report.
            return;
        }

        Screen.WriteAt(height - 1, line, ConsoleTheme.Dim);
    }
}
