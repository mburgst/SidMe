using SidFpNet10Player.Model;
using SidFpNet10Player.Tui;

namespace SidFpNet10Player.App;

/// <summary>The main loop: paint, poll, read a key, run its command.</summary>
internal sealed class PlayerApp
{
    private static readonly TimeSpan IdlePoll = TimeSpan.FromMilliseconds(40);

    /// <param name="Keys">Every key that runs this command.</param>
    /// <param name="NeedsTune">Says "Load a SID first." instead of running when nothing is loaded.</param>
    /// <param name="Modal">Opens another full-screen view, so the main screen is cleared and repainted after.</param>
    /// <param name="Run">Returns the status text, null for none.</param>
    private sealed record Command(ConsoleKey[] Keys, bool NeedsTune, bool Modal, Func<ConsoleKey, string?> Run);

    private readonly PlayerSession _session;
    private readonly StatusLine _status = new();
    private readonly MainScreen _screen = new();
    private readonly CacheRenderWatcher _renders = new();
    private readonly Dictionary<ConsoleKey, Command> _commands = new();
    private bool _quit;

    /// <summary>
    /// A command has just set the status and no playback watch has run since. An
    /// advance that a dialog deferred comes in the very next pass, about 40 ms
    /// later, and it used to replace the command's error before anyone could read
    /// it: a file from B that would not load, say.
    /// </summary>
    private bool _commandResultFresh;

    public PlayerApp(PlayerSession session, string? firstStatus, Exception? firstError)
    {
        _session = session;
        if (firstError is not null)
            _status.Fail(firstError);
        else
            _status.Set(firstStatus);

        Command[] commands =
        [
            new([ConsoleKey.B, ConsoleKey.O], NeedsTune: false, Modal: true, _ =>
            {
                string? selected = FileBrowser.BrowseForSid(_session.SidBrowserStart);
                return selected is null ? null : _session.LoadTune(selected);
            }),
            new([ConsoleKey.C], NeedsTune: false, Modal: true, _ =>
                _session.ApplySettings(ConfigScreen.Show(_session.Player.Settings))),
            new([ConsoleKey.Spacebar], NeedsTune: true, Modal: false, _ => _session.TogglePlay()),
            new([ConsoleKey.S], NeedsTune: true, Modal: false, _ => _session.Stop()),
            new([ConsoleKey.N], NeedsTune: true, Modal: false, _ => _session.StepSubtune(+1)),
            new([ConsoleKey.P], NeedsTune: true, Modal: false, _ => _session.StepSubtune(-1)),
            // Not NeedsTune: after a file in the folder failed to load, the next
            // one must still be reachable without the browser.
            new([ConsoleKey.PageDown], NeedsTune: false, Modal: false, _ => _session.StepFile(+1)),
            new([ConsoleKey.PageUp], NeedsTune: false, Modal: false, _ => _session.StepFile(-1)),
            new([ConsoleKey.A], NeedsTune: false, Modal: false, _ => _session.ToggleAutoAdvance()),
            new([ConsoleKey.Add, ConsoleKey.OemPlus], NeedsTune: false, Modal: false, _ => _session.AdjustVolume(+1)),
            new([ConsoleKey.Subtract, ConsoleKey.OemMinus], NeedsTune: false, Modal: false, _ => _session.AdjustVolume(-1)),
            new([ConsoleKey.K], NeedsTune: true, Modal: false, _ => _session.ExportWav()),
            new([ConsoleKey.M], NeedsTune: true, Modal: false, _ => _session.ToggleCacheSource()),
            new([ConsoleKey.X], NeedsTune: false, Modal: false, _ => _session.CancelRender()),
            new([ConsoleKey.LeftArrow, ConsoleKey.RightArrow], NeedsTune: true, Modal: false, key =>
                _session.Seek(key == ConsoleKey.RightArrow ? +1 : -1)),
            new([ConsoleKey.I], NeedsTune: true, Modal: true, _ =>
            {
                TextDialog.Show("HVSC songlength / STIL information", _session.Hvsc.DescribeFor(_session.Player.CurrentInfo));
                return "Returned from HVSC info.";
            }),
            new([ConsoleKey.H], NeedsTune: false, Modal: true, _ =>
                _session.SetHvscRoot(FileBrowser.BrowseForDirectory(_session.HvscBrowserStart, "HVSC root folder selector", allowClear: true))),
            new([ConsoleKey.R], NeedsTune: false, Modal: false, _ => _session.ReprobeRoms()),
            new([ConsoleKey.Q, ConsoleKey.Escape], NeedsTune: false, Modal: false, _ =>
            {
                _quit = true;
                return null;
            }),
        ];

        foreach (Command command in commands)
        {
            foreach (ConsoleKey key in command.Keys)
                _commands.Add(key, command);
        }
    }

