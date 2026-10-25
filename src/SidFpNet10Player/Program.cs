using SidFpNet10Player;
using SidFpNet10Player.Config;
using SidFpNet10Player.Hvsc;
using SidFpNet10Player.Model;
using SidFpNet10Player.Text;
using SidFpNet10Player.Tui;
using static SidFpNet10Player.Tui.Screen;

// This is a full-screen TUI driven by Console.ReadKey, so it needs a real console.
// Without this guard, redirecting stdout makes Console.CursorVisible throw an
// IOException before the try below is entered, and the user gets a stack trace.
if (Console.IsOutputRedirected || Console.IsInputRedirected)
{
    Console.Error.WriteLine("SidFpNet10Player is an interactive terminal player and needs a real console.");
    Console.Error.WriteLine("Run it directly instead of redirecting stdin or stdout.");
    return 2;
}

// Restore the terminal on Ctrl+C. Without this the cursor stays hidden and the
// code page stays at 65001 in the shell the user goes back to.
System.Text.Encoding originalOutputEncoding = Console.OutputEncoding;
Console.CancelKeyPress += (_, e) =>
{
    e.Cancel = false;
    Restore(originalOutputEncoding, clear: true);
};

TrySetup();

// Cleared on the way out unless a fatal error message is on screen to be read.
bool clearOnExit = true;

string? currentFile = null;
HvscTuneMetadata hvscMetadata = HvscTuneMetadata.Empty;
string? status = null;
Exception? lastError = null;
float volume = 1.0f;

RomSet romSet = RomLocator.Locate();
(AppConfiguration appConfig, AppConfigStore.ConfigLoadResult configLoad) = AppConfigStore.Load();

// Only write on first run. Saving unconditionally meant a settings.json that was
// merely locked by an editor or a scanner got replaced with defaults, losing every
// tunable and the HVSC root with no message. This also runs before the try/finally
// that restores the terminal, so a failure here must not be fatal.
string? configWarning = configLoad switch
{
    AppConfigStore.ConfigLoadResult.Corrupt =>
        $"settings.json could not be parsed and was moved to {AppConfigStore.ConfigPath}.bad. Defaults are in use.",
    AppConfigStore.ConfigLoadResult.Unreadable =>
        $"settings.json could not be read and was left untouched. Defaults are in use for this session.",
    _ => null
};

if (configLoad == AppConfigStore.ConfigLoadResult.Missing)
{
    try
    {
        AppConfigStore.Save(appConfig);
    }
    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
    {
        configWarning = $"Settings cannot be saved to {AppConfigStore.ConfigPath}: {ex.Message}";
    }
}

string lastDirectory = ResolveInitialBrowserDirectory(appConfig);

