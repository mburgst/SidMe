using SidFpNet10Player.Config;
using SidFpNet10Player.Hvsc;
using SidFpNet10Player.Model;
using SidFpNet10Player.Text;
using SidFpNet10Player.Tui;

namespace SidFpNet10Player.App;

/// <summary>
/// The player's state and every command it understands, with no console in sight.
/// Each command returns the status text to show, null for none, or throws.
/// </summary>
internal sealed class PlayerSession : IDisposable
{
    public const float MaxVolume = 1.5f;
    public const float VolumeStep = 0.05f;
    private static readonly TimeSpan SeekStep = TimeSpan.FromSeconds(5);

    private readonly bool _configWritable;
    private string _lastDirectory;

    /// <summary>
    /// The file the last load was attempted for, loaded or not. PgUp/PgDn step
    /// from here, so a file that would not load is stepped over instead of being
    /// tried again on every key press.
    /// </summary>
    private string? _lastAttempted;

    /// <summary>Whether the tune was playing when the loop last looked.</summary>
    private bool _wasPlaying;

    /// <summary>
    /// The song has reached its end while a WAV export was running. Moving on would
    /// discard the cache and the export with it, so the advance waits for it.
    /// </summary>
    private bool _advancePending;

    /// <summary>
    /// The subtune the current file's round started on: its default song, or the
    /// one last picked with N/P. Auto-advance wraps past the last subtune to the
    /// first and moves to the next file only when it comes back here; counting
    /// upward alone never played the subtunes below a default song of 12, and
    /// keeping the default after P left the file after the one song picked.
    /// </summary>
    private int _firstSubtune = 1;

    /// <summary>
    /// Set once the current song's end has been acted on, so an advance that
    /// failed is not retried on every poll. Cleared whenever the clock is before
    /// the end again: after a load, a subtune change, a stop or a seek back.
    /// </summary>
    private bool _endHandled;

    /// <param name="configWritable">
    /// False when settings.json existed but could not be read at startup. The
    /// session then runs on defaults, and saving them would replace the user's
    /// real settings as soon as whatever held the file let go of it.
    /// </param>
    public PlayerSession(SidPlayer player, AppConfiguration config, RomSet roms, bool configWritable = true)
    {
        Player = player;
        Config = config;
        Roms = roms;
        _configWritable = configWritable;
        _lastDirectory = Paths.FirstExistingDirectory(Paths.DirectoryOf(config.LastSidFile), config.LastDirectory);
        Player.SetVolume(Volume);
    }

    public SidPlayer Player { get; }
    public AppConfiguration Config { get; }

    /// <summary>What the last probe found. The emulator only ever received the set it was created with.</summary>
    public RomSet Roms { get; private set; }

    public string? CurrentFile { get; private set; }
    public HvscTuneMetadata Hvsc { get; private set; } = HvscTuneMetadata.Empty;
    public float Volume { get; private set; } = 1.0f;
    public bool HasTune => Player.HasTune;

    /// <summary>Whether a song that reaches its HVSC length moves on by itself.</summary>
    public bool AutoAdvance => Config.AutoAdvance;

    /// <summary>The HVSC length of the subtune that is loaded, or null when the database has none.</summary>
    public TimeSpan? CurrentSongLength =>
        HasTune && Hvsc.GetCurrentSongLength(Player.CurrentInfo.CurrentSong) is TimeSpan length && length > TimeSpan.Zero
            ? length
            : null;

    /// <summary>
    /// Moves whenever a command started, replaced or cancelled a PCM cache render,
    /// including the bridge discarding the cache on a load, subtune or settings
    /// change. The loop compares it around each command: a render the command
    /// itself ended is not news, but one that finished on its own while a dialog
    /// was open must still be reported.
    /// </summary>
    public long RenderGeneration { get; private set; }

    /// <summary>The cache state the most recent render change left, when the command read it.</summary>
    public AudioCacheInfo? RenderBaseline { get; private set; }

    private void RenderChanged(AudioCacheInfo? state = null)
    {
        RenderGeneration++;
        RenderBaseline = state;
    }

    public string SidBrowserStart => Paths.FirstExistingDirectory(Paths.DirectoryOf(CurrentFile), _lastDirectory);