    public void Run()
    {
        ResizeTracker resize = ResizeTracker.Start();
        _renders.Reset(_session.Player.CacheInfo);

        while (!_quit)
        {
            // The key handler has always been guarded. The paint and poll half was
            // not, so a native failure surfacing as -200, or an IOException from a
            // console resize, left the app through the fatal startup handler, which
            // is both wrong at that point and unrecoverable.
            try
            {
                if (resize.Changed())
                    _screen.Invalidate(clear: true);

                if (_screen.NeedsPaint)
                    _screen.Paint(_session, _status);
                else if (_screen.Tick(_session) is AudioCacheInfo cache)
                    ReportFinishedRender(cache);
            }
            catch (Exception ex)
            {
                _status.Fail(ex);
                _screen.Invalidate(clear: false);
            }

            WatchPlayback();

            if (!Console.KeyAvailable)
            {
                Thread.Sleep(IdlePoll);
                continue;
            }

            Dispatch(Console.ReadKey(intercept: true).Key);
        }
    }

    private void Dispatch(ConsoleKey key)
    {
        // A key with no command changes nothing, not even the status. Clearing it
        // for any key left the screen showing a message the state said was gone,
        // and the next unrelated repaint then erased it, render errors included.
        if (!_commands.TryGetValue(key, out Command? command))
            return;

        long renderGeneration = _session.RenderGeneration;
        try
        {
            if (command.NeedsTune && !_session.HasTune)
            {
                _status.Set("Load a SID first.");
            }
            else
            {
                if (command.Modal)
                    _screen.Invalidate(clear: true);
                _status.Clear();
                _status.Set(command.Run(key));
            }
        }
        catch (Exception ex)
        {
            _status.Fail(ex);
        }

        _commandResultFresh = true;
        Rebaseline(renderGeneration);

        // Whatever the command did to playback was asked for, so it must not be
        // reported as a stop that happened by itself. A dialog that changed
        // nothing (I, H, a cancelled browser or config screen) is skipped: the
        // loop does not poll while one is open, and resyncing after it swallowed
        // a song that ended or failed meanwhile, auto-advance included.
        try
        {
            if (!command.Modal || _session.RenderGeneration != renderGeneration)
                _session.SyncPlaybackState();
        }
        catch (Exception)
        {
            // Read again on the next poll.
        }

        _screen.Invalidate(clear: false);
    }

    /// <summary>
    /// Lets the session act on what playback did by itself: a song that reached
    /// its length, a cache that ran out, an engine that failed.
    /// </summary>
    private void WatchPlayback()
    {
        long renderGeneration = _session.RenderGeneration;
        string? message;
        Exception? commandError = _commandResultFresh ? _status.Error : null;
        _commandResultFresh = false;
        try
        {
            message = _session.Poll();
        }
        catch (Exception ex)
        {
            _status.Fail(commandError is null ? ex : new InvalidOperationException($"{commandError.Message} Meanwhile: {ex.Message}", ex));
            _screen.Invalidate(clear: false);
            Rebaseline(renderGeneration);
            return;
        }

        Rebaseline(renderGeneration);
        if (message is null)
            return;

        if (commandError is not null)
            _status.Fail(new InvalidOperationException($"{commandError.Message} Meanwhile: {message}", commandError));
        else
            _status.Set(message);
        _screen.Invalidate(clear: false);
    }

    /// <summary>
    /// A render that a command or an advance started, replaced or cancelled is not
    /// news, so take the state it left as the new baseline. Only then:
    /// re-baselining after every command swallowed a render that finished on its
    /// own while the info screen or a browser was open, failures and K's "WAV
    /// written" included.
    /// </summary>
    private void Rebaseline(long renderGeneration)
    {
        if (_session.RenderGeneration == renderGeneration)
            return;

        try
        {
            _renders.Reset(_session.RenderBaseline ?? _session.Player.CacheInfo);
        }
        catch (Exception)
        {
            // The next poll reads it again; a failed read here must not replace
            // the result of a command that worked.
        }
    }

    private void ReportFinishedRender(AudioCacheInfo cache)
    {
        string? message = _renders.Observe(cache, out Exception? failure);
        if (failure is not null)
            _status.Fail(failure);
        else if (message is not null)
            _status.Set(message);
        else
            return;

        _screen.Invalidate(clear: false);
    }
}