try
{
    using var player = new SidPlayer(romSet, sampleRate: 48_000, stereo: true);
    player.SetVolume(volume);
    try
    {
        player.ApplySettings(appConfig.Playback);
        lastError = null;
        status = configWarning ?? $"Config loaded from {AppConfigStore.ConfigPath}.";
    }
    catch (Exception ex)
    {
        // A stale settings.json from an older build can contain native options that
        // the current libsidplayfp build rejects. Fall back to safe defaults instead
        // of leaving the app unusable. If defaults apply successfully, do not keep
        // showing the old exception as the active status line.
        string originalError = ex.Message;
        appConfig.Playback = new SidPlaybackSettings();
        try
        {
            AppConfigStore.Save(appConfig);
        }
        catch (Exception saveError) when (saveError is IOException or UnauthorizedAccessException)
        {
            // Recovering from a rejected config must not itself be fatal.
            configWarning = $"Settings cannot be saved to {AppConfigStore.ConfigPath}: {saveError.Message}";
        }

        try
        {
            player.ApplySettings(appConfig.Playback);
            lastError = null;
            status = $"Invalid saved config was reset to defaults. Previous error: {originalError}";
        }
        catch (Exception resetException)
        {
            lastError = resetException;
            status = "Default config also failed.";
        }
    }

    bool quit = false;
    bool dirty = true;
    // Every row position is derived from the window size, so a resize invalidates
    // the whole layout. Nothing else notices one: dirty is otherwise only set by
    // the key handler.
    int lastWindowWidth = Console.WindowWidth;
    int lastWindowHeight = Console.WindowHeight;
    // RenderMain leaves a few separator rows untouched, so returning from a
    // sub-screen needs one full clear. Clearing on every repaint instead made the
    // main screen flash on every keystroke.
    bool forceClear = true;
    TimeSpan lastTimeDrawn = TimeSpan.MinValue;
    DateTime lastDebugDrawnUtc = DateTime.MinValue;
    bool lastPlayingDrawn = false;
    AudioCacheInfo lastCacheInfo = player.CacheInfo;

    while (!quit)
    {
      // The key handler below has always been guarded. The render and poll half was
      // not, so a native failure surfacing as -200, or an IOException from a console
      // resize, exited the app through the "fatal startup error, the bridge is
      // missing" handler, which is both wrong at that point and unrecoverable.
      try
      {
        if (Console.WindowWidth != lastWindowWidth || Console.WindowHeight != lastWindowHeight)
        {
            lastWindowWidth = Console.WindowWidth;
            lastWindowHeight = Console.WindowHeight;
            forceClear = true;
            dirty = true;
        }

        if (dirty)
        {
            RenderMain(player, currentFile, romSet, hvscMetadata, appConfig, status, lastError, volume, forceClear);
            forceClear = false;
            lastTimeDrawn = player.HasTune ? player.CurrentTime : TimeSpan.Zero;
            lastPlayingDrawn = player.IsPlaying;
            dirty = false;
        }
        else if (player.HasTune)
        {
            TimeSpan currentTime = player.CurrentTime;

            if (player.IsPlaying != lastPlayingDrawn)
            {
                UpdateStateLine(player);
                lastPlayingDrawn = player.IsPlaying;
            }

            if (Math.Abs((currentTime - lastTimeDrawn).TotalMilliseconds) >= 200)
            {
                UpdateTimeLine(currentTime);
                lastTimeDrawn = currentTime;
            }

            if ((DateTime.UtcNow - lastDebugDrawnUtc).TotalMilliseconds >= 500)
            {
                UpdateAudioDebugLine(player.AudioDebug);

                AudioCacheInfo cacheInfo = player.CacheInfo;
                UpdateCacheLine(cacheInfo);

                if (lastCacheInfo.Rendering && !cacheInfo.Rendering)
                {
                    if (cacheInfo.Complete)
                    {
                        status = $"PCM/WAV render complete: {TimeFormat.ClockTenths(cacheInfo.Rendered)}. Press M for cache mode, ←/→ to seek.";
                        lastError = null;
                        dirty = true;
                    }
                    else if (cacheInfo.LastResult < 0)
                    {
                        status = null;
                        lastError = new InvalidOperationException(string.IsNullOrWhiteSpace(cacheInfo.LastError)
                            ? $"PCM/WAV render failed with result {cacheInfo.LastResult}."
                            : cacheInfo.LastError);
                        dirty = true;
                    }
                    else if (cacheInfo.LastResult > 0)
                    {
                        status = "PCM/WAV render cancelled.";
                        lastError = null;
                        dirty = true;
                    }
                }

                lastCacheInfo = cacheInfo;
                lastDebugDrawnUtc = DateTime.UtcNow;
            }
        }
      }
      catch (Exception ex)
      {
          lastError = ex;
          status = null;
          forceClear = true;
          dirty = true;
      }

        if (!Console.KeyAvailable)
        {
            Thread.Sleep(40);
            continue;
        }

        ConsoleKeyInfo key = Console.ReadKey(intercept: true);
        status = null;
        lastError = null;

        try
        {
            switch (key.Key)
            {
                case ConsoleKey.B:
                case ConsoleKey.O:
                    forceClear = true;
                    string? selected = FileBrowser.BrowseForSid(ResolveBrowserStartDirectory(currentFile, lastDirectory));
                    if (selected is not null)
                    {
                        try
                        {
                            player.CancelCacheRender();
                        }
                        catch
                        {
                            // Ignore stale cache-cancel failures while replacing the tune.
                        }

                        player.Stop();

                        // The bridge unloads the old tune before it can fail, so on a
                        // failed load nothing may keep describing the previous one.
                        try
                        {
                            player.LoadSidFile(selected);
                        }
                        catch
                        {
                            currentFile = null;
                            hvscMetadata = HvscTuneMetadata.Empty;
                            lastCacheInfo = player.CacheInfo;
                            throw;
                        }

                        currentFile = selected;
                        hvscMetadata = HvscTuneMetadata.Load(selected, player.CurrentInfo, appConfig.HvscRootFolder);
                        lastDirectory = Path.GetDirectoryName(selected) ?? lastDirectory;
                        appConfig.LastSidFile = selected;
                        appConfig.LastDirectory = lastDirectory;

                        player.Play();

                        // After Play, so a config-write failure cannot leave the tune
                        // loaded and silent.
                        try
                        {
                            AppConfigStore.Save(appConfig);
                        }
                        catch (Exception saveError) when (saveError is IOException or UnauthorizedAccessException)
                        {
                            configWarning = $"Settings cannot be saved: {saveError.Message}";
                        }

                        // Prerender to memory only. Writing a WAV on every load filled
                        // LocalAppData with tens of megabytes per tune that nothing
                        // ever read back; K is the explicit export.
                        TimeSpan targetLength = ResolveCacheTargetLength(hvscMetadata, player.CurrentInfo.CurrentSong);
                        player.StartCacheRender(targetLength, wavPath: null);
                        lastCacheInfo = player.CacheInfo;

                        status = lastCacheInfo.Complete
                            ? $"SID loaded, playing; PCM cache ready: {TimeFormat.ClockTenths(lastCacheInfo.Rendered)}. Press M for cache mode, ←/→ to seek."
                            : $"SID loaded, playing; PCM cache rendering: {TimeFormat.ClockTenths(targetLength)} target. K writes a WAV.";
                    }
                    dirty = true;
                    break;

                case ConsoleKey.C:
                    forceClear = true;
                    SidPlaybackSettings? edited = ConfigScreen.Show(player.Settings);
                    if (edited is not null)
                    {
                        bool wasPlaying = player.IsPlaying;
                        player.ApplySettings(edited);
                        appConfig.Playback = edited with { };
                        AppConfigStore.Save(appConfig);
                        status = wasPlaying
                            ? "Settings applied, saved; playback restarted."
                            : "Settings applied and saved.";
                    }
                    else
                    {
                        status = "Config unchanged.";
                    }
                    dirty = true;
                    break;

                case ConsoleKey.Spacebar:
                    if (!player.HasTune)
                    {
                        status = "Load a SID first.";
                    }
                    else if (player.IsPlaying)
                    {
                        player.Pause();
                        status = "Paused.";
                    }
                    else
                    {
                        player.Play();
                        status = "Playing.";
                    }
                    dirty = true;
                    break;

                case ConsoleKey.S:
                    if (player.HasTune)
                    {
                        player.Stop();
                        status = "Stopped and reset to tune start.";
                        dirty = true;
                    }
                    break;

                case ConsoleKey.N:
                    if (player.HasTune && player.CurrentInfo.Songs > 0)
                    {
                        int next = player.CurrentInfo.CurrentSong + 1;
                        if (next > player.CurrentInfo.Songs)
                            next = 1;
                        bool wasPlaying = player.IsPlaying;
                        player.SetSubtune(next);
                        hvscMetadata = hvscMetadata.WithSubtune(player.CurrentInfo.CurrentSong);
                        if (wasPlaying) player.Play();
                        status = $"Selected subtune {next}.";
                        dirty = true;
                    }
                    break;

                case ConsoleKey.P:
                    if (player.HasTune && player.CurrentInfo.Songs > 0)
                    {
                        int previous = player.CurrentInfo.CurrentSong - 1;
                        if (previous < 1)
                            previous = player.CurrentInfo.Songs;
                        bool wasPlaying = player.IsPlaying;
                        player.SetSubtune(previous);
                        hvscMetadata = hvscMetadata.WithSubtune(player.CurrentInfo.CurrentSong);
                        if (wasPlaying) player.Play();
                        status = $"Selected subtune {previous}.";
                        dirty = true;
                    }
                    break;

                case ConsoleKey.Add:
                case ConsoleKey.OemPlus:
                    volume = Math.Min(1.5f, volume + 0.05f);
                    player.SetVolume(volume);
                    dirty = true;
                    break;

                case ConsoleKey.Subtract:
                case ConsoleKey.OemMinus:
                    volume = Math.Max(0.0f, volume - 0.05f);
                    player.SetVolume(volume);
                    dirty = true;
                    break;

                case ConsoleKey.K:
                    if (!player.HasTune || currentFile is null)
                    {
                        status = "Load a SID first.";
                    }
                    else
                    {
                        TimeSpan targetLength = ResolveCacheTargetLength(hvscMetadata, player.CurrentInfo.CurrentSong);
                        string wavPath = BuildCacheWavPath(currentFile, player.CurrentInfo);
                        player.StartCacheRender(targetLength, wavPath);
                        lastCacheInfo = player.CacheInfo;
                        // Name the destination: it lands in LocalAppData, where nobody
                        // would think to look for it.
                        status = lastCacheInfo.Complete
                            ? $"WAV written: {wavPath}"
                            : $"Rendering {TimeFormat.ClockTenths(targetLength)} to {wavPath}";
                    }
                    dirty = true;
                    break;

                case ConsoleKey.M:
                    if (!player.HasTune)
                    {
                        status = "Load a SID first.";
                    }
                    else
                    {
                        AudioCacheInfo cache = player.CacheInfo;
                        bool enableCache = !cache.PlayingFromCache;
                        player.SetCachePlayback(enableCache);
                        status = enableCache
                            ? "Playback source: PCM cache. Use ←/→ to seek."
                            : "Playback source: live SID emulation.";
                    }
                    dirty = true;
                    break;

                case ConsoleKey.X:
                    player.CancelCacheRender();
                    lastCacheInfo = player.CacheInfo;
                    status = "PCM cache render cancelled.";
                    dirty = true;
                    break;

                case ConsoleKey.LeftArrow:
                case ConsoleKey.RightArrow:
                    if (!player.HasTune)
                    {
                        status = "Load a SID first.";
                    }
                    else
                    {
                        AudioCacheInfo cache = player.CacheInfo;
                        if (!cache.Enabled)
                        {
                            status = "Start PCM cache rendering first with K.";
                        }
                        else
                        {
                            // Enabled goes true the moment rendering starts, but the
                            // cache is empty until the first samples land and seeking
                            // into it then fails.
                            if (cache.RenderedSamples == 0)
                            {
                                status = "Still rendering. Try again in a moment.";
                            }
                            else
                            {
                                TimeSpan delta = key.Key == ConsoleKey.RightArrow ? TimeSpan.FromSeconds(5) : -TimeSpan.FromSeconds(5);

                                // Offset from where the user is actually listening.
                                // cache.Position only advances while playing FROM the
                                // cache, so during live playback it sits at zero and
                                // every seek jumped back to the start of the tune.
                                TimeSpan requested = player.CurrentTime + delta;
                                if (requested < TimeSpan.Zero)
                                    requested = TimeSpan.Zero;
                                if (cache.Rendered > TimeSpan.Zero && requested > cache.Rendered)
                                    requested = cache.Rendered;

                                bool wasPlaying = player.IsPlaying;
                                player.SetCachePlayback(true);
                                player.SeekCache(requested);
                                if (wasPlaying)
                                    player.Play();
                                status = $"Seeked PCM cache to {TimeFormat.ClockTenths(requested)}.";
                            }
                        }
                    }
                    dirty = true;
                    break;

                case ConsoleKey.I:
                    if (!player.HasTune)
                    {
                        status = "Load a SID first.";
                    }
                    else
                    {
                        forceClear = true;
                        ShowHvscInfoDialog(player.CurrentInfo, hvscMetadata);
                        status = "Returned from HVSC info.";
                    }
                    dirty = true;
                    break;

                case ConsoleKey.H:
                    string hvscStart = ResolveHvscRootBrowserStart(appConfig.HvscRootFolder, currentFile, lastDirectory);
                    forceClear = true;
                    string? newHvscRoot = FileBrowser.BrowseForDirectory(hvscStart, "HVSC root folder selector", allowClear: true);
                    if (newHvscRoot is not null)
                    {
                        appConfig.HvscRootFolder = string.IsNullOrWhiteSpace(newHvscRoot) ? null : newHvscRoot;
                        AppConfigStore.Save(appConfig);

                        if (currentFile is not null && player.HasTune)
                            hvscMetadata = HvscTuneMetadata.Load(currentFile, player.CurrentInfo, appConfig.HvscRootFolder);

                        string? activeRoot = HvscDatabaseLocator.NormalizeExistingDirectory(appConfig.HvscRootFolder);
                        status = activeRoot is null
                            ? "HVSC root cleared; local database fallback remains active."
                            : $"HVSC root saved: {activeRoot}";
                    }
                    else
                    {
                        status = "HVSC root unchanged.";
                    }
                    dirty = true;
                    break;

                case ConsoleKey.R:
                    // The emulator was handed its ROMs once, at construction. Re-probing
                    // only refreshes what is displayed, so say so when the result differs
                    // instead of showing KERNAL=yes for ROMs the engine never received.
                    RomSet probed = RomLocator.Locate();
                    bool changed = probed.Summary != romSet.Summary;
                    romSet = probed;
                    status = changed
                        ? $"ROM probe: {probed.Summary} from {probed.SourceDirectory} (restart to load them into the emulator)"
                        : $"ROM probe: {probed.Summary} from {probed.SourceDirectory} (unchanged)";
                    dirty = true;
                    break;

                case ConsoleKey.Q:
                case ConsoleKey.Escape:
                    quit = true;
                    break;
            }
        }
        catch (Exception ex)
        {
            lastError = ex;
            dirty = true;
        }
    }
}
catch (Exception ex)
{
    clearOnExit = false;
    Restore(originalOutputEncoding, clear: true);
    ConsoleTheme.WriteError("Fatal startup error:");
    Console.WriteLine(ex.Message);
    Console.WriteLine();
    Console.WriteLine("Most common cause: the native sidfpbridge library or libsidplayfp/libresidfp runtime DLLs are not beside the .NET executable.");
    Environment.ExitCode = 1;
}
finally
{
    Restore(originalOutputEncoding, clear: clearOnExit);
}

