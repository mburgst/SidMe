using System.Globalization;
using SidMe.App;
using SidMe.Config;
using SidMe.Media;
using SidMe.Model;

namespace SidMe.Tui;

/// <summary>The main loop: paint, poll, read a key, run its command.</summary>
internal sealed class PlayerApp : IDialogHost
{
    private static readonly TimeSpan IdlePoll = TimeSpan.FromMilliseconds(40);

    /// <summary>How often a dialog's wait looks for a render that has ended, as the main screen's cache row does.</summary>
    private static readonly TimeSpan RenderObserveInterval = TimeSpan.FromMilliseconds(500);

    private const string NoCollection = "No HVSC collection yet: D downloads it, H picks its folder.";

    /// <param name="Keys">Every key that runs this command.</param>
    /// <param name="NeedsTune">Says "Load a SID first." instead of running when nothing is loaded.</param>
    /// <param name="Modal">Opens another full-screen view, so the main screen is cleared and repainted after.</param>
    /// <param name="Run">Returns the status text, null for none.</param>
    /// <param name="Label">The keys as the help screen names them.</param>
    /// <param name="Help">What the command does, for the help screen.</param>
    /// <param name="Chars">
    /// Characters that run it whatever key types them: '?' is Oem2 on a US layout,
    /// Shift+ß on a German one and no ConsoleKey at all on a Unix terminal.
    /// </param>
    /// <param name="KeepsStatus">Leaves the status as it was unless something happened meanwhile: the help and the log.</param>
    private sealed record Command(
        ConsoleKey[] Keys,
        bool NeedsTune,
        bool Modal,
        Func<ConsoleKeyInfo, string?> Run,
        string Label,
        string Help,
        char[]? Chars = null,
        bool KeepsStatus = false);

    private readonly PlayerSession _session;
    private readonly StatusLine _status = new();
    private readonly MainScreen _screen = new();
    private readonly SessionDriver _driver;
    private readonly List<Command> _commandList = new();
    private readonly Dictionary<ConsoleKey, Command> _commands = new();
    private readonly Dictionary<char, Command> _charCommands = new();

    /// <summary>
    /// The question Q or Esc asked while a WAV export was running. The next key
    /// answers it, but only while the status line still shows it: a render or an
    /// advance that replaced it took the question away with it.
    /// </summary>
    private string? _quitQuestion;
    private bool _saveQuestion;
    private bool _quit;

    private readonly Meanwhile _meanwhile = new();
    private DateTime _rendersObservedUtc = DateTime.MinValue;

    /// <summary>How long a second Esc counts as the answer to the first.</summary>
    private static readonly TimeSpan EscapeAgain = TimeSpan.FromSeconds(3);
    private DateTime _escapedUtc;

    /// <summary>What to do once the window is up: the command line's tune or folder, or reopening the last tune.</summary>
    private StartRequest? _start;

    // A subtune number being typed on a tune with 10 or more: "1" might be subtune
    // 1 or the start of 14 or 140, so it waits a moment for the next digit.
    private static readonly TimeSpan SubtuneDigitWait = TimeSpan.FromMilliseconds(700);
    private string _subtuneDigits = string.Empty;
    private long _digitSong;
    private DateTime _subtuneDigitUtc;

