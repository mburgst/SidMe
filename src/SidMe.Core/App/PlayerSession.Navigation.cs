using SidMe.Config;

namespace SidMe.App;

internal sealed partial class PlayerSession
{
    // One draw may contain hundreds of invalid files before its history
    // fallback. Keep its exact position and give the UI a turn between batches.
    private const int AttemptsPerPoll = 20;
    private PendingFiles? _pendingFiles;
    private bool _recheckEnd;
    private bool RecheckingEnd => _recheckEnd && AutoAdvance && CurrentSongLength is not null;
    internal bool HasPendingFiles => _pendingFiles is not null || RecheckingEnd;
    public long DropGeneration { get; private set; }

    private sealed class PendingFiles(IEnumerable<string?> files, string? ended = null, IReadOnlyList<string>? playlist = null,
        bool goingBack = false) : IDisposable
    {
        public IEnumerator<string?> Candidates { get; } = files.GetEnumerator();
        public string? Ended { get; } = ended;
        public IReadOnlyList<string>? Playlist { get; } = playlist;
        public bool GoingBack { get; } = goingBack;
        public int Skipped { get; set; }
        public void Dispose() => Candidates.Dispose();
    }

    private void InvalidateDraw()
    {
        // A drop (including a single folder) already has an explicit order.
        // It does not depend on either the shuffle mode or the HVSC root.
        if (_pendingFiles?.Playlist is null)
            CancelPendingFiles(reconsiderEnd: true);
    }

    private void CancelPendingFiles(bool reconsiderEnd = false)
    {
        // A new order or catalogue invalidates the draw, not the fact that
        // the tune ended. Poll checks the current length before trying again.
        // Explicit cancellation, pause, stop and a successful load clear it.
        _recheckEnd = reconsiderEnd && (_recheckEnd || _pendingFiles?.Ended is not null);
        _pendingFiles?.Dispose();
        _pendingFiles = null;
    }

    private string OpenNext(PendingFiles request)
    {
        // Detach before Load: a successful load cancels any older request.
        _pendingFiles = null;
        try
        {
            for (int attempts = 0; ; attempts++)
            {
                if (attempts == AttemptsPerPoll)
                {
                    _pendingFiles = request;
                    return Compose(request.Ended, SkippedNote(request.Skipped), "Checking more files. X cancels.");
                }
                if (!request.Candidates.MoveNext())
                    break;
                if (request.Candidates.Current is not string file)
                    continue;
                LoadOutcome loaded;
                try
                {
                    loaded = Load(file, goingBack: request.GoingBack, playlist: request.Playlist);
                }
                catch (Exception ex) when (ex is InvalidOperationException or InvalidDataException or IOException or UnauthorizedAccessException)
                {
                    request.Skipped++;
                    continue;
                }

                string? skipped = SkippedNote(request.Skipped);
                if (request.Ended is not null)
                    return Compose(request.Ended, skipped, $"Now {Path.GetFileName(file)}.",
                        loaded.PlayFailure is null ? null : $"It could not start: {loaded.PlayFailure}",
                        loaded.PrerenderFailure is null ? null : $"PCM cache not started: {loaded.PrerenderFailure}",
                        SaveNote(loaded.SaveWarning));

                if (request.Playlist is not null)
                    DropGeneration++;
                string? list = request.Playlist is { Count: > 0 } entries
                    ? $"Playlist of {entries.Count:N0} {(entries.Count == 1 ? "tune" : "tunes")}." : null;
                return Compose(list, skipped, DescribeLoad(loaded));
            }

            if (request.Playlist is not null)
                throw new InvalidOperationException("None of the dropped files would load.");
            if (request.GoingBack)
                return Compose(SkippedNote(request.Skipped), "There is no earlier tune to go back to.");
            if (request.Ended is null)
                return Compose(SkippedNote(request.Skipped), "There is no other tune to shuffle to.");

            if (HasTune)
                Stop();
            return Compose(request.Ended, SkippedNote(request.Skipped), Config.PlayOrder == PlayOrders.Folder
                ? $"That was the last tune in the {(Playlist.Count > 0 ? "playlist" : "folder")}; stopped."
                : "No other tune would load; stopped.");
        }
        finally
        {
            if (_pendingFiles is null)
                request.Dispose();
        }
    }
}