return Environment.ExitCode;

static TimeSpan ResolveCacheTargetLength(HvscTuneMetadata metadata, int currentSong)
{
    TimeSpan? fromDatabase = metadata.GetCurrentSongLength(currentSong);
    if (fromDatabase is not null && fromDatabase.Value > TimeSpan.Zero)
        return fromDatabase.Value;

    return TimeSpan.FromMinutes(3);
}

static string BuildCacheWavPath(string sidFile, SidTuneInfo info)
{
    string baseFolder = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
    if (string.IsNullOrWhiteSpace(baseFolder))
        baseFolder = Path.GetTempPath();

    string cacheFolder = Path.Combine(baseFolder, "SidFpNet10Player", "Cache");
    Directory.CreateDirectory(cacheFolder);

    // Utf8Z substitutes "-" for an empty native string, so an emptiness test never
    // fires and every tune without an MD5 shared a single cache file. Validate the
    // value instead.
    string stem = SongLengthDatabase.IsMd5(info.Md5)
        ? info.Md5
        : Path.GetFileNameWithoutExtension(sidFile);

    foreach (char c in Path.GetInvalidFileNameChars())
        stem = stem.Replace(c, '_');

    int song = info.CurrentSong <= 0 ? 1 : info.CurrentSong;
    return Path.Combine(cacheFolder, $"{stem}_song{song}.wav");
}

