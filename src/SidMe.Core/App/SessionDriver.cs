using System.Collections.Concurrent;
using SidMe.Media;
using SidMe.Model;

namespace SidMe.App;

/// <summary>
/// Runs a session's commands and watches its playback, turning both into the one
/// status line: what a user interface needs between its keys or buttons and the
/// <see cref="PlayerSession"/>. It draws nothing and has no thread of its own.
/// </summary>
internal sealed class SessionDriver(PlayerSession session, StatusLine status) : IDisposable
{
    private readonly CacheRenderWatcher _renders = new();

    /// <summary>
    /// A command has just set the status and no watch has run since. The very next
    /// watch can bring an advance, and it used to replace the command's error
    /// before anyone could read it.
    /// </summary>
    private bool _commandResultFresh;

    public PlayerSession Session => session;
    public StatusLine Status => status;

    /// <summary>
    /// Takes the state of the cache as the baseline, and builds the HVSC indexes in
    /// the background: the first load from a collection otherwise does it itself,
    /// before its song length and STIL text show.
    /// </summary>
    public void Start()
    {
        _renders.Reset(session.Player.CacheInfo);
        Hvsc.HvscDatabaseIndex.PrewarmInBackground(session.Config.HvscRootFolder);
    }

    // ---- the media keys ----------------------------------------------------

    private readonly ConcurrentQueue<MediaCommand> _pressed = new();
    private readonly Queue<int> _steps = new();
    private long _stepGeneration;
    private ISystemMedia? _media;
    private NowPlaying _shown = NowPlaying.Nothing;

    /// <summary>
    /// Joins the system's media controls. Their commands wait for the next
    /// <see cref="WatchPlayback"/>, which runs them where all others run.
    /// </summary>
    public void UseMediaKeys(Func<Action<MediaCommand>, ISystemMedia?> open) => _media ??= open(_pressed.Enqueue);

    public void Dispose()
    {
        _media?.Dispose();
        _media = null;
    }

    /// <summary>
    /// For a dialog's wait, which keeps messages for later: runs what the media keys
    /// asked for, shows the system what plays, and returns what there is to say.
    /// </summary>
    public string? RunMedia(out Exception? failure)
    {
        bool ran = RunMediaCommands();
        ShowMedia();
        failure = ran ? status.Error : null;
        return ran ? status.Message : null;
    }

    private bool RunMediaCommands()
    {
        // Never replay keys left over from a selection the user cancelled
        // or a song they have since replaced from the keyboard or window.
        if (_steps.Count > 0 && _stepGeneration != session.SelectionGeneration)
            _steps.Clear();

        bool ran = false;
        while (_pressed.TryDequeue(out MediaCommand command))
        {
            if (command is MediaCommand.Next or MediaCommand.Previous)
            {
                _steps.Enqueue(command == MediaCommand.Next ? 1 : -1);
                continue;
            }
            bool playing = session.PlaybackRequested;
            if (command == MediaCommand.Play && (playing || _steps.Count > 0))
                continue;
            // A pause or stop in the same burst must take effect right
            // away, without more queued steps starting a tune afterwards.
            _steps.Clear();
            // Stop still rewinds a paused tune and leaves cache playback.
            // A quiet device can also have a file waiting to start. Cancel
            // just that request, never toggle a paused tune back to play.
            bool rewind = command == MediaCommand.Stop && session.HasTune
                && (session.Player.CurrentTime != TimeSpan.Zero || session.Player.CacheInfo.PlayingFromCache);
            if (!playing && !rewind && command is MediaCommand.Pause or MediaCommand.Stop)
            {
                if (session.HasPendingPlayback)
                {
                    ran = true;
                    Run(session.Pause);
                }
                continue;
            }
            ran = true;
            Run(() => command switch
            {
                MediaCommand.Stop => session.Stop(),
                MediaCommand.Pause => session.Pause(),
                _ => session.TogglePlay(),
            }, needsTune: true);
        }

        // At most one batch per UI pass. Separate successful steps still
        // count, but repeats during a search only continue that same draw.
        if (!_steps.TryDequeue(out int delta))
            return ran;
        Run(() => session.StepFile(delta));
        _stepGeneration = session.SelectionGeneration;
        if (session.HasPendingFiles)
            while (_steps.TryPeek(out int repeat) && repeat == delta)
                _steps.Dequeue();
        return true;
    }

