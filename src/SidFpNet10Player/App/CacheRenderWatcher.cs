using SidFpNet10Player.Model;
using SidFpNet10Player.Text;

namespace SidFpNet10Player.App;

/// <summary>Notices when a PCM cache render that was running has stopped by itself.</summary>
internal sealed class CacheRenderWatcher
{
    private AudioCacheInfo _last = AudioCacheInfo.Empty;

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

        if (now.Complete)
        {
            // Name the file when the render was an export: K's own message gave the
            // path, and replacing it with a generic "render complete" a few seconds
            // later lost the only place it was shown.
            return string.IsNullOrWhiteSpace(now.WavPath)
                ? $"PCM/WAV render complete: {TimeFormat.ClockTenths(now.Rendered)}. Press M for cache mode, ←/→ to seek."
                : $"WAV written: {now.WavPath} ({TimeFormat.ClockTenths(now.Rendered)}). Press M for cache mode, ←/→ to seek.";
        }

        return null;
    }
}