static string ResolveInitialBrowserDirectory(AppConfiguration config)
{
    if (!string.IsNullOrWhiteSpace(config.LastSidFile))
    {
        string? sidDirectory = Path.GetDirectoryName(config.LastSidFile);
        if (!string.IsNullOrWhiteSpace(sidDirectory) && Directory.Exists(sidDirectory))
            return sidDirectory;
    }

    if (!string.IsNullOrWhiteSpace(config.LastDirectory) && Directory.Exists(config.LastDirectory))
        return config.LastDirectory;

    return Environment.CurrentDirectory;
}

static string ResolveBrowserStartDirectory(string? currentFile, string fallbackDirectory)
{
    if (!string.IsNullOrWhiteSpace(currentFile))
    {
        string? currentDirectory = Path.GetDirectoryName(currentFile);
        if (!string.IsNullOrWhiteSpace(currentDirectory) && Directory.Exists(currentDirectory))
            return currentDirectory;
    }

    if (!string.IsNullOrWhiteSpace(fallbackDirectory) && Directory.Exists(fallbackDirectory))
        return fallbackDirectory;

    return Environment.CurrentDirectory;
}

static string ResolveHvscRootBrowserStart(string? configuredHvscRoot, string? currentFile, string fallbackDirectory)
{
    if (!string.IsNullOrWhiteSpace(configuredHvscRoot))
    {
        string? existing = HvscDatabaseLocator.NormalizeExistingDirectory(configuredHvscRoot);
        if (!string.IsNullOrWhiteSpace(existing))
            return existing;
    }

    if (!string.IsNullOrWhiteSpace(currentFile))
    {
        string? currentDirectory = Path.GetDirectoryName(currentFile);
        if (!string.IsNullOrWhiteSpace(currentDirectory) && Directory.Exists(currentDirectory))
            return currentDirectory;
    }

    if (!string.IsNullOrWhiteSpace(fallbackDirectory) && Directory.Exists(fallbackDirectory))
        return fallbackDirectory;

    return Environment.CurrentDirectory;
}