    public string HvscBrowserStart => Paths.FirstExistingDirectory(
        HvscDatabaseLocator.NormalizeExistingDirectory(Config.HvscRootFolder),
        Paths.DirectoryOf(CurrentFile),
        _lastDirectory);

    /// <summary>
    /// Saves the configuration. Returns null on success, or why it could not be
    /// saved: a locked or read-only settings.json must not turn a working command
    /// into a failure, and must not go unmentioned either.
    /// </summary>
    public string? TrySaveConfig()
    {
        // Startup promised to leave an unreadable file alone. Saving used to keep
        // that promise only until the first command, which then wrote this
        // session's defaults over the user's tunables and HVSC root.
        if (!_configWritable)
            return "settings.json could not be read at startup, so this session leaves it as it is.";

        try
        {
            AppConfigStore.Save(Config);
            return null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return ex.Message;
        }
    }

    /// <summary>The status text, with a save failure appended when there was one.</summary>
    public static string WithSaveWarning(string status, string? saveWarning) =>
        saveWarning is null ? status : $"{status} Settings not saved: {saveWarning}";

    public string LoadTune(string path)
    {
        LoadOutcome loaded = Load(path);

        string outcome;
        string? hint = null;
        if (loaded.PlayFailure is not null)
        {
            outcome = $"SID loaded, but playback could not start: {loaded.PlayFailure}";
        }
        else if (loaded.PrerenderFailure is not null)
        {
            outcome = $"SID loaded, playing; PCM cache not started: {loaded.PrerenderFailure}";
        }
        else if (loaded.CacheComplete)
        {
            outcome = $"SID loaded, playing; PCM cache ready ({TimeFormat.ClockTenths(loaded.CacheLength)}).";
            hint = "M plays from it, ←/→ seek.";
        }
        else
        {
            outcome = $"SID loaded, playing; PCM cache rendering ({TimeFormat.ClockTenths(loaded.CacheLength)}).";
            hint = "K writes a WAV.";
        }

        return Compose(
            loaded.AbandonedExport,
            outcome,
            loaded.PlayFailure is not null && loaded.PrerenderFailure is not null ? $"PCM cache not started: {loaded.PrerenderFailure}" : null,
            SaveNote(loaded.SaveWarning),
            hint);
    }

    /// <param name="AbandonedExport">A note that the load discarded a running WAV export.</param>
    /// <param name="CacheLength">What the prerender covers, or will once it is complete.</param>
    private sealed record LoadOutcome(
        string? AbandonedExport,
        string? PlayFailure,
        string? SaveWarning,
        string? PrerenderFailure,
        bool CacheComplete,
        TimeSpan CacheLength);

    /// <summary>
    /// Loads, plays, saves and prerenders. Throws only when the tune could not be
    /// loaded; everything after that is reported in the outcome, for the caller
    /// to word: a user's load and an auto-advance say different things.
    /// </summary>
    private LoadOutcome Load(string path)
    {
        _lastAttempted = path;
        string? abandoned = AbandonedExportNote();

        // No managed Stop or cache cancel first: the bridge's load already cancels
        // the render, clears the cache and stops the device, and the extra Stop also
        // reset the old tune's engine, which could fail and then block every load.
        try
        {
            Player.LoadSidFile(path);
        }
        catch
        {
            // SidPlayer refreshes its tune info either way. A file refused on the
            // managed side (missing, unreadable, oversized) or one libsidplayfp
            // cannot parse never reaches the tune that is loaded, so it keeps
            // playing, render and all. Only a failure after the bridge had let go
            // of it leaves no tune and no render. Describe whichever is true.
            if (!Player.HasTune)
            {
                CurrentFile = null;
                Hvsc = HvscTuneMetadata.Empty;
                RenderChanged();
            }
            throw;
        }

        RenderChanged();
        _endHandled = false;
        _advancePending = false;

        CurrentFile = path;
        Hvsc = HvscTuneMetadata.Load(path, Player.CurrentInfo, Config.HvscRootFolder);
        _firstSubtune = Math.Max(1, Player.CurrentInfo.CurrentSong);
        _lastDirectory = Path.GetDirectoryName(path) ?? _lastDirectory;
        Config.LastSidFile = path;
        Config.LastDirectory = _lastDirectory;

        // A device that will not start leaves the tune loaded. Saving and the
        // prerender still go ahead, so cache mode works and a restart reopens the
        // tune; the failure used to skip both and read like a failed load.
        string? playFailure = TryPlay();
        string? saveWarning = TrySaveConfig();
        (TimeSpan targetLength, string? prerenderFailure) = TryStartPrerender();

        AudioCacheInfo cache = RenderBaseline ?? Player.CacheInfo;
        bool complete = prerenderFailure is null && cache.Complete;
        return new LoadOutcome(abandoned, playFailure, saveWarning, prerenderFailure, complete, complete ? cache.Rendered : targetLength);
    }