    public PlayerApp(PlayerSession session, string? firstStatus, Exception? firstError, StartRequest? start = null)
    {
        _session = session;
        _driver = new SessionDriver(session, _status);
        _start = start;
        if (firstError is not null)
            _status.Fail(firstError);
        else
            _status.Set(firstStatus);

        Command[] commands =
        [
            new([ConsoleKey.B, ConsoleKey.O], NeedsTune: false, Modal: true, _ =>
            {
                string? selected = FileBrowser.BrowseForSid(_session.Views.Start(), _session.SidBrowserHighlight, this, _session);
                return selected is null ? null : _session.LoadTune(selected);
            }, "B/O", "browse and load a .sid file, starting on the one playing; / filters the folder"),
            new([ConsoleKey.G], NeedsTune: false, Modal: true, _ =>
            {
                if (_session.Views.Switch(!_session.Views.IsHvsc) is not string folder)
                    return NoCollection;
                string? selected = FileBrowser.BrowseForSid(folder, _session.SidBrowserHighlight, this, _session);
                return selected is null ? null : _session.LoadTune(selected);
            }, "G", "browse the other view, files or HVSC; G changes over in the browser too"),
            new([ConsoleKey.C], NeedsTune: false, Modal: true, _ =>
            {
                // While B is heard, B is what one goes on turning.
                SidPlaybackSettings inUse = _session.PlaybackSettings;
                SidPlaybackSettings start = _session.Compared is SidPlaybackSettings other && _session.Player.CompareInfo.HeardOther ? other : inUse;
                ConfigScreen.Choice? choice = ConfigScreen.Show(inUse, start, this);
                return choice is { Compare: true } ? _session.CompareWith(choice.Settings) : _session.ApplySettings(choice?.Settings);
            }, "C", "configure the emulation: engine, C64 and SID models, filter, sampling"),
            new([ConsoleKey.E], NeedsTune: true, Modal: false, _ => _session.ToggleCompare(), "E", "compare two settings (A/B): start, then change over at the same position; C sets B"),
            new([ConsoleKey.Y], NeedsTune: true, Modal: false, _ => _session.KeepCompared(), "Y", "keep the settings of B; X ends the comparison"),
            new([ConsoleKey.Spacebar], NeedsTune: true, Modal: false, _ => _session.TogglePlay(), "Space", "play / pause"),
            new([ConsoleKey.S], NeedsTune: false, Modal: false, _ => _session.Stop(), "S", "stop and rewind, or cancel a file selection"),
            new([ConsoleKey.N], NeedsTune: true, Modal: false, _ => _session.StepSubtune(+1), "N", "next subtune"),
            new([ConsoleKey.P], NeedsTune: true, Modal: false, _ => _session.StepSubtune(-1), "P", "previous subtune"),
            // Not NeedsTune: after a file in the folder failed to load, the next
            // one must still be reachable without the browser.
            new([ConsoleKey.PageDown], NeedsTune: false, Modal: false, _ => _session.StepFile(+1), "PgDn", "next .sid file in the folder"),
            new([ConsoleKey.PageUp], NeedsTune: false, Modal: false, _ => _session.StepFile(-1), "PgUp", "previous .sid file in the folder"),
            new([ConsoleKey.A], NeedsTune: false, Modal: false, _ => _session.ToggleAutoAdvance(), "A", "auto-advance at the song's length, on / off"),
            new([ConsoleKey.Z], NeedsTune: false, Modal: false, _ => _session.CyclePlayOrder(), "Z", "play order: folder, loop folder, shuffle folder, shuffle all of HVSC"),
            new([ConsoleKey.Add, ConsoleKey.OemPlus], NeedsTune: false, Modal: false, _ => _session.AdjustVolume(+1), "+", "volume up; kept with the settings"),
            new([ConsoleKey.Subtract, ConsoleKey.OemMinus], NeedsTune: false, Modal: false, _ => _session.AdjustVolume(-1), "-", "volume down"),
            new([ConsoleKey.K], NeedsTune: true, Modal: false, _ => _session.ExportWav(), "K", "write the song to a WAV"),
            new([ConsoleKey.M], NeedsTune: true, Modal: false, _ => _session.ToggleCacheSource(), "M", "play from the PCM cache or the live emulation, switching at the sample heard"),
            new([ConsoleKey.LeftArrow, ConsoleKey.RightArrow], NeedsTune: true, Modal: false, key =>
                _session.Seek(key.Key == ConsoleKey.RightArrow ? +1 : -1), "←/→", "seek 5 s back / forward in the PCM cache"),
            new([ConsoleKey.UpArrow, ConsoleKey.DownArrow], NeedsTune: true, Modal: false, key =>
                _session.Seek(TimeSpan.FromSeconds(key.Key == ConsoleKey.UpArrow ? 30 : -30)), "↑/↓", "seek 30 s forward / back in the PCM cache"),
            new([], NeedsTune: true, Modal: false, key => TypeSubtuneDigit(key.KeyChar),
                "0-9", "pick a subtune by number (up to three digits)",
                Chars: ['0', '1', '2', '3', '4', '5', '6', '7', '8', '9']),
            new([ConsoleKey.U], NeedsTune: true, Modal: true, _ =>
            {
                VoiceScreen.Show(_session, this);
                return _session.Voices.Describe();
            }, "U", "mute voices or play one alone"),
            new([ConsoleKey.X], NeedsTune: false, Modal: false, _ => _session.CancelRender(), "X", "cancel file selection, end A/B, or cancel HVSC download, WAV or PCM render"),
            new([ConsoleKey.I], NeedsTune: true, Modal: true, _ =>
            {
                TextDialog.Show("HVSC songlength / STIL information", _session.Hvsc.DescribeFor(_session.Player.CurrentInfo), this);
                return "Returned from HVSC info.";
            }, "I", "the tune's HVSC song lengths and STIL text"),
            new([ConsoleKey.W], NeedsTune: true, Modal: true, _ =>
            {
                TextDialog.Show("What the song's code does, measured", () => [.. _session.DataSheet().Select(row => $"{row.Key,-15} {row.Value}")], this);
                return "Returned from the data sheet.";
            }, "W", "data sheet for programmers: raster time, zero page, memory written, SID use"),
            new([ConsoleKey.H], NeedsTune: false, Modal: true, _ =>
                _session.SetHvscRoot(FileBrowser.BrowseForDirectory(_session.HvscBrowserStart, "HVSC root folder selector",
                    allowClear: true, highlight: _session.Config.HvscRootFolder, host: this)),
                "H", "pick the HVSC root folder"),
            new([ConsoleKey.D], NeedsTune: false, Modal: true, _ =>
            {
                if (!_session.NeedsHvscFolder)
                    return _session.UpdateHvsc();
                string? folder = FileBrowser.BrowseForDirectory(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
                    "Folder for the HVSC, about 80 MB to download and 500 MB on disk", host: this);
                return string.IsNullOrEmpty(folder) ? "HVSC not downloaded." : _session.UpdateHvsc(folder);
            }, "D", "download the HVSC, or update the collection to the current release"),
            new([ConsoleKey.F], NeedsTune: false, Modal: true, _ => FindInHvsc(), "F or /", "find a tune in HVSC by title, author, year or STIL", Chars: ['/']),
            new([ConsoleKey.V], NeedsTune: true, Modal: false, _ => _session.ToggleFavourite(), "V", "make the tune a favourite, or no longer"),
            new([ConsoleKey.T], NeedsTune: false, Modal: true, _ => PickFromLibrary(), "T", "favourites and the tunes played last"),
            new([ConsoleKey.R], NeedsTune: false, Modal: false, _ => _session.ReprobeRoms(), "R", "look for the KERNAL, BASIC and CHARGEN ROMs again"),
            new([ConsoleKey.L], NeedsTune: false, Modal: true, _ =>
            {
                TextDialog.Show("Messages", MessageLogLines(), this, startAtEnd: true);
                return null;
            }, "L", "the messages shown so far, newest last", KeepsStatus: true),
            new([ConsoleKey.F1], NeedsTune: false, Modal: true, _ =>
            {
                TextDialog.Show("Keys", HelpLines(), this);
                return null;
            }, "F1 or ?", "this help", Chars: ['?'], KeepsStatus: true),
            new([ConsoleKey.Q, ConsoleKey.Escape], NeedsTune: false, Modal: false, key =>
            {
                // A WAV export dies with the player. Only Y confirms: Esc also leaves
                // every dialog and is how a question is backed out of, and a held key
                // repeats, so "Q or Esc again" quit on a second Esc after closing the
                // info screen, on Esc meant as "no", and on a held Q. The decision
                // comes first and fits one 80-column status row; the file name, last,
                // is what a narrow window cuts.
                if (_session.ExportInProgress is string wav)
                {
                    _saveQuestion = false;
                    return _quitQuestion = $"Y quits and discards the WAV export; any other key carries on. {wav} is still being written.";
                }

                // Esc also closes the browser, and one too many ended the music.
                if (key.Key == ConsoleKey.Escape && DateTime.UtcNow - _escapedUtc > EscapeAgain)
                {
                    _escapedUtc = DateTime.UtcNow;
                    return "Esc again quits, or Q.";
                }

                return Quit();
            }, "Q/Esc", "quit, with Esc twice; while a WAV export is being written, Y confirms"),
        ];

        foreach (Command command in commands)
        {
            _commandList.Add(command);
            foreach (ConsoleKey key in command.Keys)
                _commands.Add(key, command);
            foreach (char c in command.Chars ?? [])
                _charCommands.Add(c, command);
        }
    }

