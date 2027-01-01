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
    private long _watchedGeneration;

    /// <summary>
    /// A command has just set the status and no watch has run since. The very next
    /// watch can bring an advance, and it used to replace the command's error
    /// before anyone could read it.
    /// </summary>
    private Exception? _commandError;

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
        _watchedGeneration = session.RenderGeneration;
        Hvsc.HvscDatabaseIndex.PrewarmInBackground(session.Config.HvscRootFolder);
    }

    // ---- the media keys ----------------------------------------------------

    private readonly ConcurrentQueue<(long Id, MediaCommand Command)> _pressed = new();
    private readonly Queue<MediaCommand> _commands = new();
    private long _nextId, _ignoreThrough, _stepGeneration, _withdrawnThrough;
    private ISystemMedia? _media;
    private NowPlaying _shown = NowPlaying.Nothing;

    /// <summary>
    /// Joins the system's media controls. Their commands wait for the next
    /// <see cref="WatchPlayback"/>, which runs them where all others run.
    /// </summary>
    public void UseMediaKeys(Func<Action<MediaCommand>, ISystemMedia?> open) =>
        _media ??= open(command => _pressed.Enqueue((Interlocked.Increment(ref _nextId), command)));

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
        if (_commands.Count > 0 && _stepGeneration != session.SelectionGeneration)
            _commands.Clear();

        while (_pressed.TryDequeue(out var input))
        {
            if (input.Id <= _ignoreThrough)
                continue;
            // A change of order, collection or auto-advance withdrew a selection.
            // Apply the same Play/Toggle rules it had when the key arrived.
            // A preceding step or explicit Stop changes that context.
            if (input.Id <= _withdrawnThrough && _commands.Count == 0)
            {
                if (input.Command == MediaCommand.Play)
                    continue;
                if (input.Command == MediaCommand.Toggle)
                    input.Command = MediaCommand.Pause;
            }
            // Explicit pause/stop pre-empts older steps immediately. Keep
            // a preceding Stop's rewind even if a Pause follows it.
            if (input.Command is MediaCommand.Pause or MediaCommand.Stop)
            {
                bool stop = input.Command == MediaCommand.Stop || _commands.Contains(MediaCommand.Stop);
                _commands.Clear();
                _commands.Enqueue(stop ? MediaCommand.Stop : MediaCommand.Pause);
            }
            else
                _commands.Enqueue(input.Command);
        }

        // Keep relative commands in order, even across a UI pass boundary.
        // A step can examine a whole batch of files; allow just one per pass.
        bool ran = false, stepped = false;
        while (_commands.TryPeek(out MediaCommand command))
        {
            bool step = command is MediaCommand.Next or MediaCommand.Previous;
            if (step && stepped)
                break;
            _commands.Dequeue();
            if (step)
            {
                int delta = command == MediaCommand.Next ? 1 : -1;
                RunKey(() => session.StepFile(delta));
                ran = stepped = true;
                // Repeats while searching only continue the same draw.
                if (session.HasPendingFiles)
                    while (_commands.TryPeek(out var repeat) && repeat == command)
                        _commands.Dequeue();
                continue;
            }
            bool playing = session.PlaybackRequested;
            // A pending selection already intends to play. Don't restart
            // the previous tune and cancel it just because the device is quiet.
            if (command == MediaCommand.Play && (playing || session.HasPendingFiles))
                continue;
            if (command == MediaCommand.Toggle && session.HasPendingFiles)
                command = MediaCommand.Pause;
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
                    RunKey(session.Pause);
                }
                continue;
            }
            ran = true;
            RunKey(() => command switch
            {
                MediaCommand.Stop => session.Stop(),
                MediaCommand.Pause => session.Pause(),
                _ => session.TogglePlay(),
            }, needsTune: true);
        }

        _stepGeneration = session.SelectionGeneration;
        return ran;

        // A media key must never invalidate a later callback in this burst.
        void RunKey(Func<string?> action, bool needsTune = false) =>
            Execute(new CommandStart(session.RenderGeneration, session.SelectionGeneration, 0), action, needsTune);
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
    public void Run(Func<string?> command, bool needsTune = false) => Execute(BeginCommand(), command, needsTune);

    internal readonly record struct CommandStart(long Render, long Selection, long LastPress, bool Selecting = false);

    public CommandStart BeginCommand() =>
        new(session.RenderGeneration, session.SelectionGeneration, Volatile.Read(ref _nextId), session.HasPendingFiles);

    private void Execute(CommandStart start, Func<string?> command, bool needsTune)
    {
        try
        {
            status.Set(needsTune && !session.HasTune ? "Load a SID first." : command());
        }
        catch (Exception ex)
        {
            status.Fail(ex);
        }
        CommandDone(start);
    }

    /// <summary>
    /// Only explicit transport actions update playback state in the session.
    /// A volume or library command can arrive after a natural end, before Poll.
    /// </summary>
    public void CommandDone(CommandStart start)
    {
        // Only discard keys already waiting when the local action began.
        // A key received during a slow load belongs to the new selection.
        if (start.Selection != session.SelectionGeneration)
            _ignoreThrough = Math.Max(_ignoreThrough, start.LastPress);
        else if (start.Selecting && !session.HasPendingFiles)
            _withdrawnThrough = Math.Max(_withdrawnThrough, start.LastPress);
        _commandError = status.Error;
        // The command is already in the log. Preserve the final WAV result
        // without hiding a command failure or repeating an explicit cancel.
        string? outcome = ObservePrevious(null, out Exception? failure);
        if (status.Error is { } error && (failure?.Message ?? outcome) is string result)
            status.Fail(new InvalidOperationException($"{error.Message} Meanwhile: {result}", error));
        else if (failure is not null)
            status.Fail(failure);
        else if (outcome is not null)
            status.Set(outcome);
        Rebaseline(start.Render);
    }

    // A command or a later batch may have examined several files, lost
    // the old tune and started another render before we get control back.
    private string? ObservePrevious(AudioCacheInfo? previous, out Exception? failure)
    {
        failure = null;
        if (!_renders.WatchingExport)
            return null;
        var replaced = session.ReplacedRender(_watchedGeneration);
        if (previous is not { Rendering: false })
        {
            if (replaced is not { Cache.Rendering: false } old)
                return null;
            // Explicit cancellations are already in the command text.
            if (old.Cache.LastResult > 0)
                return old.Cancellation;
            previous = old.Cache;
        }
        return ObserveRender(previous, out failure);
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

    // The main display and a dialog's deferred messages consume the same
    // result. A resize can replace the cache even when no song changes.
    public string? PollSession()
    {
        long renderGeneration = session.RenderGeneration;
        try
        {
            string? message;
            AudioCacheInfo? previous;
            try
            {
                message = session.Poll(out previous);
            }
            catch (Exception ex)
            {
                // A drop can run out of candidates in a later batch.
                string? note = ObservePrevious(null, out Exception? exportError);
                if ((exportError?.Message ?? note) is string result)
                    throw new InvalidOperationException($"{ex.Message} Meanwhile: {result}", ex);
                throw;
            }
            string? outcome = ObservePrevious(previous, out Exception? failure);
            if (failure is not null)
            {
                string text = $"WAV export failed: {failure.Message}";
                throw new InvalidOperationException(message is null ? text : $"{text} Meanwhile: {message}", failure);
            }
            return message is null ? outcome : outcome is null ? message : $"{outcome} {message}";
        }
        finally
        {
            Rebaseline(renderGeneration);
        }
    }

    private bool PollPlayback()
    {
        // A render can already have reported its own failure since the
        // command. Only carry an actual command error into the next poll.
        Exception? commandError = ReferenceEquals(_commandError, status.Error) ? _commandError : null;
        _commandError = null;
        try
        {
            string? message = PollSession();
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
    private void Rebaseline(long renderGeneration)
    {
        // A nested dialog command may already have observed this generation.
        if (session.RenderGeneration == renderGeneration || session.RenderGeneration == _watchedGeneration)
            return;

        try
        {
            _renders.Reset(session.RenderBaseline ?? session.Player.CacheInfo);
            _watchedGeneration = session.RenderGeneration;
        }
        catch (Exception)
        {
            // The next poll reads it again; a failed read here must not replace
            // the result of a command that worked.
        }
    }
}