    /// <summary>
    /// The non-empty parts as one status message, in order. The outcome goes
    /// first and the routine hint last: the status shows at most two rows, and
    /// whatever comes last is what gets cut. Save warnings and skipped-file
    /// notes used to come after messages that already filled a row.
    /// </summary>
    private static string Compose(params string?[] parts) =>
        string.Join(' ', parts.Where(part => !string.IsNullOrEmpty(part)));

    private static string? SaveNote(string? saveWarning) =>
        saveWarning is null ? null : $"Settings not saved: {saveWarning}";

    /// <summary>
    /// A note for a command that is about to discard a running WAV export:
    /// changing the tune, the subtune or the settings clears the cache in the
    /// bridge, export and all, and it used to vanish without a word. Read before
    /// the command acts.
    /// </summary>
    private string? AbandonedExportNote()
    {
        if (!HasTune)
            return null;

        AudioCacheInfo cache = Player.CacheInfo;
        return cache.Rendering && cache.WavPath.Length > 0
            ? $"The WAV export to {Path.GetFileName(cache.WavPath)} was cancelled."
            : null;
    }

    /// <summary>How the WAV export that auto-advance waited for ended, or null.</summary>
    private static string? ExportOutcome(AudioCacheInfo cache) =>
        cache.LastResult < 0 ? $"WAV export failed: {(cache.LastError.Length > 0 ? cache.LastError.TrimEnd('.') : $"result {cache.LastResult}")}."
        : cache.LastResult > 0 ? "WAV export cancelled."
        : cache.WavPath.Length > 0 ? $"WAV written: {cache.WavPath}."
        : null;

    /// <summary>Starts playback, returning why it could not start instead of throwing.</summary>
    private string? TryPlay()
    {
        try
        {
            Player.Play();
            return null;
        }
        catch (InvalidOperationException ex)
        {
            return ex.Message;
        }
    }

    /// <summary>
    /// Renders the current subtune into memory in the background, so cache mode
    /// (M) and seeking work right away. Any change of subtune or settings discards
    /// the cache in the bridge, so every path that does that calls this again;
    /// only a load used to, and after N, P or C the cache that had just been ready
    /// was gone. Memory only: writing a WAV each time filled LocalAppData with
    /// tens of megabytes per tune that nothing read back. K is the export.
    /// </summary>
    /// <returns>
    /// The target length, and why the render could not start, if it could not. A
    /// failure is a note on the command, not its result: the tune is loaded and
    /// playing, the subtune changed, the settings applied, and saying only
    /// "Error: ..." made each of those look as though it had failed.
    /// </returns>
    private (TimeSpan TargetLength, string? Failure) TryStartPrerender()
    {
        TimeSpan targetLength = CacheFiles.TargetLength(Hvsc, Player.CurrentInfo.CurrentSong);

        // Counted before the attempt: the bridge cancels any running render first,
        // so even a start that then fails has replaced it.
        RenderChanged();
        try
        {
            Player.StartCacheRender(targetLength, wavPath: null);
            RenderBaseline = Player.CacheInfo;
            return (targetLength, null);
        }
        catch (InvalidOperationException ex)
        {
            return (targetLength, ex.Message);
        }
    }

    private static string WithPrerenderNote(string status, string? prerenderFailure) =>
        prerenderFailure is null ? status : $"{status} PCM cache not started: {prerenderFailure}";

    public string TogglePlay()
    {
        if (Player.IsPlaying)
        {
            Player.Pause();
            // A pause while auto-advance waits for an export holds: the next
            // song used to start by itself the moment the export finished.
            _advancePending = false;
            return "Paused.";
        }

        Player.Play();
        return "Playing.";
    }

    public string Stop()
    {
        Player.Stop();
        return "Stopped and reset to tune start.";
    }

