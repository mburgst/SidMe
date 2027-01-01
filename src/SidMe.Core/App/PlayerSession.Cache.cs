using SidMe.Model;
using SidMe.Text;

namespace SidMe.App;

/// <summary>The PCM cache: the prerender behind every tune, seeking and playing in it, and the WAV export.</summary>
internal sealed partial class PlayerSession
{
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
    private bool _resizeAfterExport;
    private (long Generation, AudioCacheInfo Cache, string? Cancellation)? _replacedRender;

    // A command may replace a finished export before the next status refresh.
    // Keep that snapshot even when a failed rename cleared the destination.
    // A rejected command leaves the same generation for the normal watcher.
    private AudioCacheInfo BeforeCacheChange()
    {
        AudioCacheInfo cache = Player.CacheInfo;
        _replacedRender = (RenderGeneration, cache, null);
        return cache;
    }

    internal (AudioCacheInfo Cache, string? Cancellation)? ReplacedRender(long generation) =>
        generation != RenderGeneration && _replacedRender is { } old && old.Generation == generation
            ? (old.Cache, old.Cancellation) : null;

    private void RenderChanged(AudioCacheInfo? state = null)
    {
        _resizeAfterExport = false;
        RenderGeneration++;
        RenderBaseline = state;
    }

    // Track the generation at the last observation. Do not cancel early:
    // a rejected SID or setting must leave its predecessor running.
    private void RememberExport()
    {
        // A failed engine load can leave no tune. A later candidate in
        // the same command must keep the previous tune's terminal result.
        if (HasTune)
            BeforeCacheChange();
    }

    // Called after the old worker has been joined. Hand success or failure
    // to the normal result watcher. Only a genuine cancel belongs in the
    // command text. A rejected load has no such text, so the watcher
    // must report that cancellation alongside the error or next pick.
    private string? AbandonedExportNote(bool deferCancellation = false)
    {
        if (_replacedRender is not { Cache: { Rendering: true, WavPath.Length: > 0 } before } old)
            return null;
        AudioCacheInfo final = Player.LastExport(before.WavPath);
        string? cancellation = final.LastResult > 0
            ? $"The WAV export to {Path.GetFileName(before.WavPath)} was cancelled."
            : null;
        _replacedRender = (old.Generation, final, deferCancellation ? cancellation : null);
        return deferCancellation ? null : cancellation;
    }

    /// <summary>How the WAV export that auto-advance waited for ended, or null.</summary>
    private static string? ExportOutcome(AudioCacheInfo cache) =>
        cache.LastResult < 0 ? $"WAV export failed: {(cache.LastError.Length > 0 ? cache.LastError.TrimEnd('.') : $"result {cache.LastResult}")}."
        : cache.LastResult > 0 ? "WAV export cancelled."
        : cache.WavPath.Length > 0 ? $"WAV written: {cache.WavPath}."
        : null;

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

    // At an old cache boundary the device can already be idle. An explicit
    // pause must still be able to withdraw the request to carry on.
    public bool PlaybackRequested => Player.IsPlaying || WaitingForExtension;
    private bool WaitingForExtension => _wasPlaying && AtExtensionBoundary;
    private bool AtExtensionBoundary => _resizeAfterExport && AtShorterCacheEnd;
    private bool AtShorterCacheEnd => HasTune
        && Player.CacheInfo is { PlayingFromCache: true } cache
        && cache.Position == cache.Total && cache.Total < CacheFiles.TargetLength(Hvsc, Player.CurrentInfo);

    // A different collection can supply a different length for the same
    // external SID. Let an existing WAV finish against its original length.
    private string? RefreshRenderLength(bool held = false)
    {
        // Poll may already have handed playback to auto-advance while
        // waiting for the WAV. The new duration moves the end forward.
        // Carry that request into the extension, even if the export just
        // finished. Pause and Stop both withdraw the pending advance.
        if (_advancePending && AutoAdvance && AtShorterCacheEnd)
        {
            _advancePending = false;
            _wasPlaying = true;
            _resizeAfterExport = true;
        }
        if (BeforeCacheChange() is { Rendering: true, WavPath.Length: > 0 })
        {
            _resizeAfterExport = true;
            return null;
        }
        if (RestartMix(held, out string? warning) is string error)
            throw new InvalidOperationException($"PCM cache not started: {error}");
        return warning;
    }

    private string? RestartMix() => RestartMix(false, out _);

    private string? RestartMix(bool held, out string? warning)
    {
        warning = null;
        // A length change may also arrive after the final PCM block but
        // before Poll, without an export or just after it finished.
        AudioCacheInfo? old = _wasPlaying ? Player.CacheInfo : null;
        string? failure = TryStartPrerender().Failure;
        RestartComparison();
        // Check the cursor after the switch, so reaching the old boundary
        // between reading the cache and starting its replacement is safe too.
        if (failure is null && old is { PlayingFromCache: true } && !Player.IsPlaying
            && (held || Player.CurrentTime == old.Total) && Player.CurrentTime < Player.CacheInfo.Total)
            warning = StartRequestedPlayback();
        return failure;
    }

