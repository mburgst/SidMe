using SidMe.Model;
using SidMe.Text;

namespace SidMe.App;

/// <summary>Notices when a PCM cache render that was running has stopped by itself.</summary>
internal sealed class CacheRenderWatcher
{
    private AudioCacheInfo _last = AudioCacheInfo.Empty;

    // A failed write clears the WAV path in the final snapshot.
    internal bool WatchingExport => _last.Rendering && _last.WavPath.Length > 0;

    /// <summary>
    /// Takes a fresh state as the baseline without reporting anything. Called after
    /// a command that started, cancelled or replaced a render, so that render is
    /// not reported as finishing on its own, and after no other command.
    /// </summary>
    public void Reset(AudioCacheInfo now) => _last = now;

    /// <summary>
    /// Compares with the previous observation. Returns a status message when a
    /// render finished or was cancelled, throws nothing, and reports a failure
    /// through <paramref name="failure"/>. Null when nothing ended.
    /// </summary>
    public string? Observe(AudioCacheInfo now, out Exception? failure)
    {
        failure = null;
        AudioCacheInfo previous = _last;
        _last = now;

        if (!previous.Rendering || now.Rendering)
            return null;

        // The result first: exporting a cache that was already complete leaves it
        // complete whatever happens to the file, so Complete alone would report a
        // failed or cancelled export as written.
        if (now.LastResult < 0)
        {
            failure = new InvalidOperationException(string.IsNullOrWhiteSpace(now.LastError)
                ? $"PCM/WAV render failed with result {now.LastResult}."
                : now.LastError);
            return null;
        }

        if (now.LastResult > 0)
            return "PCM/WAV render cancelled.";

        // Only an export is news. Every load, subtune change, settings change and
        // auto-advance starts a prerender, and its completion replaced, half a
        // minute later, the message that said why the tune had changed, which file
        // was skipped or why one crashed. The PCM cache row shows it complete.
        // An export names its file: K's own message gave the path, and this is
        // the only other place it is shown.
        if (now.Complete && !string.IsNullOrWhiteSpace(now.WavPath))
            return $"WAV written: {now.WavPath} ({TimeFormat.Duration(now.Rendered)}).";

        return null;
    }
}