    /// <summary>Next (+1) or previous (-1) subtune, wrapping at either end.</summary>
    public string StepSubtune(int delta)
    {
        SidTuneInfo info = Player.CurrentInfo;
        int target = info.CurrentSong + delta;
        if (target > info.Songs)
            target = 1;
        if (target < 1)
            target = info.Songs;

        bool wasPlaying = Player.IsPlaying;
        string? abandoned = AbandonedExportNote();
        Player.SetSubtune(target);
        RenderChanged();
        _firstSubtune = target;
        Hvsc = Hvsc.WithSubtune(Player.CurrentInfo.CurrentSong);
        if (wasPlaying)
            Player.Play();

        return WithPrerenderNote(Compose(abandoned, $"Selected subtune {target}."), TryStartPrerender().Failure);
    }

    /// <summary>
    /// Loads the next (+1) or previous (-1) .sid file in the folder of the current
    /// tune, in the file browser's order, wrapping at either end. Listening to a
    /// folder used to mean B, a cursor key and Enter for every tune.
    /// </summary>
    public string StepFile(int delta)
    {
        string? anchor = _lastAttempted ?? CurrentFile;
        if (anchor is null)
            return "Load a SID first.";

        IReadOnlyList<string> files = TunesBeside(anchor);
        (int index, bool present) = Locate(files, anchor);
        if (files.Count == 0 || (files.Count == 1 && present))
            return "There is no other .sid file in this folder.";

        // A file that has gone from the folder sits between its old neighbours:
        // index is where it would sort, so +1 goes to index and -1 to the one
        // before. It used to jump back to the folder's first file.
        int target = present ? index + delta : (delta > 0 ? index : index - 1);
        target = (target % files.Count + files.Count) % files.Count;
        return LoadTune(files[target]);
    }

    /// <summary>
    /// Where <paramref name="file"/> is in the listing, or, when it is not there any
    /// more (deleted or renamed while it played), where it would sort, with
    /// Present false.
    /// </summary>
    private static (int Index, bool Present) Locate(IReadOnlyList<string> files, string file)
    {
        int index = IndexOf(files, file);
        if (index >= 0)
            return (index, true);

        string name = Path.GetFileName(file);
        return (files.Count(f => StringComparer.OrdinalIgnoreCase.Compare(Path.GetFileName(f), name) < 0), false);
    }

    /// <summary>
    /// The .sid files in the folder that holds <paramref name="file"/>, in any
    /// letter case and in the order the file browser lists them. Empty when the
    /// folder is gone or cannot be read.
    /// </summary>
    internal static IReadOnlyList<string> TunesBeside(string file)
    {
        try
        {
            string? folder = Path.GetDirectoryName(Path.GetFullPath(file));
            if (folder is null || !Directory.Exists(folder))
                return [];

            return Directory.EnumerateFiles(folder, "*.sid", FileBrowser.SidFiles)
                .OrderBy(Path.GetFileName, StringComparer.OrdinalIgnoreCase)
                .ToList();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return [];
        }
    }

    /// <summary>
    /// Where <paramref name="file"/> is in the listing. An exact match first; then,
    /// because macOS and many mounted volumes ignore letter case, the one entry that
    /// differs only in case. A tune opened as commando.sid on such a volume is
    /// listed as Commando.sid, and auto-advance then thought it had reached the end
    /// of the folder.
    /// </summary>
    private static int IndexOf(IReadOnlyList<string> files, string file)
    {
        string full = Path.GetFullPath(file);
        int caseless = -1;
        for (int i = 0; i < files.Count; i++)
        {
            string candidate = Path.GetFullPath(files[i]);
            if (string.Equals(candidate, full, StringComparison.Ordinal))
                return i;
            if (caseless < 0 && string.Equals(candidate, full, StringComparison.OrdinalIgnoreCase))
                caseless = i;
        }

        return caseless;
    }

    public string ToggleAutoAdvance()
    {
        Config.AutoAdvance = !Config.AutoAdvance;
        string? saveWarning = TrySaveConfig();
        return WithSaveWarning(Config.AutoAdvance
            ? "Auto-advance on: at its HVSC length a song moves on to the next subtune, then the next file."
            : "Auto-advance off: songs play until stopped.", saveWarning);
    }

    /// <summary>
    /// Records the playback state a command left, so that <see cref="Poll"/> does
    /// not take a pause or stop the user asked for as one that happened by itself.
    /// </summary>
    public void SyncPlaybackState() => _wasPlaying = HasTune && Player.IsPlaying;

