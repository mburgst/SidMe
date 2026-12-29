using SidMe.Config;
using SidMe.Hvsc;
using SidMe.Model;
using SidMe.Players;
using SidMe.Text;

namespace SidMe.App;

/// <summary>
/// The player's state and every command it understands, with no console in sight.
/// Each command returns the status text to show, null for none, or throws.
/// </summary>
internal sealed partial class PlayerSession : IDisposable
{
    public const float MaxVolume = 1.5f;
    public const float VolumeStep = 0.05f;
    private static readonly TimeSpan SeekStep = TimeSpan.FromSeconds(5);

    private readonly bool _configWritable;
    private readonly RomSet _activeRoms;
    private readonly PlayQueue _queue;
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

    // The volume as settings.json last had it, so quitting writes only a change.
    private float _savedVolume;
    private int _savedSubtune;
    private bool _browserMoved;
    private bool _saveFailed;

    // When +/- last changed the volume, or N, P or auto-advance the subtune,
    // until SaveSettledSettings has written it.
    private DateTime? _settingsChangedUtc;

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
    /// failed is not retried on every poll. A new song gets its own flag even
    /// when a dialog stays open for the entire duration of the song.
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
        Roms = _activeRoms = roms;
        _configWritable = configWritable;
        _queue = new PlayQueue(config);
        _lastDirectory = Paths.FirstExistingDirectory(Paths.DirectoryOf(config.LastSidFile), config.LastDirectory);
        Volume = Math.Clamp(config.Volume, 0.0f, MaxVolume);
        _savedVolume = config.Volume;
        _savedSubtune = config.LastSubtune;
        Player.SetVolume(Volume);
        Views = new BrowseViews(this);
    }

    public SidPlayer Player { get; }
    public AppConfiguration Config { get; }

    /// <summary>What the last probe found. The emulator only ever received the set it was created with.</summary>
    public RomSet Roms { get; private set; }

    public string? CurrentFile { get; private set; }

    /// <summary>The file browser's two views and where each of them is.</summary>
    public BrowseViews Views { get; }
    public HvscTuneMetadata Hvsc { get; private set; } = HvscTuneMetadata.Empty;

    /// <summary>The loaded file's own header, null when its format has none.</summary>
    public SidHeader? Header { get; private set; }

    /// <summary>The play routine the loaded tune uses, null when it is not a known one.</summary>
    public MusicRoutine? Routine { get; private set; }

    /// <summary>The favourites and the tunes played last.</summary>
    public UserLibrary Library { get; } = new();
    public float Volume { get; private set; } = 1.0f;

    /// <summary>The tune's voices, and which of them are muted. A load turns all of them on.</summary>
    public VoiceSet Voices { get; private set; }
    public bool HasTune => Player.HasTune;

    /// <summary>Whether a song that reaches its HVSC length moves on by itself.</summary>
    public bool AutoAdvance => Config.AutoAdvance;

    /// <summary>
    /// The length of the subtune that is loaded: HVSC's, or the one a PSID v5 file
    /// carries itself, or null when neither has one.
    /// </summary>
    public TimeSpan? CurrentSongLength => HasTune ? CacheFiles.SongLength(Hvsc, Player.CurrentInfo) : null;

    /// <summary>HVSC takes precedence over embedded times for every song, including the ones not selected.</summary>
    public TimeSpan? LengthOf(int song) =>
        song < 1 || song > Player.CurrentInfo.Songs ? null
        : song == Player.CurrentInfo.CurrentSong ? CurrentSongLength
        : Hvsc.GetCurrentSongLength(song) is TimeSpan length && length > TimeSpan.Zero ? length
        : Header?.SongLength(Player.LoadedData.Span, song);

    public string SidBrowserStart => Paths.FirstExistingDirectory(Paths.DirectoryOf(CurrentFile), _lastDirectory);

    /// <summary>
    /// The Songlengths.md5 of the configured root, which the search reads; null
    /// without a root that holds one.
    /// </summary>
    public string? HvscSongLengthsPath =>
        HvscDatabaseLocator.NormalizeExistingDirectory(Config.HvscRootFolder) is string root
            ? HvscCollection.ConfiguredDatabases(root).SongLengthsPath : null;

    /// <summary>The file for an HVSC path such as /MUSICIANS/H/Hubbard_Rob/Commando.sid, under the configured root.</summary>
    public string HvscFilePath(string hvscPath) =>
        HvscCollection.FilePath(Config.HvscRootFolder, hvscPath);

    /// <summary>The entry the browser starts on: the tune playing, or the last one loaded.</summary>
    public string? SidBrowserHighlight => CurrentFile ?? Config.LastSidFile;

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
        _saveFailed = true;
        // Startup promised to leave an unreadable file alone. Saving used to keep
        // that promise only until the first command, which then wrote this
        // session's defaults over the user's tunables and HVSC root.
        if (!_configWritable)
            return "settings.json could not be read or backed up at startup. This session leaves it as it is.";

        try
        {
            AppConfigStore.Save(Config);
            _savedVolume = Config.Volume;
            _savedSubtune = Config.LastSubtune;
            _browserMoved = false;
            _saveFailed = false;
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

    /// <param name="subtune">The subtune to start on; 0 for the tune's start song.</param>
    public string LoadTune(string path, int subtune = 0) => DescribeLoad(Load(path, subtune));

    private static string DescribeLoad(LoadOutcome loaded)
    {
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
    private LoadOutcome Load(string path, int subtune = 0, bool play = true, bool goingBack = false,
        IReadOnlyList<string>? playlist = null)
    {
        // A failed PgDn still advances through broken files. A rejected
        // replacement list, however, must leave the old navigation intact.
        if (playlist is null && !goingBack)
            _lastAttempted = path;
        string? abandoned = AbandonedExportNote();

        // No managed Stop or cache cancel first: the bridge's load already cancels
        // the render, clears the cache and stops the device, and the extra Stop also
        // reset the old tune's engine, which could fail and then block every load.
        try
        {
            Player.LoadSidFile(path, subtune);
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
                ResetTransport();
                DropSheet();
                CurrentFile = null;
                Hvsc = HvscTuneMetadata.Empty;
                Header = null;
                Routine = null;
                Voices = default;
                RenderChanged();
            }
            throw;
        }

        RenderChanged();
        Voices = new VoiceSet(Player.CurrentInfo.InstalledSids, 0);
        ResetTransport();

        CurrentFile = path;
        DropSheet();
        Header = null;   // until it is read below: never the last tune's
        Routine = null;
        _lastAttempted = path;
        if (playlist is not null)
            _queue.SetPlaylist(playlist);
        _queue.Loaded(path, goingBack);
        _firstSubtune = Math.Max(1, Player.CurrentInfo.CurrentSong);

        // Sound first. The HVSC metadata reads the song-length and STIL databases,
        // the whole of both on the first load from a collection (a tenth of a
        // second on a local disk, seconds over WSL's /mnt or a network share), and
        // playing needs none of it; only the prerender's length does. A device that
        // will not start leaves the tune loaded. Saving and the prerender still go
        // ahead, so cache mode works and a restart reopens the tune; the failure
        // used to skip both and read like a failed load.
        string? playFailure = play ? TryPlay() : null;

        Hvsc = HvscTuneMetadata.Load(path, Player.CurrentInfo, Config.HvscRootFolder, Player.LoadedData);
        Header = SidHeader.Parse(Player.LoadedData.Span);
        Routine = MusicRoutines.Default.Identify(Player.LoadedData.Span);
        if (play)
            Library.Played(CurrentTune(path));
        _lastDirectory = Path.GetDirectoryName(path) ?? _lastDirectory;
        Config.LastSidFile = path;
        Config.LastSubtune = Player.CurrentInfo.CurrentSong;
        Config.LastDirectory = _lastDirectory;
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

    private void ResetTransport(bool keepComparison = false)
    {
        CancelPendingSwitch();
        if (!keepComparison)
            _compared = null;
        _wasPlaying = false;
        _endHandled = false;
        _advancePending = false;
    }

    private void StartPlayback()
    {
        Player.Play();
        _wasPlaying = true;
        _endHandled = false;
    }

    /// <summary>Starts playback, returning why it could not start instead of throwing.</summary>
    private string? TryPlay()
    {
        try
        {
            StartPlayback();
            return null;
        }
        catch (InvalidOperationException ex)
        {
            return ex.Message;
        }
    }

    public string TogglePlay()
    {
        if (Player.IsPlaying)
        {
            Player.Pause();
            _wasPlaying = false;
            // A pause while auto-advance waits for an export holds: the next
            // song used to start by itself the moment the export finished.
            _advancePending = false;
            return "Paused.";
        }

        StartPlayback();
        return "Playing.";
    }

    public string Stop()
    {
        Player.Stop();
        // Stop rewinds both caches to A. A pending switch must not undo
        // that choice at the next poll, even if B finishes in the meantime.
        ResetTransport(keepComparison: true);
        return "Stopped and reset to tune start.";
    }

    /// <summary>Next (+1) or previous (-1) subtune, wrapping at either end.</summary>
    public string StepSubtune(int delta)
    {
        SidTuneInfo info = Player.CurrentInfo;

        // 92% of HVSC has one subtune. Stepping "to" it reloaded the engine, which
        // restarted the song, threw its finished prerender away and cancelled a WAV
        // export, all to say "Selected subtune 1."
        if (info.Songs <= 1)
            return "This tune has only one subtune. PgUp/PgDn change the file; S, then Space, start it over.";

        int target = info.CurrentSong + delta;
        if (target > info.Songs)
            target = 1;
        if (target < 1)
            target = info.Songs;

        return SelectSubtune(target);
    }

    /// <summary>
    /// Subtune <paramref name="target"/>, directly: subtune 14 of a game file took
    /// 13 presses of N, each one resetting the engine and restarting the prerender.
    /// </summary>
    public string SelectSubtune(int target)
    {
        SidTuneInfo info = Player.CurrentInfo;
        if (target < 1 || target > info.Songs)
        {
            return info.Songs <= 1
                ? "This tune has only one subtune."
                : $"There is no subtune {target}; this tune has subtunes 1 to {info.Songs}.";
        }

        // Like N on a tune with one subtune: starting it over would throw away the
        // prerender and an export, so it says how instead.
        if (target == info.CurrentSong)
            return $"Subtune {target} is the one loaded. S, then Space, start it over.";

        bool wasPlaying = Player.IsPlaying;
        string? abandoned = AbandonedExportNote();
        Player.SetSubtune(target);
        ResetTransport();
        RenderChanged();
        _firstSubtune = target;
        NoteSubtune();
        Hvsc = Hvsc.WithSubtune(Player.CurrentInfo.CurrentSong);
        if (wasPlaying)
            StartPlayback();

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

        if (!PlayOrders.IsShuffle(Config.PlayOrder))
        {
            return _queue.Beside(anchor, delta) is string file ? LoadTune(file)
                : Playlist.Count > 0 ? "There is no other tune in the playlist."
                : "There is no other .sid file in this folder.";
        }

        int skipped = 0;
        if (delta > 0)
        {
            // A fresh draw can keep presenting the same broken tune ahead of
            // the history. Continue this draw, including its history fallback.
            foreach (string next in _queue.After(CurrentFile ?? anchor).Take(MaxShuffleAttempts))
            {
                try
                {
                    string loaded = LoadTune(next);
                    return Compose(SkippedNote(skipped), loaded);
                }
                catch (Exception ex) when (ex is InvalidOperationException or InvalidDataException or IOException or UnauthorizedAccessException)
                {
                    skipped++;
                }
            }
            return Compose(SkippedNote(skipped), "There is no other tune to shuffle to.");
        }

        while (_queue.TakePrevious() is string previous)
        {
            if (CurrentFile is string file && Paths.SameFile(previous, file))
                continue;
            try
            {
                LoadOutcome loaded = Load(previous, goingBack: true);
                return Compose(SkippedNote(skipped), DescribeLoad(loaded));
            }
            catch (Exception ex) when (ex is InvalidOperationException or InvalidDataException or IOException or UnauthorizedAccessException)
            {
                skipped++;
            }
        }
        return Compose(SkippedNote(skipped), "There is no earlier tune to go back to.");
    }

    /// <summary>The tunes dropped together or picked from a list, in order; empty while the folder is what plays.</summary>
    public IReadOnlyList<string> Playlist => _queue.Playlist;

    /// <summary>The shuffle's dice; a seeded one in the checks.</summary>
    internal Random Dice { init => _queue.Dice = value; }

    /// <summary>
    /// Plays files and folders dropped on the player. One file or one folder plays
    /// on through its folder, as if picked there; anything more becomes a playlist,
    /// folders with all their subfolders.
    /// </summary>
    public string PlayDropped(IReadOnlyList<string> paths) => PlayDropped(paths, out _);

    public string PlayDropped(IReadOnlyList<string> paths, out bool accepted)
    {
        accepted = false;
        if (paths.Count == 1 && !Directory.Exists(paths[0]))
        {
            string message = DescribeLoad(Load(paths[0], playlist: []));
            accepted = true;
            return message;
        }

        // A single folder keeps normal folder navigation. Only fall back to
        // a recursive playlist when the folder itself contains no SID files.
        IReadOnlyList<string> files = paths.Count == 1 ? FolderListing.TunesIn(paths[0]) : [];
        bool folder = files.Count > 0;
        if (!folder)
            files = PlayQueue.Collect(paths);
        if (files.Count == 0)
            return "There is no .sid file in there.";

        int skipped = 0;
        foreach (string file in files)
        {
            try
            {
                string loaded = DescribeLoad(Load(file, playlist: folder ? [] : files));
                accepted = true;
                if (folder)
                    return Compose(SkippedNote(skipped), loaded);
                return Compose($"Playlist of {files.Count:N0} {(files.Count == 1 ? "tune" : "tunes")}.", SkippedNote(skipped), loaded);
            }
            catch (Exception ex) when (ex is InvalidOperationException or InvalidDataException or IOException or UnauthorizedAccessException)
            {
                skipped++;
                if (skipped == MaxShuffleAttempts)
                    break;
            }
        }

        throw new InvalidOperationException("None of the dropped files would load.");
    }

    /// <summary>Plays a tune out of a list, which is what plays on after it.</summary>
    public string PlayFromList(IReadOnlyList<string> files, string file) =>
        DescribeLoad(Load(file, playlist: [.. Paths.UniqueFiles(files)]));

    private LibraryTune CurrentTune(string path) => new(Path.GetFullPath(path), Player.CurrentInfo.Title, Player.CurrentInfo.Author);

    public string ToggleFavourite() => CurrentFile is string file ? ToggleFavourite(CurrentTune(file)) : "Load a SID first.";

    /// <summary>Marks any tune, without loading it.</summary>
    public string ToggleFavourite(string file)
    {
        FoundTune header = TuneIndex.ReadHeader(file, file, new byte[TuneIndex.HeaderLength]);
        return ToggleFavourite(new LibraryTune(Path.GetFullPath(file), header.Title, header.Author));
    }

    private string ToggleFavourite(LibraryTune tune) =>
        $"{Path.GetFileName(tune.Path)} is {(Library.ToggleFavourite(tune) ? "a favourite now" : "no longer a favourite")}.";

    private HvscSearch? _search;

    /// <summary>The download or update of the collection, if one is running.</summary>
    public HvscDownload HvscDownload { get; init; } = new();

    /// <summary>Goes up when the collection is selected, cleared or updated, for lists that show it.</summary>
    public int HvscGeneration { get; private set; }
    private int _downloadGeneration;
    private bool _rebuildSearch;

    /// <summary>Whether <see cref="UpdateHvsc"/> has to be told where the collection is to go.</summary>
    public bool NeedsHvscFolder => !HvscDownload.Running && Views.Root is null;

    /// <summary>
    /// Downloads the current HVSC or brings the configured collection up to it.
    /// </summary>
    /// <param name="folder">Where a new collection goes; null for the configured one.</param>
    public string UpdateHvsc(string? folder = null)
    {
        if (HvscDownload.Running)
            return "The HVSC download is running; X cancels it.";
        if ((folder ?? Views.Root) is not string place)
            return "No folder chosen for the HVSC.";
        _downloadGeneration = HvscGeneration;
        HvscDownload.Start(HvscInstaller.TargetFor(place));
        return "Looking for the current HVSC release; X cancels.";
    }

    /// <summary>Takes a finished download over: the new databases, and a new search index.</summary>
    private string? TakeHvscDownload()
    {
        if (HvscDownload.Take() is not HvscDownload.Outcome outcome)
            return null;
        if (outcome.Failure is not null)
            throw outcome.Failure;
        if (outcome.Root is null)
            return outcome.Message;

        // The user may have picked a different collection, or cleared it, while
        // the download was running. Only refresh the collection still in use.
        if (_downloadGeneration != HvscGeneration && !Views.IsRoot(outcome.Root))
            return $"{outcome.Message} Keeping the later HVSC folder selection.";
        return WithSaveWarning(outcome.Message, UseHvscRoot(outcome.Root));
    }

    /// <summary>The search over the configured collection, null without one. Its index is read from the first use on.</summary>
    public HvscSearch? Search
    {
        get
        {
            if (HvscDatabaseLocator.NormalizeExistingDirectory(Config.HvscRootFolder) is not string root)
                return null;
            (string? songLengths, string? stil) = HvscCollection.ConfiguredDatabases(root);
            if (songLengths is null)
                return null;
            if (_search?.Root != root)
            {
                _search?.Dispose();
                _search = new HvscSearch(root, songLengths, stil, _rebuildSearch);
                _rebuildSearch = false;
            }
            _ = _search.Prepare();
            return _search;
        }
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
        if (TakeHvscDownload() is string hvsc)
            return hvsc;

        if (FinishDeferredResize() is string export)
            return export;

        if (WatchComparison() is string compared)
            return compared;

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
        catch
        {
            SyncPlaybackState();
            throw;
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
            ResetTransport();
            RenderChanged();
            NoteSubtune();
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
            // Bound the cost of trying unreadable files in a large shuffle.
            foreach (string nextFile in _queue.After(current).Take(PlayOrders.IsShuffle(Config.PlayOrder) ? MaxShuffleAttempts : int.MaxValue))
            {
                try
                {
                    LoadOutcome loaded = Load(nextFile);
                    return Compose(
                        ended,
                        SkippedNote(skipped),
                        $"Now {Path.GetFileName(nextFile)}.",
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
            Stop();
        return Compose(ended, SkippedNote(skipped), Config.PlayOrder == PlayOrders.Folder
            ? $"That was the last tune in the {(Playlist.Count > 0 ? "playlist" : "folder")}; stopped."
            : "No other tune would load; stopped.");
    }

    private const int MaxShuffleAttempts = 20;

    /// <summary>Z: the next play order; the one over all of HVSC only with a collection to draw from.</summary>
    public string CyclePlayOrder() => SetPlayOrder(Config.PlayOrder switch
    {
        PlayOrders.Folder => PlayOrders.FolderLoop,
        PlayOrders.FolderLoop => PlayOrders.ShuffleFolder,
        PlayOrders.ShuffleFolder when HvscSongLengthsPath is not null => PlayOrders.ShuffleHvsc,
        _ => PlayOrders.Folder,
    });

    public string SetPlayOrder(string order)
    {
        if (order == PlayOrders.ShuffleHvsc && HvscSongLengthsPath is null)
            return "There is no HVSC collection to shuffle: D downloads it, H picks its folder.";
        Config.PlayOrder = order;
        return WithSaveWarning(PlayOrders.Describe(order), TrySaveConfig());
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

        // Kept with the settings, and written once the keys have rested (see
        // SaveSettledSettings), with the next save, or at quit, rather than on every
        // press: a held key repeats about 30 times a second.
        Config.Volume = Volume;
        _settingsChangedUtc = DateTime.UtcNow;
        Player.SetVolume(Volume);
        return null;
    }

    /// <summary>
    /// Mutes or brings back voices. Live emulation follows at once; the PCM cache
    /// is rendered again with them, and one that is playing plays on meanwhile.
    /// </summary>
    public string SetVoices(VoiceSet voices)
    {
        if (voices == Voices)
            return voices.Describe();

        string? abandoned = AbandonedExportNote();
        Player.SetMutedVoices(voices.Muted);
        Voices = voices;
        string? failure = TryStartPrerender().Failure;
        RestartComparison();
        AudioCacheInfo cache = RenderBaseline ?? Player.CacheInfo;
        bool later = cache.PlayingFromCache && cache.Rendered < cache.Position;
        return WithPrerenderNote(Compose(abandoned, voices.Describe(), later ? "Heard once the PCM cache is rendered up to here." : null), failure);
    }

    public string ToggleVoice(Voice voice) => SetVoices(Voices.Toggle(voice));
    public string SoloVoice(Voice voice) => SetVoices(Voices.Solo(voice));
    public string AllVoices() => SetVoices(Voices with { Muted = 0 });

    /// <summary>Flushes pending changes, including a subtune picked just before quitting.</summary>
    public string? SavePendingSettings()
    {
        _settingsChangedUtc = null;
        return _saveFailed || _savedVolume != Volume || _savedSubtune != Config.LastSubtune || _browserMoved ? TrySaveConfig() : null;
    }

    /// <summary>How long +/- must rest before a volume change is written.</summary>
    internal static readonly TimeSpan SettleDelay = TimeSpan.FromSeconds(1);

    /// <summary>
    /// Writes a volume or subtune change once the keys have rested for
    /// <see cref="SettleDelay"/>; called on every pass of the main loop. Only Quit
    /// wrote the volume, so Ctrl+C, a closed window or a crash lost it, and the
    /// subtune was never kept at all. Returns why it could not be saved, or null;
    /// a failed write is not retried until the next change.
    /// </summary>
    public string? SaveSettledSettings()
    {
        if (_settingsChangedUtc is not DateTime changed || DateTime.UtcNow - changed < SettleDelay)
            return null;

        return SavePendingSettings();
    }

    /// <summary>The browser shows another folder or view: kept like the volume, once it has rested.</summary>
    internal void BrowserMoved()
    {
        _browserMoved = true;
        _settingsChangedUtc = DateTime.UtcNow;
    }

    /// <summary>Keeps the subtune now playing for the next start, written once the keys have rested.</summary>
    private void NoteSubtune()
    {
        Config.LastSubtune = Player.CurrentInfo.CurrentSong;
        _settingsChangedUtc = DateTime.UtcNow;
    }

    /// <summary>The tune to reopen at the start, null when there is none or the setting is off.</summary>
    public string? ResumeFile => Config.ResumeLastTune && File.Exists(Config.LastSidFile) ? Config.LastSidFile : null;

    /// <summary>
    /// The tune and subtune the last session ended on, loaded and prerendering but
    /// not playing: the player opened on "No tune" although every load is saved.
    /// A subtune the file no longer has falls back to its start song.
    /// </summary>
    public string Reopen(string path, int subtune)
    {
        LoadOutcome loaded;
        try
        {
            loaded = Load(path, subtune, play: false);
        }
        catch (InvalidOperationException) when (subtune > 0)
        {
            loaded = Load(path, 0, play: false);
        }

        SidTuneInfo info = Player.CurrentInfo;
        string song = info.Songs > 1 ? $", subtune {info.CurrentSong} of {info.Songs}" : string.Empty;
        return Compose(
            $"Reopened {Path.GetFileName(path)}{song}. Space plays.",
            loaded.PrerenderFailure is null ? null : $"PCM cache not started: {loaded.PrerenderFailure}",
            SaveNote(loaded.SaveWarning));
    }

    // An edit to an inactive SIDLite option belongs in the next engine
    // configuration. Applying it to the current engine would rewind the tune.
    private SidPlaybackSettings? _deferredSettings;
    public SidPlaybackSettings PlaybackSettings => _deferredSettings is { } pending ? pending with { } : Player.Settings;

    /// <param name="edited">The config screen's result: null when nothing changed.</param>
    public string ApplySettings(SidPlaybackSettings? edited)
    {
        if (edited is null)
            return "Config unchanged.";
        edited = SidPlaybackSettings.Normalize(edited);
        SidPlaybackSettings applied = PlaybackSettings;
        if (edited == applied)
            return "Config unchanged.";
        if (applied.EmulationEngine == 1 && edited.EmulationEngine == 1
            && ConfigOptions.Difference(applied, edited).Length == 0)
        {
            _deferredSettings = edited;
            Config.Playback = edited with { };
            return WithSaveWarning("Options updated for ReSIDfp. SIDLite playback is unchanged.", TrySaveConfig());
        }

        bool wasPlaying = Player.IsPlaying;
        string? abandoned = AbandonedExportNote();
        Player.ApplySettings(edited);
        _deferredSettings = null;
        ResetTransport();
        RenderChanged();
        Config.Playback = edited with { };
        // The new engine inherited the old mute mask. Correct it before either
        // live playback or the cache starts with the new set of chips.
        VoiceSet installed = Voices.WithChips(Player.CurrentInfo.InstalledSids);
        if (Player.HasTune && installed.Muted != Voices.Muted)
            Player.SetMutedVoices(installed.Muted);
        Voices = installed;

        // Saved before the restart and the prerender, as a load does, so neither
        // failing can leave an applied change unwritten. The bridge used to restart
        // playback inside the apply, so a failed restart read as failed settings
        // and skipped both.
        string? saveWarning = TrySaveConfig();
        string? playFailure = wasPlaying && Player.HasTune ? TryPlay() : null;
        string? prerenderFailure = Player.HasTune ? TryStartPrerender().Failure : null;

        string status = (wasPlaying && playFailure is null, saveWarning is null) switch
        {
            (true, true) => "Settings applied, saved; playback restarted.",
            (false, true) => "Settings applied and saved.",
            (true, false) => "Settings applied; playback restarted.",
            (false, false) => "Settings applied.",
        };
        string? restartNote = playFailure is null ? null : $"Playback could not restart: {playFailure}";
        return WithPrerenderNote(WithSaveWarning(Compose(abandoned, status, restartNote), saveWarning), prerenderFailure);
    }

    /// <param name="selected">The folder browser's result: null when cancelled, empty to clear the root.</param>
    public string SetHvscRoot(string? selected)
    {
        if (selected is null)
            return "HVSC root unchanged.";

        // Selecting the current folder again asks for a fresh scan, including
        // locally edited tunes whose catalogue entry is unchanged.
        bool rebuild = HvscDatabaseLocator.NormalizeExistingDirectory(selected) is string directory && Views.IsRoot(directory);
        bool shuffling = Config.PlayOrder == PlayOrders.ShuffleHvsc;
        string? saveWarning = UseHvscRoot(selected, rebuild);
        string switched = shuffling && Config.PlayOrder == PlayOrders.Folder ? " Switched to folder order." : string.Empty;
        string? activeRoot = HvscDatabaseLocator.NormalizeExistingDirectory(Config.HvscRootFolder);
        if (activeRoot is null)
            return WithSaveWarning("HVSC root cleared; local database fallback remains active." + switched, saveWarning);

        // Never "saved" next to "not saved" in the same line.
        return saveWarning is null
            ? $"HVSC root saved: {activeRoot}{switched}"
            : WithSaveWarning($"HVSC root set: {activeRoot}.{switched}", saveWarning);
    }

    internal bool FallBackToFolderOrder()
    {
        if (Config.PlayOrder != PlayOrders.ShuffleHvsc || HvscSongLengthsPath is not null)
            return false;
        Config.PlayOrder = PlayOrders.Folder;
        return true;
    }

    /// <summary>Takes the collection's databases into use and saves the root. Returns why it could not be saved, or null.</summary>
    private string? UseHvscRoot(string root, bool rebuildSearch = false)
    {
        _search?.Dispose();
        _search = null;
        HvscDatabaseIndex.Invalidate();
        _rebuildSearch = rebuildSearch;
        HvscGeneration++;
        Config.HvscRootFolder = string.IsNullOrWhiteSpace(root) ? null : root;
        FallBackToFolderOrder();

        // Reload before saving, so a save failure cannot leave the HVSC row showing
        // the new root while the song lengths and STIL text still come from the old.
        if (CurrentFile is not null && Player.HasTune)
        {
            SidTuneInfo info = Player.CurrentInfo;
            TimeSpan previous = CacheFiles.TargetLength(Hvsc, info);
            Hvsc = HvscTuneMetadata.Load(CurrentFile, info, Config.HvscRootFolder, Player.LoadedData);
            if (CacheFiles.TargetLength(Hvsc, info) != previous)
                RefreshRenderLength();
        }
        string? saveWarning = TrySaveConfig();

        // Without a tune nothing above built the new root's indexes; the first
        // load from it then would.
        if (!rebuildSearch)
            HvscDatabaseIndex.PrewarmInBackground(Config.HvscRootFolder);
        return saveWarning;
    }

    public string ReprobeRoms() => ReprobeRoms(RomLocator.Locate());

    internal string ReprobeRoms(RomSet probed)
    {
        // The emulator was handed its ROMs once, at construction. Re-probing only
        // refreshes what is displayed, so say so when the result differs instead of
        // showing KERNAL=yes for ROMs the engine never received.
        bool changed = !_activeRoms.SameContents(probed);
        Roms = probed;
        return changed
            ? $"ROM probe: {probed.Summary} from {probed.SourceDirectory} (restart to load them into the emulator)"
            : $"ROM probe: {probed.Summary} from {probed.SourceDirectory} (unchanged)";
    }

    public void Dispose()
    {
        DropSheet();
        HvscDownload.Dispose();
        _search?.Dispose();
        Player.Dispose();
    }
}