static void RenderMain(SidPlayer player, string? currentFile, RomSet romSet, HvscTuneMetadata hvscMetadata, AppConfiguration appConfig, string? status, Exception? lastError, float volume, bool clearFirst)
{
    SidTuneInfo info = player.CurrentInfo;
    if (clearFirst)
        Console.Clear();

    Banner("SidFpNet10Player - libsidplayfp + libresidfp + miniaudio");

    WritePairAt(4, "File", currentFile ?? "<none loaded>");
    WritePairAt(5, "State", player.HasTune ? (player.IsPlaying ? "Playing" : "Stopped/Paused") : "No tune");
    WritePairAt(6, "Time", TimeFormat.ClockTenths(player.HasTune ? player.CurrentTime : TimeSpan.Zero));
    WritePairAt(7, "Audio", $"{player.SampleRate} Hz, {(player.Stereo ? "stereo" : "mono")}, volume {(int)Math.Round(volume * 100)}%");
    WritePairAt(8, "Native", player.AudioDebug.ToShortString());
    WritePairAt(9, "ROMs", $"{romSet.Summary} [{romSet.SourceDirectory}]");
    WritePairAt(10, "Config", player.Settings.ToOneLineSummary());
    WritePairAt(11, "HVSC", $"{hvscMetadata.GetDatabaseSummary()} | root {FormatHvscRoot(appConfig.HvscRootFolder)}");
    WritePairAt(12, "PCM cache", player.CacheInfo.ToShortString());

    WriteAt(14, "Tune information", ConsoleColor.Cyan);
    DrawLineAt(15);

    int row = 16;
    int lastInfoRow = Math.Max(16, Console.WindowHeight - 5);
    WriteInfo(ref row, lastInfoRow, "Title", info.Title);
    WriteInfo(ref row, lastInfoRow, "Author", info.Author);
    WriteInfo(ref row, lastInfoRow, "Released", info.Released);
    WriteInfo(ref row, lastInfoRow, "Format", info.Format);
    WriteInfo(ref row, lastInfoRow, "Songs", info.Songs == 0 ? "-" : $"{info.CurrentSong}/{info.Songs} (default {info.StartSong})");
    WriteInfo(ref row, lastInfoRow, "Song length", info.Songs == 0 ? "-" : hvscMetadata.GetLengthSummary(info.CurrentSong));
    WriteInfo(ref row, lastInfoRow, "Clock", info.Clock);
    WriteInfo(ref row, lastInfoRow, "Speed", info.Speed);
    WriteInfo(ref row, lastInfoRow, "Compatibility", info.Compatibility);
    WriteInfo(ref row, lastInfoRow, "SID chips", info.SidChips == 0 ? "-" : $"{info.SidChips} declared, {info.InstalledSids} installed");
    WriteInfo(ref row, lastInfoRow, "SID model(s)", info.DescribeSidModels());
    WriteInfo(ref row, lastInfoRow, "SID base(s)", $"{ConsoleTheme.HexSidBase(info.SidBase1)}, {ConsoleTheme.HexSidBase(info.SidBase2)}, {ConsoleTheme.HexSidBase(info.SidBase3)}");
    WriteInfo(ref row, lastInfoRow, "Load/Init/Play", $"{ConsoleTheme.Hex16(info.LoadAddress)} / {ConsoleTheme.Hex16(info.InitAddress)} / {ConsoleTheme.Hex16(info.PlayAddress)}");
    WriteInfo(ref row, lastInfoRow, "Data length", info.DataFileLength == 0 ? "-" : $"file {info.DataFileLength:N0} bytes, C64 payload {info.C64DataLength:N0} bytes");
    WriteInfo(ref row, lastInfoRow, "MD5", info.Md5);

    // Floor these below the fixed block at rows 0-12. On a very short console they
    // used to land on row 12, where UpdateCacheLine overwrites them twice a second,
    // which silently destroyed the app's only error channel.
    int statusRow = Math.Max(14, Console.WindowHeight - 3);
    int keysRow = Math.Max(15, Console.WindowHeight - 2);

    if (lastError is not null)
        WriteAt(statusRow, "Status  Error: " + lastError.Message, ConsoleColor.Red);
    else if (!string.IsNullOrWhiteSpace(status))
        WriteAt(statusRow, "Status  " + status, ConsoleColor.Green);
    else
        WriteAt(statusRow, "Status  Ready.", ConsoleColor.DarkGray);

    // The full hint is 119 characters and gets clipped on an 80-column console,
    // which used to hide Q quit with no other way to discover it. Drop to a short
    // form that still ends with Q when the window cannot fit the long one.
    const string longKeys = "Keys    B/O browse Space play S stop N/P subtune +/- vol C config H root I info K cache M mode ←/→ seek X cancel Q quit";
    const string shortKeys = "Keys    B browse Space play S stop N/P subtune C config I info K cache M mode Q quit";
    WriteAt(keysRow, Console.WindowWidth >= longKeys.Length + 1 ? longKeys : shortKeys, ConsoleColor.DarkGray);
}