    /// <summary>
    /// Watches playback between key presses. Returns a status when something
    /// happened by itself, null otherwise: the song reached its HVSC length and
    /// auto-advance moved on, or cache playback ran out. Throws when live playback
    /// stopped because the engine failed, which used to look exactly like a pause
    /// with nothing said about it.
    /// </summary>
    public string? Poll()
    {
        if (!HasTune)
        {
            _wasPlaying = false;
            return null;
        }

        bool playing = Player.IsPlaying;
        bool stoppedByItself = _wasPlaying && !playing;
        _wasPlaying = playing;

        TimeSpan? length = CurrentSongLength;
        if (length is TimeSpan songLength)
        {
            if (Player.CurrentTime < songLength)
            {
                _endHandled = false;
                _advancePending = false;
            }
            else if (!_endHandled && AutoAdvance && (playing || stoppedByItself || _advancePending))
            {
                // Moving on discards the cache, and with it a WAV export the user
                // started with K: it used to vanish with only "End of song" said.
                AudioCacheInfo cache = Player.CacheInfo;
                if (cache.Rendering && cache.WavPath.Length > 0)
                {
                    if (_advancePending)
                        return null;
                    _advancePending = true;
                    return $"End of song ({TimeFormat.ClockTenths(songLength)}). Moving on once the WAV export has finished.";
                }

                // The export it waited for has finished. Say how: the advance
                // replaces the cache, and nothing else would ever report it.
                string ended = $"End of song ({TimeFormat.ClockTenths(songLength)}).";
                return Advance(_advancePending ? Compose(ExportOutcome(cache), ended) : ended);
            }
        }

        if (!stoppedByItself)
            return null;

        if (Player.CacheInfo.PlayingFromCache)
            return $"Reached the end of the PCM cache at {TimeFormat.ClockTenths(Player.CurrentTime)}. Space plays it again.";

        // Live playback never ends by itself. The render thread stops it only when
        // libsidplayfp fails, for example on a tune that runs into an illegal
        // opcode, and it records why.
        string reason = Player.AudioDebug.LastError;
        string stopped = reason.Length > 0 ? $"Playback stopped: {reason}" : "Playback stopped unexpectedly.";

        // A song HVSC knows the length of is part of a listening session that
        // auto-advance runs, and one broken tune must not end it, any more than a
        // file that would not load does.
        if (AutoAdvance && length is not null && !_endHandled)
            return Advance($"{stopped.TrimEnd('.')}.");

        throw new InvalidOperationException(stopped);
    }

    /// <summary>Moves on once per song, with <paramref name="lead"/> saying why.</summary>
    private string Advance(string lead)
    {
        // Before acting, so a failure is reported once and not retried on every
        // poll while the song plays on past its end.
        _endHandled = true;
        _advancePending = false;
        try
        {
            return AdvanceAfter(lead);
        }
        finally
        {
            SyncPlaybackState();
        }
    }

    /// <summary>The next subtune, else the next file in the folder that loads, else stop.</summary>
    private string AdvanceAfter(string ended)
    {
        SidTuneInfo info = Player.CurrentInfo;

        // Past the last subtune to the first, and on to the next file only on
        // getting back to the one this file started on: its default song.
        int next = info.CurrentSong % Math.Max(1, info.Songs) + 1;
        if (info.Songs > 1 && next != _firstSubtune)
        {
            Player.SetSubtune(next);
            RenderChanged();
            Hvsc = Hvsc.WithSubtune(Player.CurrentInfo.CurrentSong);
            string? playFailure = TryPlay();
            string? prerenderFailure = TryStartPrerender().Failure;
            return Compose(
                ended,
                $"Subtune {next} of {info.Songs}.",
                playFailure is null ? null : $"It could not start: {playFailure}",
                prerenderFailure is null ? null : $"PCM cache not started: {prerenderFailure}");
        }

        int skipped = 0;
        if (CurrentFile is string current)
        {
            IReadOnlyList<string> files = TunesBeside(current);
            // From the current file's place in the folder, or from where it would
            // sort when it has been deleted or renamed meanwhile: that used to read
            // as the end of the folder and stop the session.
            (int index, bool present) = Locate(files, current);
            for (int i = present ? index + 1 : index; i < files.Count; i++)
            {
                try
                {
                    LoadOutcome loaded = Load(files[i]);
                    return Compose(
                        ended,
                        SkippedNote(skipped),
                        $"Now {Path.GetFileName(files[i])}.",
                        loaded.PlayFailure is null ? null : $"It could not start: {loaded.PlayFailure}",
                        loaded.PrerenderFailure is null ? null : $"PCM cache not started: {loaded.PrerenderFailure}",
                        SaveNote(loaded.SaveWarning));
                }
                catch (Exception ex) when (ex is InvalidOperationException or InvalidDataException or IOException or UnauthorizedAccessException)
                {
                    // A broken file in the folder must not end the session's
                    // listening; the next one gets its turn.
                    skipped++;
                }
            }
        }

        // Nothing left: stop, rather than let the last song loop on past its end.
        if (HasTune)
            Player.Stop();
        return Compose(ended, SkippedNote(skipped), "That was the last tune in the folder; stopped.");
    }