    private string? FinishDeferredResize(out AudioCacheInfo? previous)
    {
        previous = null;
        if (!_resizeAfterExport || !HasTune || Player.CacheInfo is not { Rendering: false } cache)
            return null;
        previous = cache;
        return SaveNote(RefreshRenderLength());
    }

    public string ExportWav()
    {
        if (CurrentFile is null)
            return "Load a SID first.";
        if (_resizeAfterExport && ExportInProgress is string writing)
            return $"Still writing {writing}. The new song length takes effect afterwards.";

        // A new export belongs to the current file, even if a shuffle or a
        // drop yielded between batches. Let auto-advance wait for the export.
        if (_pendingFiles?.Ended is not null || RecheckingEnd)
        {
            _endHandled = false;
            _advancePending = true;
        }
        CancelPendingFiles();
        BeforeCacheChange();
        FinishDeferredResize(out _);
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
                : $"Rendering {TimeFormat.Duration(cache.Total)} to {wavPath}";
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
            bool resume = WaitingForExtension;
            Player.SetCachePlayback(false);
            string? warning = resume && !Player.IsPlaying ? StartRequestedPlayback() : null;
            // M can arrive just after the last PCM block and before Poll.
            // That natural end must not be reported as a live engine error.
            SyncPlaybackState();
            CancelPendingSwitch();
            // The live engine stands still while the cache plays and cannot seek,
            // so it carries on from where it was when the cache took over. Say so,
            // or the jump sounds like a fault.
            return WithSaveWarning($"Playback source: live SID emulation, resuming at {TimeFormat.Position(Player.CurrentTime, CurrentSongLength)}.", warning);
        }

        if (RestartIdlePrerender(cache, needed: null) is string restarted)
            return restarted;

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

        return $"Playback source: PCM cache at {TimeFormat.Position(Player.CacheInfo.Position, cache.Total)}. Use ←/→ to seek.";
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

    /// <summary>
    /// Starts a missing render or restarts one cancelled short of
    /// <paramref name="needed"/>. The bridge keeps the audible prefix while
    /// rebuilding the engine state. A failed render can only play its prefix.
    /// </summary>
    private string? RestartIdlePrerender(AudioCacheInfo cache, TimeSpan? needed)
    {
        if (cache.Rendering || cache.Complete || (_compared is not null && Player.CompareInfo.HeardOther))
            return null;
        // A failed emulation may have a playable prefix. Neither M nor
        // a seek beyond it can make the same failing job go any further.
        if (cache.LastResult < 0)
        {
            if (cache.RenderedSamples == 0)
                return $"No PCM audio was rendered. {cache.LastError}";
            return (needed ?? Player.CurrentTime) < cache.Rendered ? null
                : $"PCM rendering stopped at {TimeFormat.Duration(cache.Rendered)}. Seek back to play the rendered part.";
        }
        if (cache.RenderedSamples > 0 && needed is TimeSpan position && position < cache.Rendered)
            return null;

        string? failure = TryStartPrerender().Failure;
        if (failure is not null)
            return $"PCM cache not started: {failure}";
        return needed is null ? "Rendering the PCM cache again. M works in a moment."
            : "Rendering the PCM cache again. Seeking works once it has rendered that far.";
    }

    /// <summary>X ends a comparison first, then a download, then an export or the automatic render.</summary>
    public string CancelRender()
    {
        if (HasPendingFiles)
        {
            CancelPendingFiles();
            return "File selection cancelled.";
        }
        if (Compared is not null)
            return EndCompare();
        if (!HvscDownload.Running)
            return CancelCacheRender();

        HvscDownload.Cancel();
        return "Cancelling the HVSC download.";
    }