static void WriteInfo(ref int row, int lastInfoRow, string key, string value)
{
    if (row > lastInfoRow)
        return;

    WritePairAt(row, key, value);
    row++;
}

static void UpdateStateLine(SidPlayer player)
{
    WritePairAt(5, "State", player.HasTune ? (player.IsPlaying ? "Playing" : "Stopped/Paused") : "No tune");
}

static void UpdateTimeLine(TimeSpan time)
{
    WritePairAt(6, "Time", TimeFormat.ClockTenths(time));
}

static void UpdateAudioDebugLine(AudioDebugInfo debug)
{
    WritePairAt(8, "Native", debug.ToShortString());
}

static void UpdateCacheLine(AudioCacheInfo cache)
{
    WritePairAt(12, "PCM cache", cache.ToShortString());
}

static string FormatHvscRoot(string? path)
{
    if (string.IsNullOrWhiteSpace(path))
        return "<not set>";

    string trimmed = path.Trim();
    string? existing = HvscDatabaseLocator.NormalizeExistingDirectory(trimmed);
    return existing is null ? trimmed + " [not found]" : existing;
}


static void ShowHvscInfoDialog(SidTuneInfo info, HvscTuneMetadata metadata)
{
    List<string> lines = new();

    lines.Add("Song length database");
    lines.Add("--------------------");
    if (metadata.SongLengths is null)
    {
        if (metadata.SongLengthDatabasePath is null)
        {
            lines.Add("Songlengths.md5 was not found.");
            lines.Add("Expected location with the configured HVSC root:");
            lines.Add("  <HVSC root>/DOCUMENTS/Songlengths.md5");
        }
        else
        {
            lines.Add($"Database : {metadata.SongLengthDatabasePath}");
            lines.Add("Result   : database loaded, but this tune's MD5 was not found.");
            lines.Add($"Tune MD5 : {info.Md5}");
        }
    }
    else
    {
        TimeSpan? current = metadata.SongLengths.GetLengthForSubtune(info.CurrentSong);
        lines.Add($"Database : {metadata.SongLengths.DatabasePath}");
        lines.Add($"Matched  : {metadata.SongLengths.MatchedMd5}");
        lines.Add($"HVSC path: {metadata.SongLengths.HvscPath ?? "-"}");
        lines.Add($"Current  : subtune #{info.CurrentSong} = {(current is null ? "-" : TimeFormat.SongLength(current.Value))}");
        lines.Add($"All      : {metadata.SongLengths.FormatLengthList()}");
    }

    lines.Add(string.Empty);
    lines.Add("STIL");
    lines.Add("----");
    if (metadata.Stil is null)
    {
        if (metadata.StilDatabasePath is null)
        {
            lines.Add("STIL.txt was not found.");
            lines.Add("Expected location with the configured HVSC root:");
            lines.Add("  <HVSC root>/DOCUMENTS/STIL.txt");
        }
        else
        {
            lines.Add($"Database : {metadata.StilDatabasePath}");
            lines.Add("Result   : database loaded, but no STIL entry was found for this tune.");
        }
    }
    else
    {
        lines.Add($"Database : {metadata.Stil.DatabasePath}");
        lines.Add($"HVSC path: {metadata.Stil.HvscPath}");
        lines.Add(string.Empty);

        if (metadata.Stil.CurrentSubtuneLines.Count > 0)
        {
            lines.Add($"Current subtune #{info.CurrentSong}");
            lines.Add("----------------");
            lines.AddRange(metadata.Stil.CurrentSubtuneLines);
            lines.Add(string.Empty);
        }

        if (metadata.Stil.EntryLines.Count > 0)
        {
            lines.Add("Full STIL entry");
            lines.Add("---------------");
            lines.AddRange(metadata.Stil.EntryLines);
        }
        else
        {
            lines.Add("This tune has no STIL entry of its own.");
        }

        // For many tunes the folder comment is the only STIL text that exists.
        if (metadata.Stil.DirectoryLines.Count > 0)
        {
            lines.Add(string.Empty);
            lines.Add("Folder comment");
            lines.Add("--------------");
            lines.AddRange(metadata.Stil.DirectoryLines);
        }
    }

    ShowScrollableTextDialog("HVSC songlength / STIL information", lines);
}

