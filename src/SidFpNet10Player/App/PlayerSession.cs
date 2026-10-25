using SidFpNet10Player.Config;
using SidFpNet10Player.Hvsc;
using SidFpNet10Player.Model;
using SidFpNet10Player.Text;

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

    private string _lastDirectory;

    public PlayerSession(SidPlayer player, AppConfiguration config, RomSet roms)
    {
        Player = player;
        Config = config;
        Roms = roms;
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
        // No managed Stop or cache cancel first: the bridge's load already cancels
        // the render, clears the cache and stops the device, and the extra Stop also
        // reset the old tune's engine, which could fail and then block every load.
        try
        {
            Player.LoadSidFile(path);
        }
        catch
        {
            // SidPlayer refreshes its tune info either way. A failure on the managed
            // side (missing, unreadable or oversized file) never reached the bridge
            // and the old tune is still loaded and playing; only a bridge failure
            // has unloaded it, and its render with it. Describe whichever is true.
            if (!Player.HasTune)
            {
                CurrentFile = null;
                Hvsc = HvscTuneMetadata.Empty;
                RenderChanged();
            }
            throw;
        }

        RenderChanged();

        CurrentFile = path;
        Hvsc = HvscTuneMetadata.Load(path, Player.CurrentInfo, Config.HvscRootFolder);
        _lastDirectory = Path.GetDirectoryName(path) ?? _lastDirectory;
        Config.LastSidFile = path;
        Config.LastDirectory = _lastDirectory;

        Player.Play();

        // After Play, so a config-write failure cannot leave the tune loaded and silent.
        string? saveWarning = TrySaveConfig();

        (TimeSpan targetLength, string? prerenderFailure) = TryStartPrerender();
        if (prerenderFailure is not null)
            return WithSaveWarning($"SID loaded, playing; PCM cache not started: {prerenderFailure}", saveWarning);

        AudioCacheInfo cache = RenderBaseline ?? Player.CacheInfo;
        return WithSaveWarning(cache.Complete
            ? $"SID loaded, playing; PCM cache ready: {TimeFormat.ClockTenths(cache.Rendered)}. Press M for cache mode, ←/→ to seek."
            : $"SID loaded, playing; PCM cache rendering: {TimeFormat.ClockTenths(targetLength)} target. K writes a WAV.",
            saveWarning);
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
        Player.SetSubtune(target);
        RenderChanged();
        Hvsc = Hvsc.WithSubtune(Player.CurrentInfo.CurrentSong);
        if (wasPlaying)
            Player.Play();

        return WithPrerenderNote($"Selected subtune {target}.", TryStartPrerender().Failure);
    }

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
        // to look for it.
        return cache.Complete
            ? $"WAV written: {wavPath}"
            : $"Rendering {TimeFormat.ClockTenths(targetLength)} to {wavPath}";
    }

    public string ToggleCacheSource()
    {
        bool enableCache = !Player.CacheInfo.PlayingFromCache;
        Player.SetCachePlayback(enableCache);
        return enableCache
            ? "Playback source: PCM cache. Use ←/→ to seek."
            : "Playback source: live SID emulation.";
    }

    public string CancelRender()
    {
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

        bool wasPlaying = Player.IsPlaying;
        Player.SetCachePlayback(true);
        Player.SeekCache(requested);
        if (wasPlaying)
            Player.Play();

        return $"Seeked PCM cache to {TimeFormat.ClockTenths(requested)}.";
    }

    /// <param name="edited">The config screen's result: null when nothing changed.</param>
    public string ApplySettings(SidPlaybackSettings? edited)
    {
        if (edited is null)
            return "Config unchanged.";

        bool wasPlaying = Player.IsPlaying;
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
        return WithPrerenderNote(WithSaveWarning(status, saveWarning), prerenderFailure);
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