    private static string? SkippedNote(int skipped) => skipped switch
    {
        0 => null,
        1 => "Skipped 1 file that would not load.",
        _ => $"Skipped {skipped} files that would not load.",
    };

    /// <summary>Changes the volume by delta steps. Shows no message; the Audio row has the value.</summary>
    public string? AdjustVolume(int steps)
    {
        Volume = Math.Clamp(Volume + steps * VolumeStep, 0.0f, MaxVolume);
        Player.SetVolume(Volume);
        return null;
    }

    public string ExportWav()
    {
        if (CurrentFile is null)
            return "Load a SID first.";

        TimeSpan targetLength = CacheFiles.TargetLength(Hvsc, Player.CurrentInfo.CurrentSong);
        string folder = CacheFiles.DefaultFolder;
        Directory.CreateDirectory(folder);
        string wavPath = CacheFiles.WavPathFor(CurrentFile, Player.CurrentInfo, folder);
        RenderChanged();   // before the attempt: the bridge cancels the running render first
        Player.StartCacheRender(targetLength, wavPath);
        AudioCacheInfo cache = Player.CacheInfo;
        RenderBaseline = cache;

        // Name the destination: it lands in LocalAppData, where nobody would think
        // to look for it. A cache that was already complete is written out as it
        // is, with playback undisturbed, and is complete from the start.
        if (cache.Rendering)
        {
            return cache.Complete
                ? $"Writing the PCM cache to {wavPath}"
                : $"Rendering {TimeFormat.ClockTenths(targetLength)} to {wavPath}";
        }

        // Finished before this could look: a tiny tune, or a write that failed at once.
        if (cache.LastResult < 0)
            throw new InvalidOperationException(cache.LastError.Length > 0 ? cache.LastError : $"WAV export failed with result {cache.LastResult}.");

        return $"WAV written: {wavPath}";
    }

    public string ToggleCacheSource()
    {
        AudioCacheInfo cache = Player.CacheInfo;
        if (cache.PlayingFromCache)
        {
            Player.SetCachePlayback(false);
            // The live engine stands still while the cache plays and cannot seek,
            // so it carries on from where it was when the cache took over. Say so,
            // or the jump sounds like a fault.
            return $"Playback source: live SID emulation, resuming at {TimeFormat.ClockTenths(Player.CurrentTime)}.";
        }

        // Enabled goes true the moment rendering starts, but the cache is empty
        // until the first samples land, and switching to it then failed.
        if (cache.RenderedSamples == 0)
            return cache.Rendering ? "Still rendering. Try again in a moment." : "Start PCM cache rendering first with K.";

        // Continue from what is being heard. The cursor stays wherever the last
        // cache playback left it, 0:00 after every load, so the switch used to
        // restart the tune. Positioned before switching, so not even one device
        // buffer plays from the old cursor.
        TimeSpan heard = Player.CurrentTime;
        if (heard > cache.Rendered)
            heard = cache.Rendered;
        Player.SeekCache(heard);
        Player.SetCachePlayback(true);
        return $"Playback source: PCM cache at {TimeFormat.ClockTenths(heard)}. Use ←/→ to seek.";
    }

    public string CancelRender()
    {
        // The bridge cancels only the worker and leaves the playback source alone,
        // so a key press with nothing running changes nothing and says so.
        if (!Player.CacheInfo.Rendering)
            return "No PCM cache render is running.";

        RenderChanged();
        Player.CancelCacheRender();
        return "PCM cache render cancelled.";
    }