    /// <summary>The cache button always acts on the render, even during a comparison.</summary>
    public string CancelCacheRender()
    {
        // A key press with nothing running changes nothing and says so.
        AudioCacheInfo before = Player.CacheInfo;
        if (!before.Rendering)
            return "No PCM cache render is running.";

        bool held = Player.CancelAndCheckForPause();
        AudioCacheInfo cache = Player.CacheInfo;
        // A cancelled A cannot catch up with B. Withdraw the pending
        // return (including a deferred end or draft) before the next poll.
        // A late cancellation of just the WAV leaves a complete A usable.
        if (IsReturnPending && cache is { Complete: false, LastResult: > 0 })
            CancelPendingSwitch();
        bool finished = before.WavPath.Length > 0 && cache.LastResult <= 0;
        if (finished)
            _replacedRender = (RenderGeneration, cache, null);
        if (_resizeAfterExport)
        {
            string note = finished ? "Rendering the new song length." : "WAV export cancelled. Rendering the new song length.";
            return WithSaveWarning(note, RefreshRenderLength(held));
        }
        RenderChanged();
        if (finished)
            return "The WAV export had already ended.";
        // X may land after the last block but before Poll has moved the
        // playback request to _advancePending. Do not turn that end into
        // an explicit pause. A real Pause or Stop clears both requests.
        if (held && cache.Position == cache.Total && (_wasPlaying || _advancePending)
            && AutoAdvance && CurrentSongLength is TimeSpan length && cache.Position >= length)
            return before.WavPath.Length > 0
                ? "WAV export cancelled. Moving on at the end of the song."
                : "PCM cache render cancelled. Moving on at the end of the song.";
        if (held)
            SyncPlaybackState();
        if (cache.Complete)
            return before.WavPath.Length > 0 ? "PCM cache ready. WAV export cancelled." : "PCM cache ready.";
        if (held && cache.Position == cache.Total)
            return "PCM cache render cancelled at the end. Space renders the new mix and plays it from the start.";
        if (held)
            return "PCM cache render cancelled. Paused at the same position. Space renders the new mix and resumes here.";
        if (Player.CompareInfo.HeardOther)
            return "A's render was cancelled. B stays selected. Switch to A or press K to render A again.";
        if (cache.PlayingFromCache)
            return "PCM cache render cancelled. Seek past the rendered part or press K to render it again.";
        return "PCM cache render cancelled. ←/→ or M render it again.";
    }

    private string StoppedCacheMessage(AudioCacheInfo cache)
    {
        // The position follows the selected mix, but CacheInfo's render
        // fields always describe A. Mirror the bridge's rewindIfFinished
        // for the mix Space will actually play.
        CompareInfo? b = _compared is not null && Player.CompareInfo is { HeardOther: true } other ? other : null;
        var position = cache.Position;
        bool complete = b?.Complete ?? cache.Complete;
        bool rendering = b?.Rendering ?? cache.Rendering;
        var rendered = b?.Rendered ?? cache.Rendered;
        if (!complete && !rendering && position >= rendered && position < cache.Total)
        {
            string retry = b is null
                ? cache.LastResult < 0 ? "Seek back to play the rendered part." : "Seek past it to render again."
                : cache is { Rendering: false, Complete: false, LastResult: < 0 } && cache.Rendered < position
                    ? ReturnToAHelp
                    : "X returns to A.";
            return $"Reached the end of the rendered part at {TimeFormat.Duration(position)}. Space replays this part. {retry}";
        }
        if (position < cache.Total && (!complete || position < rendered))
            return $"Paused at {TimeFormat.Position(position, cache.Total)}. Space continues from here.";
        string end = $"Reached the end of the PCM cache at {TimeFormat.Duration(position)}. Space plays it again.";
        return b is not null && cache is { Rendering: false, Complete: false, LastResult: < 0 }
            ? $"{end} {ReturnToAHelp}" : end;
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
        TimeSpan current = Player.CurrentTime;
        TimeSpan requested = current + delta;
        if (requested < TimeSpan.Zero)
            requested = TimeSpan.Zero;

        if (RestartIdlePrerender(cache, requested) is string restarted)
            return restarted;

        // Render progress describes A's new samples only. B may be playing, or
        // the previous voice mix may still be available while A catches up.
        // The bridge knows which buffer is heard and how far it can seek.
        if (!cache.PlayingFromCache)
        {
            // After live has outlasted the cache, even a backward jump
            // may land beyond its last frame. Do not select an exhausted
            // cache and thereby stop playback. Seeking to the end from
            // inside the available range is still deliberate.
            if (cache.RenderedSamples == 0 || (current >= cache.Rendered && requested >= cache.Rendered))
                return cache.Rendering ? "Still rendering. Try again in a moment."
                    : $"The PCM cache ends at {TimeFormat.Duration(cache.Rendered)}. Staying live.";
        }

        bool resume = WaitingForExtension;
        // Positioned before switching, so the first buffer comes from the target.
        // No Play() afterwards. A running device switches to the cache by itself,
        // and play() rewinds a cache that is at its end, so a seek that reached the
        // end of the song started it over from 0:00. Landing there now ends the
        // stream as playing through to it would, and auto-advance takes over.
        Player.SeekCache(requested);
        AudioCacheInfo after = Player.CacheInfo;
        TimeSpan reached = after.Position;
        Player.SetCachePlayback(true);
        // A refused seek leaves the current selection and media keys intact.
        CancelPendingFiles();
        string? warning = resume && reached < after.Total ? StartRequestedPlayback() : null;

        bool catchingUp = _compared is not null && Player.CompareInfo is { HeardOther: true } other
            ? other.Rendering && reached > other.Rendered
            : after.Rendering && reached > after.Rendered;
        string message = $"Seeked PCM cache to {TimeFormat.Position(reached, after.Total)}.";
        return WithSaveWarning(catchingUp ? message + " The new mix is still rendering." : message, warning);
    }
}
