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

    // The volume as settings.json last had it, so quitting writes only a change.
    private float _savedVolume;
    private int _savedSubtune;
    private bool _browserMoved;

    // The tunes loaded, newest last and at most 100, for PgUp in the shuffle orders
    // and to keep a whole-collection shuffle from repeating itself soon.
    private readonly List<string> _history = new();

    // The rest of the folder's shuffled round, and the folder it is of.
    private Queue<string> _shuffleRound = new();
    private string? _shuffleFolder;

    /// <summary>The shuffle's dice; a seeded one in the checks.</summary>
    internal Random Dice { get; set; } = Random.Shared;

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

    /// <summary>The length of one of the tune's songs, or null when HVSC does not know it.</summary>
    public TimeSpan? LengthOf(int song) =>
        song == Player.CurrentInfo.CurrentSong ? CurrentSongLength
        : Hvsc.GetCurrentSongLength(song) is TimeSpan length && length > TimeSpan.Zero ? length : null;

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

    /// <summary>
    /// The Songlengths.md5 of the configured root, which the search reads; null
    /// without a root that holds one.
    /// </summary>
    public string? HvscSongLengthsPath => HvscCollection.ConfiguredDatabases(Config.HvscRootFolder).SongLengthsPath;

    /// <summary>The file for an HVSC path such as /MUSICIANS/H/Hubbard_Rob/Commando.sid, under the configured root.</summary>
    public string HvscFilePath(string hvscPath) =>
        Path.Combine(Config.HvscRootFolder ?? string.Empty, hvscPath.TrimStart('/').Replace('/', Path.DirectorySeparatorChar));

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
        // Startup promised to leave an unreadable file alone. Saving used to keep
        // that promise only until the first command, which then wrote this
        // session's defaults over the user's tunables and HVSC root.
        if (!_configWritable)
            return "settings.json could not be read at startup, so this session leaves it as it is.";

        try
        {
            AppConfigStore.Save(Config);
            _savedVolume = Config.Volume;
            _savedSubtune = Config.LastSubtune;
            _browserMoved = false;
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
    public string LoadTune(string path, int subtune = 0)
    {
        LoadOutcome loaded = Load(path, subtune);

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
    private LoadOutcome Load(string path, int subtune = 0, bool play = true)
    {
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
        _endHandled = false;
        _advancePending = false;

        CurrentFile = path;
        Header = null;   // until it is read below: never the last tune's
        Routine = null;
        if (Playlist.Count > 0 && Paths.IndexOf(Playlist, path) < 0)
            SetPlaylist([]);
        Remember(path);
        _firstSubtune = Math.Max(1, Player.CurrentInfo.CurrentSong);

        // Sound first. The HVSC metadata reads the song-length and STIL databases,
        // the whole of both on the first load from a collection (a tenth of a
        // second on a local disk, seconds over WSL's /mnt or a network share), and
        // playing needs none of it; only the prerender's length does. A device that
        // will not start leaves the tune loaded. Saving and the prerender still go
        // ahead, so cache mode works and a restart reopens the tune; the failure
        // used to skip both and read like a failed load.
        string? playFailure = play ? TryPlay() : null;

        Hvsc = HvscTuneMetadata.Load(path, Player.CurrentInfo, Config.HvscRootFolder);
        Header = SidHeader.Read(path);
        Routine = MusicRoutines.IdentifyFile(path);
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
        TimeSpan targetLength = CacheFiles.TargetLength(Hvsc, Player.CurrentInfo);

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
        RenderChanged();
        _firstSubtune = target;
        NoteSubtune();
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

        if (PlayOrders.IsShuffle(Config.PlayOrder))
            return delta > 0 ? StepShuffled(anchor) : StepBack();

        IReadOnlyList<string> files = Neighbours(anchor);
        (int index, bool present) = Locate(files, anchor);
        if (files.Count == 0 || (files.Count == 1 && present))
            return Playlist.Count > 0 ? "There is no other tune in the playlist." : "There is no other .sid file in this folder.";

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
        int index = Paths.IndexOf(files, file);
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

            return Directory.EnumerateFiles(folder, "*.sid", Paths.SidFiles)
                .OrderBy(Path.GetFileName, StringComparer.OrdinalIgnoreCase)
                .ToList();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return [];
        }
    }

    /// <summary>
    /// The tunes dropped together, in order; empty while the folder is what plays.
    /// The play orders treat it as they do a folder. Loading any other tune ends it.
    /// </summary>
    public IReadOnlyList<string> Playlist { get; private set; } = [];

    /// <summary>A drop of more than this is cut: it is a collection, which the shuffle over HVSC is for.</summary>
    internal const int PlaylistLimit = 10_000;

    /// <summary>What comes before and after <paramref name="file"/>: the playlist it is in, or its folder.</summary>
    private IReadOnlyList<string> Neighbours(string file) =>
        Paths.IndexOf(Playlist, file) >= 0 ? Playlist : TunesBeside(file);

    private void SetPlaylist(IReadOnlyList<string> files)
    {
        Playlist = files;
        _shuffleRound.Clear();
        _shuffleFolder = null;
    }

    /// <summary>
    /// Plays files and folders dropped on the player. One file or one folder plays
    /// on through its folder, as if picked there; anything more becomes a playlist,
    /// folders with all their subfolders.
    /// </summary>
    public string PlayDropped(IReadOnlyList<string> paths)
    {
        if (paths.Count == 1)
        {
            string? single = Directory.Exists(paths[0]) ? TunesIn(paths[0], recurse: false).FirstOrDefault() : paths[0];
            if (single is not null)
            {
                string loaded = LoadTune(single);
                SetPlaylist([]);   // also when the tune was in it
                return loaded;
            }
        }

        List<string> files = [.. paths
            .SelectMany(path => Directory.Exists(path) ? TunesIn(path, recurse: true) : [path])
            .Distinct().Take(PlaylistLimit)];
        if (files.Count == 0)
            return "There is no .sid file in there.";

        IReadOnlyList<string> before = Playlist;
        SetPlaylist(files);
        int skipped = 0;
        foreach (string file in files)
        {
            try
            {
                string loaded = LoadTune(file);
                return Compose($"Playlist of {files.Count:N0} {(files.Count == 1 ? "tune" : "tunes")}.", SkippedNote(skipped), loaded);
            }
            catch (Exception ex) when (ex is InvalidOperationException or InvalidDataException or IOException or UnauthorizedAccessException)
            {
                skipped++;
                if (skipped == MaxShuffleAttempts)
                    break;
            }
        }

        // Whatever plays still plays, with what it had around it.
        SetPlaylist(before);
        throw new InvalidOperationException("None of the dropped files would load.");
    }

    /// <summary>Plays a tune out of a list, which is what plays on after it.</summary>
    public string PlayFromList(IReadOnlyList<string> files, string file)
    {
        IReadOnlyList<string> before = Playlist;
        SetPlaylist([.. files]);
        try
        {
            return LoadTune(file);
        }
        catch
        {
            SetPlaylist(before);
            throw;
        }
    }

    private LibraryTune CurrentTune(string path) => new(Path.GetFullPath(path), Player.CurrentInfo.Title, Player.CurrentInfo.Author);

    public string ToggleFavourite()
    {
        if (CurrentFile is not string file)
            return "Load a SID first.";
        return Library.ToggleFavourite(CurrentTune(file))
            ? $"{Path.GetFileName(file)} is a favourite now."
            : $"{Path.GetFileName(file)} is no longer a favourite.";
    }

    /// <summary>Marks any tune, without loading it.</summary>
    public string ToggleFavourite(string file)
    {
        if (CurrentFile is string current && Path.GetFullPath(file) == Path.GetFullPath(current))
            return ToggleFavourite();
        FoundTune tune = TuneIndex.ReadHeader(file, file, new byte[TuneIndex.HeaderLength]);
        return Library.ToggleFavourite(new LibraryTune(Path.GetFullPath(file), tune.Title, tune.Author))
            ? $"{Path.GetFileName(file)} is a favourite now."
            : $"{Path.GetFileName(file)} is no longer a favourite.";
    }

    private HvscSearch? _search;

    /// <summary>The download or update of the collection, if one is running.</summary>
    public HvscDownload HvscDownload { get; init; } = new();

    /// <summary>Goes up when a download has changed the collection, for lists that show it.</summary>
    public int HvscGeneration { get; private set; }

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

        _search?.Dispose();
        _search = null;
        HvscGeneration++;
        string said = SetHvscRoot(outcome.Root);
        return said.Contains("not saved", StringComparison.OrdinalIgnoreCase) ? $"{outcome.Message} {said}" : outcome.Message;
    }

    /// <summary>The search over the configured collection, null without one. Its index is read from the first use on.</summary>
    public HvscSearch? Search
    {
        get
        {
            (string? songLengths, string? stil) = HvscCollection.ConfiguredDatabases(Config.HvscRootFolder);
            if (songLengths is null || Config.HvscRootFolder is not string root)
                return null;
            if (_search?.Root != root)
            {
                _search?.Dispose();
                _search = new HvscSearch(root, songLengths, stil);
            }
            _ = _search.Prepare();
            return _search;
        }
    }

    private static IEnumerable<string> TunesIn(string folder, bool recurse)
    {
        var options = new EnumerationOptions
        {
            MatchCasing = MatchCasing.CaseInsensitive,
            AttributesToSkip = 0,
            IgnoreInaccessible = true,
            RecurseSubdirectories = recurse,
        };
        return Directory.EnumerateFiles(folder, "*.sid", options).Take(PlaylistLimit)
            .OrderBy(Path.GetDirectoryName, StringComparer.OrdinalIgnoreCase)
            .ThenBy(Path.GetFileName, StringComparer.OrdinalIgnoreCase);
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
            // A shuffle never runs out of candidates, so a broken collection must
            // not keep it trying.
            foreach (string nextFile in NextFiles(current).Take(PlayOrders.IsShuffle(Config.PlayOrder) ? MaxShuffleAttempts : int.MaxValue))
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
            Player.Stop();
        return Compose(ended, SkippedNote(skipped), Config.PlayOrder == PlayOrders.Folder
            ? $"That was the last tune in the {(Playlist.Count > 0 ? "playlist" : "folder")}; stopped."
            : "No other tune would load; stopped.");
    }

    private const int MaxShuffleAttempts = 20;
    private const int MaxShuffleDraws = 1000;
    private const int HistoryLimit = 100;

    private void Remember(string path)
    {
        if (_history.Count > 0 && _history[^1] == path)
            return;

        _history.Add(path);
        if (_history.Count > HistoryLimit)
            _history.RemoveAt(0);
    }

    /// <summary>
    /// The candidates for the next file, in the play order, none of them
    /// <paramref name="current"/>: one seam for auto-advance and PgDn. In the folder
    /// orders from the current file's place in the folder, or from where it would
    /// sort when it has been deleted or renamed meanwhile, which used to read as the
    /// end of the folder and stop the session.
    /// </summary>
    private IEnumerable<string> NextFiles(string current)
    {
        switch (Config.PlayOrder)
        {
            case PlayOrders.ShuffleFolder:
                while (true)
                {
                    // A playlist's round is one round wherever its files are; SetPlaylist starts it anew.
                    string folder = Playlist.Count > 0 ? "playlist" : Path.GetDirectoryName(Path.GetFullPath(current)) ?? string.Empty;
                    if (_shuffleRound.Count == 0 || !string.Equals(_shuffleFolder, folder, StringComparison.OrdinalIgnoreCase))
                    {
                        IReadOnlyList<string> tunes = Neighbours(current);
                        int self = Paths.IndexOf(tunes, current);
                        List<string> round = tunes.Where((_, i) => i != self).ToList();
                        if (round.Count == 0)
                            yield break;
                        Shuffle(round);
                        _shuffleRound = new Queue<string>(round);
                        _shuffleFolder = folder;
                    }
                    yield return _shuffleRound.Dequeue();
                }

            case PlayOrders.ShuffleHvsc:
                if (HvscSongLengthsPath is not string songLengths)
                    yield break;
                HvscPathList list = HvscDatabaseIndex.GetPathList(songLengths);
                if (list.Count == 0)
                    yield break;

                // Bounded: with every tune listed already heard, or the rest missing
                // from the collection, no draw qualifies, and an open-ended loop
                // hung the player.
                for (int draws = 0; draws < MaxShuffleDraws; draws++)
                {
                    string file = HvscFilePath(list[Dice.Next(list.Count)]);
                    if (File.Exists(file) && !_history.Contains(file))
                        yield return file;
                }
                break;

            default:
                IReadOnlyList<string> files = Neighbours(current);
                (int index, bool present) = Locate(files, current);
                for (int i = present ? index + 1 : index; i < files.Count; i++)
                    yield return files[i];
                if (Config.PlayOrder == PlayOrders.FolderLoop)
                {
                    for (int i = 0; i < Math.Min(index, files.Count); i++)
                        yield return files[i];

                    // Last, so a folder of one tune loops as well.
                    if (present)
                        yield return files[index];
                }
                break;
        }
    }

    private void Shuffle(List<string> items)
    {
        for (int i = items.Count - 1; i > 0; i--)
        {
            int j = Dice.Next(i + 1);
            (items[i], items[j]) = (items[j], items[i]);
        }
    }

    /// <summary>PgDn in a shuffle order: the next one, a failed load being answered like any other.</summary>
    private string StepShuffled(string anchor)
    {
        foreach (string next in NextFiles(anchor).Take(1))
            return LoadTune(next);

        return "There is no other tune to shuffle to.";
    }

    /// <summary>PgUp in a shuffle order: the tune before this one.</summary>
    private string StepBack()
    {
        if (_history.Count < 2)
            return "There is no earlier tune to go back to.";

        _history.RemoveAt(_history.Count - 1);
        string previous = _history[^1];
        _history.RemoveAt(_history.Count - 1);   // Load puts it back
        return LoadTune(previous);
    }

    /// <summary>Z: the next play order; the one over all of HVSC only with a collection to draw from.</summary>
    public string CyclePlayOrder()
    {
        Config.PlayOrder = Config.PlayOrder switch
        {
            PlayOrders.Folder => PlayOrders.FolderLoop,
            PlayOrders.FolderLoop => PlayOrders.ShuffleFolder,
            PlayOrders.ShuffleFolder when HvscSongLengthsPath is not null => PlayOrders.ShuffleHvsc,
            _ => PlayOrders.Folder,
        };
        return WithSaveWarning(PlayOrders.Describe(Config.PlayOrder), TrySaveConfig());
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
        AudioCacheInfo cache = RenderBaseline ?? Player.CacheInfo;
        bool later = cache.PlayingFromCache && cache.Rendered < cache.Position;
        return WithPrerenderNote(Compose(abandoned, voices.Describe(), later ? "Heard once the PCM cache is rendered up to here." : null), failure);
    }

    public string ToggleVoice(Voice voice) => SetVoices(Voices.Toggle(voice));
    public string SoloVoice(Voice voice) => SetVoices(Voices.Solo(voice));
    public string AllVoices() => SetVoices(Voices with { Muted = 0 });

    public string ExportWav()
    {
        if (CurrentFile is null)
            return "Load a SID first.";

        TimeSpan targetLength = CacheFiles.TargetLength(Hvsc, Player.CurrentInfo);
        string folder = CacheFiles.DefaultFolder;
        Directory.CreateDirectory(folder);
        string wavPath = CacheFiles.WavPathFor(CurrentFile, Player.CurrentInfo, folder, Voices);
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

        if (RestartIdlePrerender(cache, needed: null) is string restarted)
            return restarted + " M works in a moment.";

        // Enabled goes true the moment rendering starts, but the cache is empty
        // until the first samples land, and switching to it then failed.
        if (cache.RenderedSamples == 0)
            return "Still rendering. Try again in a moment.";

        // Continue from what is being heard: the cursor stays wherever the last
        // cache playback left it, 0:00 after every load, so the switch used to
        // restart the tune. The bridge switches between two device blocks at the
        // very sample being played, and the cache holds the same samples as the
        // live stream, from the same power-on delay. Seeking to the heard time in
        // milliseconds and switching after it repeated or skipped whatever the
        // device played in between.
        try
        {
            Player.TakeOverCache();
        }
        catch (InvalidOperationException ex)
        {
            // Rendered too little so far, right after a load on a slow machine; or
            // the cache ends before what is being heard and renders no further, as
            // a tune without a known length plays on past its three minutes. The
            // bridge's text says which, and only the first is worth a retry.
            return ex.Message;
        }

        return $"Playback source: PCM cache at {TimeFormat.ClockTenths(Player.CacheInfo.Position)}. Use ←/→ to seek.";
    }

    /// <summary>The file a WAV export is being written to, or null when none is.</summary>
    public string? ExportInProgress
    {
        get
        {
            AudioCacheInfo cache = Player.CacheInfo;
            return cache.Rendering && cache.WavPath.Length > 0 ? Path.GetFileName(cache.WavPath) : null;
        }
    }

    /// <summary>Writes the volume if it changed since the last save; for quitting.</summary>
    public void SaveVolume()
    {
        if (_savedVolume != Volume || _browserMoved)
            TrySaveConfig();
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

        _settingsChangedUtc = null;
        return _savedVolume != Volume || _savedSubtune != Config.LastSubtune || _browserMoved ? TrySaveConfig() : null;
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

    /// <summary>
    /// Starts the prerender again when there is no cache for a seek or for M: after
    /// X, or a render that failed or never started, or one cancelled short of
    /// <paramref name="needed"/>. They answered "Start PCM cache rendering first
    /// with K", but K is the WAV export, which writes a file. Never while the cache
    /// plays: a new render swaps its samples out. Null when nothing was started.
    /// </summary>
    private string? RestartIdlePrerender(AudioCacheInfo cache, TimeSpan? needed)
    {
        if (cache.Rendering || cache.Complete || cache.PlayingFromCache)
            return null;
        if (cache.RenderedSamples > 0 && (needed is null || needed.Value <= cache.Rendered))
            return null;

        string? failure = TryStartPrerender().Failure;
        return failure is null ? "Rendering the PCM cache again." : $"PCM cache not started: {failure}";
    }

    public string CancelRender()
    {
        // The bridge cancels only the worker and leaves the playback source alone,
        // so a key press with nothing running changes nothing and says so.
        if (!Player.CacheInfo.Rendering)
        {
            if (!HvscDownload.Running)
                return "No PCM cache render is running.";
            HvscDownload.Cancel();
            return "Cancelling the HVSC download.";
        }

        RenderChanged();
        Player.CancelCacheRender();
        return "PCM cache render cancelled. ←/→ or M render it again.";
    }

    /// <summary>Seeks <paramref name="steps"/> times 5 s, ←/→.</summary>
    public string Seek(int steps) => Seek(steps * SeekStep);

    /// <summary>Seeks the PCM cache by <paramref name="delta"/> from the position heard.</summary>
    public string Seek(TimeSpan delta)
    {
        AudioCacheInfo cache = Player.CacheInfo;

        // Offset from where the user is actually listening. cache.Position only
        // advances while playing FROM the cache, so during live playback it sits at
        // zero and every seek jumped back to the start of the tune.
        TimeSpan requested = Player.CurrentTime + delta;
        if (requested < TimeSpan.Zero)
            requested = TimeSpan.Zero;

        if (RestartIdlePrerender(cache, requested) is string restarted)
            return restarted + " Seeking works once it has rendered that far.";

        // Enabled goes true the moment rendering starts, but the cache is empty
        // until the first samples land and seeking into it then fails.
        if (cache.RenderedSamples == 0)
            return "Still rendering. Try again in a moment.";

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
        Voices = Voices with { Chips = Player.CurrentInfo.InstalledSids };   // a second address adds a chip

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

        Config.HvscRootFolder = string.IsNullOrWhiteSpace(selected) ? null : selected;

        // Reload before saving, so a save failure cannot leave the HVSC row showing
        // the new root while the song lengths and STIL text still come from the old.
        if (CurrentFile is not null && Player.HasTune)
            Hvsc = HvscTuneMetadata.Load(CurrentFile, Player.CurrentInfo, Config.HvscRootFolder);

        string? activeRoot = HvscDatabaseLocator.NormalizeExistingDirectory(Config.HvscRootFolder);
        string? saveWarning = TrySaveConfig();

        // Without a tune nothing above built the new root's indexes; the first
        // load from it then would.
        HvscDatabaseIndex.PrewarmInBackground(Config.HvscRootFolder);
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

    public void Dispose()
    {
        HvscDownload.Dispose();
        _search?.Dispose();
        Player.Dispose();
    }
}
