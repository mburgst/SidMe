using SidMe.Config;

namespace SidMe.App;

internal sealed partial class PlayerSession
{
    // One draw may contain hundreds of invalid files before its history
    // fallback. Keep its exact position and give the UI a turn between batches.
    private const int AttemptsPerPoll = 20;
    private PendingFiles? _pendingFiles;
    public long DropGeneration { get; private set; }

    private sealed class PendingFiles(IEnumerable<string> files, string? ended = null, IReadOnlyList<string>? playlist = null) : IDisposable
    {
        public IEnumerator<string> Candidates { get; } = files.GetEnumerator();
        public string? Ended { get; } = ended;
        public IReadOnlyList<string>? Playlist { get; } = playlist;
        public int Skipped { get; set; }
        public void Dispose() => Candidates.Dispose();
    }

    private void CancelPendingFiles()
    {
        _pendingFiles?.Dispose();
        _pendingFiles = null;
    }

    private string OpenNext(PendingFiles request)
    {
        // Detach before Load: a successful load cancels any older request.
        _pendingFiles = null;
        try
        {
            for (int attempts = 0; request.Candidates.MoveNext(); attempts++)
            {
                string file = request.Candidates.Current;
                LoadOutcome loaded;
                try
                {
                    loaded = Load(file, playlist: request.Playlist);
                }
                catch (Exception ex) when (ex is InvalidOperationException or InvalidDataException or IOException or UnauthorizedAccessException)
                {
                    request.Skipped++;
                    if (attempts + 1 == AttemptsPerPoll)
                    {
                        _pendingFiles = request;
                        return Compose(request.Ended, SkippedNote(request.Skipped), "Checking more files. X cancels.");
                    }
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