    internal void UseMediaKeys(Func<Action<MediaCommand>, ISystemMedia?> open) => _driver.UseMediaKeys(open);

    public void Run()
    {
        ResizeTracker resize = ResizeTracker.Start();
        _driver.Start();
        UseMediaKeys(SystemMedia.Open);
        using SessionDriver driver = _driver;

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

            // After the first paint: a tune on WSL's /mnt reads its HVSC databases
            // for a second or more, and the window stayed blank meanwhile.
            if (_start is StartRequest start)
            {
                _start = null;
                RunStart(start);
                continue;
            }

            if (!InputReady(static () => Console.KeyAvailable))
            {
                Thread.Sleep(IdlePoll);
                continue;
            }

            ConsoleKeyInfo key = Console.ReadKey(intercept: true);
            if (_quitQuestion is not null || !TakeDrop(key))
                Dispatch(key);
        }
    }

    /// <summary>Between painting the status and reading the next key.</summary>
    internal bool InputReady(Func<bool> keyAvailable)
    {
        // X belongs to the selection named on screen. Poll might load
        // the next tune and give X a completely different meaning.
        if (_session.HasPendingFiles && keyAvailable())
            return true;
        if (_driver.WatchPlayback() | _driver.SaveSettledSettings())
            _screen.Invalidate(clear: false);
        ApplyTypedSubtune();
        return keyAvailable();
    }

    /// <summary>
    /// Files dropped on a terminal window arrive as their typed paths, all at once,
    /// and used to run as single keys: S stopped, Q quit. A key that can start a
    /// path and has more waiting right behind it is read on to its end. Returns
    /// whether the key was taken.
    /// </summary>
    private bool TakeDrop(ConsoleKeyInfo first)
    {
        bool windows = OperatingSystem.IsWindows();
        bool drive = windows && char.IsAsciiLetter(first.KeyChar);
        if (!(drive || first.KeyChar is '"' or '\\' || (!windows && first.KeyChar is '/' or '\'')) || !Console.KeyAvailable)
            return false;

        var typed = new System.Text.StringBuilder().Append(first.KeyChar);
        if (drive)
        {
            ConsoleKeyInfo second = Console.ReadKey(intercept: true);
            if (second.KeyChar != ':')
            {
                // Two keys in quick succession, or a held one.
                Dispatch(first);
                if (!_quit)
                    Dispatch(second);
                return true;
            }
            typed.Append(':');
        }

        // The terminal may deliver a long drop in pieces.
        for (int waited = 0; waited < 3;)
        {
            if (!Console.KeyAvailable)
            {
                waited++;
                Thread.Sleep(10);
                continue;
            }
            waited = 0;
            if (Console.ReadKey(intercept: true).KeyChar is var c and not '\0')
                typed.Append(c);
        }

        Drop(typed.ToString());
        return true;
    }

    /// <summary>Plays what was dropped, as the text the terminal typed for it.</summary>
    internal void Drop(string typed)
    {
        _subtuneDigits = string.Empty;
        _driver.Run(() =>
        {
            IReadOnlyList<string> paths = DroppedPaths.Parse(typed, OperatingSystem.IsWindows());
            if (paths.Count == 1 && !File.Exists(paths[0]) && !Directory.Exists(paths[0]))
                return $"There is no file {paths[0]}.";
            return paths.Count == 0 ? null : _session.PlayDropped(paths);
        });
        _screen.Invalidate(clear: false);
    }

    /// <summary>Whether the loop ends after this pass.</summary>
    internal bool Quitting => _quit;

    /// <summary>The status message on screen, null when it shows an error or nothing.</summary>
    internal string? StatusMessage => _status.Message;

    private string? Quit()
    {
        if (_session.SavePendingSettings() is string failure)
        {
            _saveQuestion = true;
            return _quitQuestion = _session.ConfigWritable
                ? $"Settings not saved. R retries, Y quits anyway, any other key stays. {failure}"
                : $"Settings not saved. Y quits anyway, any other key stays. {failure}";
        }
        _quit = true;
        return null;
    }

    /// <summary>
    /// Runs what the command line asked for, or reopens the last tune. Its result
    /// takes the place of the routine "Config loaded" status; a startup warning or
    /// error stays, with the result after it.
    /// </summary>
    internal void RunStart(StartRequest start)
    {
        Func<string?>? run = start switch
        {
            StartRequest.PlayFile file => () => _session.LoadTune(file.Path, file.Subtune),
            StartRequest.BrowseFolder folder => () =>
                FileBrowser.BrowseForSid(folder.Path, highlight: null, this, _session) is string picked ? _session.LoadTune(picked) : null,
            StartRequest.Resume when _session.ResumeFile is string last =>
                () => _session.Reopen(last, _session.Config.LastSubtune),
            _ => null,
        };
        if (run is null)
            return;

        string? earlier = _status.Message == Startup.LoadedMessage ? null : _status.Message;
        Exception? earlierError = _status.Error;
        long renderGeneration = _session.RenderGeneration;
        _meanwhile.Clear();
        if (start is StartRequest.BrowseFolder)
            _screen.Invalidate(clear: true);

        try
        {
            string? result = run();
            (string? meanwhile, Exception? failure) = _meanwhile.Take();
            if ((earlierError ?? failure) is Exception error)
                _status.Fail(new InvalidOperationException(Join(earlierError?.Message, result, meanwhile, earlier), error));
            else
                _status.Set(Join(result, meanwhile, earlier));
        }
        catch (Exception ex)
        {
            _status.Fail(new InvalidOperationException(Join(earlierError?.Message, ex.Message, earlier), ex));
        }

        _driver.CommandDone(renderGeneration);
        _screen.Invalidate(clear: false);
    }

    /// <summary>For the checks: a key with no character, as the arrows and letters arrive.</summary>
    internal void Dispatch(ConsoleKey key) => Dispatch(new ConsoleKeyInfo('\0', key, shift: false, alt: false, control: false));

    /// <summary>
    /// The command a key runs, if any. A character binding first, for the keys whose
    /// ConsoleKey depends on the layout ('?'); then the key itself. Only symbols are
    /// bound by character, so no letter or digit can shadow a key binding.
    /// </summary>
    private Command? Resolve(ConsoleKeyInfo info) =>
        info.KeyChar != '\0' && _charCommands.TryGetValue(info.KeyChar, out Command? byChar) ? byChar
        : _commands.TryGetValue(info.Key, out Command? byKey) ? byKey
        : null;

    internal void Dispatch(ConsoleKeyInfo info)
    {
        if (_quitQuestion is string question)
        {
            _quitQuestion = null;
            if (_status.Message == question && AnswerQuitQuestion(info.Key, question))
                return;
        }

        // A key with no command changes nothing, not even the status. Clearing it
        // for any key left the screen showing a message the state said was gone,
        // and the next unrelated repaint then erased it, render errors included.
        if (Resolve(info) is not Command command)
            return;

        // Any other command abandons a subtune number half typed.
        if (!char.IsAsciiDigit(info.KeyChar))
            _subtuneDigits = string.Empty;

        long renderGeneration = _session.RenderGeneration;
        _meanwhile.Clear();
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
                if (!command.KeepsStatus)
                    _status.Clear();
                ShowResult(command, command.Run(info));
            }
        }
        catch (Exception ex)
        {
            _status.Fail(WithMeanwhile(ex));
        }

        _driver.CommandDone(renderGeneration);
        _screen.Invalidate(clear: false);
    }

    /// <summary>
    /// F: the search over every tune HVSC lists. The list is built on first use,
    /// from one read of Songlengths.md5; over WSL's /mnt that takes seconds, so the
    /// screen says so first.
    /// </summary>
    private string? FindInHvsc()
    {
        if (_session.HvscSongLengthsPath is not string songLengths)
            return NoCollection;

        if (!Hvsc.HvscDatabaseIndex.PathListIsBuilt(songLengths))
        {
            Screen.Clear();
            Screen.WriteAt(0, "Indexing HVSC...", ConsoleColor.Cyan);
        }

        if (SearchScreen.Show("Find in HVSC", SearchScreen.ForCollection(_session),
                () => _session.HvscGeneration, this) is not { Path: string picked })
            return null;

        string file = _session.HvscFilePath(picked);
        return File.Exists(file)
            ? _session.LoadTune(file)
            : $"{picked} is listed in Songlengths.md5 but is not in this collection.";
    }

    /// <summary>T: a favourite picked plays on through the favourites, a recent tune through its folder.</summary>
    private string? PickFromLibrary()
    {
        if (SearchScreen.Show("Favourites and tunes played last", query => SearchScreen.Search(_session.Library, query),
                () => _session.Library.Version, this) is not FileBrowser.Entry picked)
            return null;
        return PlaySelection(_session, picked);
    }

    internal static string PlaySelection(PlayerSession session, FileBrowser.Entry picked) =>
        !File.Exists(picked.Path) ? $"There is no file {picked.Path}."
        : session.PlayFromList(picked.FromFavourites ? [.. session.Library.Favourites.Select(tune => tune.Path)] : [], picked.Path);

    /// <summary>
    /// A digit of a subtune number. With fewer than 10 subtunes it selects at once;
    /// otherwise wait up to the number of digits in the song count.
    /// </summary>
    private string? TypeSubtuneDigit(char digit)
    {
        if (_digitSong != _session.SongGeneration)
        {
            _subtuneDigits = string.Empty;
            _digitSong = _session.SongGeneration;
        }
        int width = _session.Player.CurrentInfo.Songs switch { < 10 => 1, < 100 => 2, _ => 3 };
        _subtuneDigits += digit;
        if (_subtuneDigits.Length >= width)
        {
            string number = _subtuneDigits;
            _subtuneDigits = string.Empty;
            return _session.SelectSubtune(int.Parse(number, CultureInfo.InvariantCulture));
        }

        _subtuneDigitUtc = DateTime.UtcNow;
        return $"Subtune {_subtuneDigits}_";
    }

    /// <summary>Applies a shorter number when the wait for another digit has passed.</summary>
    private void ApplyTypedSubtune()
    {
        if (_digitSong != _session.SongGeneration)
            _subtuneDigits = string.Empty;
        if (_subtuneDigits.Length == 0 || DateTime.UtcNow - _subtuneDigitUtc < SubtuneDigitWait)
            return;

        int number = int.Parse(_subtuneDigits, CultureInfo.InvariantCulture);
        _subtuneDigits = string.Empty;

        _driver.Run(() => _session.SelectSubtune(number));
        _screen.Invalidate(clear: false);
    }

    /// <summary>For the checks: expire the wait for the next digit.</summary>
    internal void ApplyTypedSubtuneForChecks()
    {
        _subtuneDigitUtc = DateTime.MinValue;
        ApplyTypedSubtune();
    }

    /// <summary>
    /// The status after a command: its result, then whatever happened while its
    /// dialog was open, an advance or a finished export. A dialog used to hold all
    /// of that back until it closed.
    /// </summary>
    private void ShowResult(Command command, string? result)
    {
        (string? meanwhile, Exception? failure) = _meanwhile.Take();
        if (failure is not null)
        {
            _status.Fail(new InvalidOperationException(Join(result, meanwhile), failure));
            return;
        }

        if (command.KeepsStatus && result is null)
        {
            if (meanwhile is not null)
                _status.Set(meanwhile);
            return;
        }

        _status.Set(Join(result, meanwhile));
    }

    private Exception WithMeanwhile(Exception error) =>
        _meanwhile.Take().Text is string meanwhile ? new InvalidOperationException(Join(error.Message, meanwhile), error) : error;

    private static string Join(params string?[] parts) =>
        string.Join(' ', parts.Where(part => !string.IsNullOrWhiteSpace(part)));

    /// <summary>
    /// The key after "Y quits and discards the WAV export": Y quits; any other key,
    /// bound or not, is the answer "no" and does nothing else. Returns whether the
    /// key was taken as the answer.
    /// </summary>
    private bool AnswerQuitQuestion(ConsoleKey key, string question)
    {
        if (_saveQuestion || key == ConsoleKey.Y)
        {
            if (_saveQuestion && key == ConsoleKey.Y)
                _quit = true;
            else if (_saveQuestion && !_session.ConfigWritable)
                _status.Set("Still running. Settings are read-only for this session.");
            else if (_saveQuestion && key != ConsoleKey.R)
                _status.Set("Still running. Quit again to retry saving.");
            else if (Quit() is string failure)
                _status.Set(failure);
            _screen.Invalidate(clear: false);
            return true;
        }

        bool exporting;
        try
        {
            exporting = _session.ExportInProgress is not null;
        }
        catch (Exception ex)
        {
            _status.Fail(ex);
            _screen.Invalidate(clear: false);
            return true;
        }

        if (exporting)
        {
            _status.Set("Not quitting; the WAV export carries on.");
            _screen.Invalidate(clear: false);
            return true;
        }

        // The export ended after the question, and its report has not replaced
        // the question yet: that waits for the cache row's next refresh. A key
        // other than Q or Esc runs as itself. Q and Esc were the answer "no" to
        // what is on screen, and quit when they ran as themselves, losing the
        // report of how the export ended; it shows now instead.
        if (key is not (ConsoleKey.Q or ConsoleKey.Escape))
            return false;

        try
        {
            ReportFinishedRender(_session.Player.CacheInfo);
        }
        catch (Exception)
        {
            // The next refresh of the cache row reports it.
        }

        if (_status.Message == question)
        {
            _status.Set("The WAV export has ended; not quitting.");
            _screen.Invalidate(clear: false);
        }
        return true;
    }

    /// <summary>
    /// The main loop's watch, run from a dialog's wait: an advance at the song's
    /// length, an engine failure, a finished render, a settled volume. Kept for the
    /// status when the dialog closes; it never opens a dialog.
    /// </summary>
    void IDialogHost.Idle()
    {
        long renderGeneration = _session.RenderGeneration;
        _meanwhile.Watch(() =>
        {
            string? media = _driver.RunMedia(out Exception? failed);
            _meanwhile.Add(media);
            _meanwhile.Add(failed);
            // As on the main screen, a media key may already have used
            // this pass to try a batch of files.
            if (media is null && failed is null)
                _meanwhile.Add(_session.Poll());
        });
        _driver.Rebaseline(renderGeneration);

        DateTime now = DateTime.UtcNow;
        if (now - _rendersObservedUtc >= RenderObserveInterval)
        {
            _rendersObservedUtc = now;
            _meanwhile.Watch(() =>
            {
                _meanwhile.Add(_driver.ObserveRender(_session.Player.CacheInfo, out Exception? failure));
                _meanwhile.Add(failure);
            });
        }

        _meanwhile.Watch(() =>
        {
            if (_session.SaveSettledSettings() is string warning)
                _meanwhile.Add($"Settings not saved: {warning}");
        });
    }

    string? IDialogHost.Run(Func<string?> command)
    {
        _driver.Run(command);
        return _status.Error?.Message ?? _status.Message;
    }

    /// <summary>What is playing, for a dialog's bottom row: an advance shows there while the dialog is open.</summary>
    string IDialogHost.NowPlaying
    {
        get
        {
            if (!_session.HasTune || _session.CurrentFile is not string file)
                return "No tune loaded.";

            SidPlayer player = _session.Player;
            SidTuneInfo info = player.CurrentInfo;
            string song = info.Songs > 1 ? $"  song {info.CurrentSong}/{info.Songs}" : string.Empty;
            return $"{(_session.PlaybackRequested ? "Playing" : "Stopped/Paused")}  {Path.GetFileName(file)}{song}  "
                + PlayerText.Time(player.CurrentTime, _session.CurrentSongLength);
        }
    }

    /// <summary>For the checks: the label of the command a key runs, null for none.</summary>
    internal string? LabelFor(ConsoleKeyInfo info) => Resolve(info)?.Label;

    /// <summary>For the checks: every command's label, in the help's order.</summary>
    internal IEnumerable<string> CommandLabels => _commandList.Select(command => command.Label);

    /// <summary>For the checks: the watch a dialog's wait runs.</summary>
    internal void IdleForChecks() => ((IDialogHost)this).Idle();

    /// <summary>For the checks: what the dialog's wait collected, as the status would show it.</summary>
    internal string? MeanwhileForChecks => _meanwhile.Text;

    /// <summary>
    /// The help screen: every command, from the same table the keys run from, so a
    /// new command cannot be left out; then the keys of the other screens and the
    /// files the player writes. R appeared in no key hint at all.
    /// </summary>
    internal IReadOnlyList<string> HelpLines()
    {
        var lines = new List<string> { "Main screen", string.Empty };
        foreach (Command command in _commandList)
            lines.Add($"  {command.Label,-10} {command.Help}");
        lines.Add("  Drop       files or folders dropped on the window play, several as a playlist");

        lines.AddRange(
        [
            string.Empty,
            "SID file browser and folder picker",
            string.Empty,
            "  " + FileBrowser.BrowseMode.Sid().LongHelp,
            "  " + FileBrowser.BrowseMode.Folder("", allowClear: true).LongHelp,
            "  / filters the folder: each word typed must occur in a name. Backspace edits,",
            "  Esc drops the filter, Enter opens the entry. The browser starts on the tune",
            "  playing, and going up lands on the folder just left. G changes between any",
            "  folder and the HVSC collection; each keeps its place. Titles and authors show",
            "  for every tune, song lengths and STIL notes for those of the collection.",
            string.Empty,
            "Configuration screen",
            string.Empty,
            "  " + ConfigScreen.HelpLine,
            string.Empty,
            "Voices",
            string.Empty,
            "  " + VoiceScreen.HelpLine,
            string.Empty,
            "Text screens: this help, I and L",
            string.Empty,
            "  ↑/↓ scroll  PgUp/PgDn page  Home/End  Esc close",
            string.Empty,
            "While any of these screens is open, playback goes on being watched: a song",
            "that reaches its length moves on, and the bottom row shows what is playing.",
            string.Empty,
            "Files",
            string.Empty,
            $"  settings   {AppConfigStore.ConfigPath}",
            $"  WAV        {CacheFiles.DefaultFolder}",
        ]);
        return lines;
    }

    /// <summary>The message log: every status shown, oldest first, errors marked.</summary>
    internal IReadOnlyList<string> MessageLogLines()
    {
        return _status.History.Count == 0 ? ["No messages yet."] : [.. _status.History.Select(entry => entry.ToString())];
    }

    private void ReportFinishedRender(AudioCacheInfo cache)
    {
        if (_driver.ReportFinishedRender(cache))
            _screen.Invalidate(clear: false);
    }
}