static void ShowScrollableTextDialog(string title, IReadOnlyList<string> lines)
{
    int scroll = 0;

    Console.Clear();
    int lastWidth = Console.WindowWidth;
    int lastHeight = Console.WindowHeight;

    while (true)
    {
        int usableRows = Math.Max(5, Console.WindowHeight - 7);
        List<string> wrapped = WrapLines(lines, Math.Max(20, Console.WindowWidth - 2));
        scroll = Math.Clamp(scroll, 0, Math.Max(0, wrapped.Count - usableRows));

        if (Console.WindowWidth != lastWidth || Console.WindowHeight != lastHeight)
        {
            lastWidth = Console.WindowWidth;
            lastHeight = Console.WindowHeight;
            Console.Clear();
        }

        Banner(title);

        int row = 4;
        foreach (string line in wrapped.Skip(scroll).Take(usableRows))
            WriteAt(row++, line, ConsoleColor.Gray);

        WriteAt(Math.Max(0, Console.WindowHeight - 2), "Keys    ↑/↓ scroll   PgUp/PgDn page   Home/End   Esc close", ConsoleColor.DarkGray);

        ConsoleKeyInfo key = Console.ReadKey(intercept: true);
        switch (key.Key)
        {
            case ConsoleKey.UpArrow:
                scroll = Math.Max(0, scroll - 1);
                break;
            case ConsoleKey.DownArrow:
                scroll = Math.Min(Math.Max(0, wrapped.Count - usableRows), scroll + 1);
                break;
            case ConsoleKey.PageUp:
                scroll = Math.Max(0, scroll - usableRows);
                break;
            case ConsoleKey.PageDown:
                scroll = Math.Min(Math.Max(0, wrapped.Count - usableRows), scroll + usableRows);
                break;
            case ConsoleKey.Home:
                scroll = 0;
                break;
            case ConsoleKey.End:
                scroll = Math.Max(0, wrapped.Count - usableRows);
                break;
            case ConsoleKey.Escape:
            case ConsoleKey.Q:
            case ConsoleKey.I:
                return;
        }
    }
}

static List<string> WrapLines(IEnumerable<string> lines, int width)
{
    List<string> result = new();
    foreach (string line in lines)
    {
        if (string.IsNullOrEmpty(line))
        {
            result.Add(string.Empty);
            continue;
        }

        string remaining = line.Replace("\t", "    ");
        while (remaining.Length > width)
        {
            int split = remaining.LastIndexOf(' ', Math.Min(width, remaining.Length - 1), Math.Min(width, remaining.Length - 1));
            if (split <= 0)
                split = width;

            result.Add(remaining[..split].TrimEnd());
            remaining = remaining[split..].TrimStart();
        }

        result.Add(remaining);
    }

    return result;
}