    private void ShowMedia()
    {
        if (_media is null)
            return;
        SidTuneInfo info = session.Player.CurrentInfo;
        NowPlaying now = !session.HasTune ? NowPlaying.Nothing : new NowPlaying(true, session.PlaybackRequested,
            Known(info.Title) ?? Path.GetFileNameWithoutExtension(session.CurrentFile) ?? "SidMe",
            Known(info.Author) ?? string.Empty, session.CurrentSongLength ?? TimeSpan.Zero);
        if (now != _shown)
            _media.Show(_shown = now);
        _media.At(session.Player.CurrentTime);

        // The interop layer makes "-" of an empty header field.
        static string? Known(string text) => string.IsNullOrWhiteSpace(text) || text == "-" ? null : text;
    }

    /// <summary>Runs one command and shows its result, or its failure, as the status.</summary>
    public void Run(Func<string?> command, bool needsTune = false)
    {
        long renderGeneration = session.RenderGeneration;
        try
        {
            status.Set(needsTune && !session.HasTune ? "Load a SID first." : command());
        }
        catch (Exception ex)
        {
            status.Fail(ex);
        }
        CommandDone(renderGeneration);
    }

    /// <summary>
    /// Only explicit transport actions update playback state in the session.
    /// A volume or library command can arrive after a natural end, before Poll.
    /// </summary>
    public void CommandDone(long renderGeneration)
    {
        _commandResultFresh = true;
        Rebaseline(renderGeneration);
    }

    /// <summary>
    /// Lets the session act on what playback did by itself: a song that reached its
    /// length, a cache that ran out, an engine that failed. True when the status changed.
    /// </summary>
    public bool WatchPlayback()
    {
        if (RunMediaCommands())
        {
            ShowMedia();
            return true;
        }
        bool changed = PollPlayback();
        ShowMedia();
        return changed;
    }

    private bool PollPlayback()
    {
        long renderGeneration = session.RenderGeneration;
        Exception? commandError = _commandResultFresh ? status.Error : null;
        _commandResultFresh = false;
        try
        {
            string? message = session.Poll();
            Rebaseline(renderGeneration);
            if (message is null)
                return false;

            if (commandError is null)
                status.Set(message);
            else
                status.Fail(new InvalidOperationException($"{commandError.Message} Meanwhile: {message}", commandError));
        }
        catch (Exception ex)
        {
            status.Fail(commandError is null ? ex : new InvalidOperationException($"{commandError.Message} Meanwhile: {ex.Message}", ex));
            Rebaseline(renderGeneration);
        }
        return true;
    }

    /// <summary>
    /// Writes a volume or subtune change once the controls have rested: one write
    /// per burst, and a change outlives a crash. True when it failed and says so.
    /// </summary>
    public bool SaveSettledSettings()
    {
        try
        {
            if (session.SaveSettledSettings() is not string warning)
                return false;
            status.Set($"Settings not saved: {warning}");
        }
        catch (Exception ex)
        {
            status.Fail(ex);
        }
        return true;
    }

    /// <summary>Reports a cache render or WAV export that has ended by itself. True when the status changed.</summary>
    public bool ReportFinishedRender(AudioCacheInfo cache)
    {
        string? message = ObserveRender(cache, out Exception? failure);
        if (failure is not null)
            status.Fail(failure);
        else if (message is not null)
            status.Set(message);
        else
            return false;
        return true;
    }

    /// <summary>As <see cref="ReportFinishedRender"/>, for a caller that keeps the message for later.</summary>
    public string? ObserveRender(AudioCacheInfo cache, out Exception? failure) => _renders.Observe(cache, out failure);

    /// <summary>
    /// A render that a command or an advance started, replaced or cancelled is not
    /// news, so take the state it left as the new baseline. Only then:
    /// re-baselining after every command swallowed a render that finished on its
    /// own while the info screen or a browser was open, failures and K's "WAV
    /// written" included.
    /// </summary>
    public void Rebaseline(long renderGeneration)
    {
        if (session.RenderGeneration == renderGeneration)
            return;

        try
        {
            _renders.Reset(session.RenderBaseline ?? session.Player.CacheInfo);
        }
        catch (Exception)
        {
            // The next poll reads it again; a failed read here must not replace
            // the result of a command that worked.
        }
    }
}