    /// <summary>Seeks the PCM cache by delta steps of five seconds from what is being heard.</summary>
    public string Seek(int steps)
    {
        AudioCacheInfo cache = Player.CacheInfo;
        if (!cache.Enabled)
            return "Start PCM cache rendering first with K.";

        // Enabled goes true the moment rendering starts, but the cache is empty
        // until the first samples land and seeking into it then fails.
        if (cache.RenderedSamples == 0)
            return "Still rendering. Try again in a moment.";

        // Offset from where the user is actually listening. cache.Position only
        // advances while playing FROM the cache, so during live playback it sits at
        // zero and every seek jumped back to the start of the tune.
        TimeSpan requested = Player.CurrentTime + steps * SeekStep;
        if (requested < TimeSpan.Zero)
            requested = TimeSpan.Zero;
        if (cache.Rendered > TimeSpan.Zero && requested > cache.Rendered)
            requested = cache.Rendered;

        // Positioned before switching, so the first buffer comes from the target.
        // No Play() afterwards. A running device switches to the cache by itself,
        // and play() rewinds a cache that is at its end, so a seek that reached the
        // end of the song started it over from 0:00. Landing there now ends the
        // stream as playing through to it would, and auto-advance takes over.
        Player.SeekCache(requested);
        Player.SetCachePlayback(true);

        return $"Seeked PCM cache to {TimeFormat.ClockTenths(requested)}.";
    }

    /// <param name="edited">The config screen's result: null when nothing changed.</param>
    public string ApplySettings(SidPlaybackSettings? edited)
    {
        if (edited is null)
            return "Config unchanged.";

        bool wasPlaying = Player.IsPlaying;
        string? abandoned = AbandonedExportNote();
        Player.ApplySettings(edited);
        RenderChanged();
        Config.Playback = edited with { };

        // Saved before the prerender starts, as a load does, so a render that
        // cannot start never leaves an applied change unwritten.
        string? saveWarning = TrySaveConfig();
        string? prerenderFailure = Player.HasTune ? TryStartPrerender().Failure : null;

        string status = (wasPlaying, saveWarning is null) switch
        {
            (true, true) => "Settings applied, saved; playback restarted.",
            (false, true) => "Settings applied and saved.",
            (true, false) => "Settings applied; playback restarted.",
            (false, false) => "Settings applied.",
        };
        return WithPrerenderNote(WithSaveWarning(Compose(abandoned, status), saveWarning), prerenderFailure);
    }

    /// <param name="selected">The folder browser's result: null when cancelled, empty to clear the root.</param>
    public string SetHvscRoot(string? selected)
    {
        if (selected is null)
            return "HVSC root unchanged.";

        Config.HvscRootFolder = string.IsNullOrWhiteSpace(selected) ? null : selected;

        // Reload before saving, so a save failure cannot leave the HVSC row showing
        // the new root while the song lengths and STIL text still come from the old.
        if (CurrentFile is not null && Player.HasTune)
            Hvsc = HvscTuneMetadata.Load(CurrentFile, Player.CurrentInfo, Config.HvscRootFolder);

        string? activeRoot = HvscDatabaseLocator.NormalizeExistingDirectory(Config.HvscRootFolder);
        string? saveWarning = TrySaveConfig();
        if (activeRoot is null)
            return WithSaveWarning("HVSC root cleared; local database fallback remains active.", saveWarning);

        // Never "saved" next to "not saved" in the same line.
        return saveWarning is null
            ? $"HVSC root saved: {activeRoot}"
            : WithSaveWarning($"HVSC root set: {activeRoot}.", saveWarning);
    }

    public string ReprobeRoms()
    {
        // The emulator was handed its ROMs once, at construction. Re-probing only
        // refreshes what is displayed, so say so when the result differs instead of
        // showing KERNAL=yes for ROMs the engine never received.
        RomSet probed = RomLocator.Locate();
        bool changed = probed.Summary != Roms.Summary;
        Roms = probed;
        return changed
            ? $"ROM probe: {probed.Summary} from {probed.SourceDirectory} (restart to load them into the emulator)"
            : $"ROM probe: {probed.Summary} from {probed.SourceDirectory} (unchanged)";
    }

    public void Dispose() => Player.Dispose();
}
