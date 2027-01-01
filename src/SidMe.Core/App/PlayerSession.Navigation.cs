using System.Security.Cryptography;
using SidMe.Config;
using SidMe.Hvsc;
using SidMe.Model;

namespace SidMe.App;

internal sealed partial class PlayerSession
{
    // One draw may contain hundreds of invalid files before its history
    // fallback. Keep its exact position and give the UI a turn between batches.
    private const int AttemptsPerPoll = 20;
    private PendingFiles? _pendingFiles;
    // Keep at most one displaced selection while a replacement drop
    // spans several batches. Never retain a chain of large playlists.
    private PendingFiles? _displaced;
    private bool _recheckEnd;
    private (int Attempt, long Due)? _shuffleRetry;
    // The failed engine cannot reach the scheduled end. A new play order
    // or collection replaces the draw but must retain that reason to advance.
    private string? _failedAdvance;
    private bool _awaitingShortTrack;
    private bool _returningToShortTrack;
    // Keep only a signature for files that failed before their scheduled
    // end. Completing any subtune ends the streak. A changed SID or fresh
    // catalogue gets another chance without having to reload the player.
    private readonly record struct FailedFile(int Generation, byte[] Contents, string Md5, IReadOnlyList<TimeSpan?> Lengths);
    private Dictionary<string, FailedFile>? _failedFiles;

    private string? NotePlaybackFailure(string? reason)
    {
        if (CurrentFile is not string file || Player.CurrentInfo.CurrentSong != _firstSubtune)
            return null;
        // A loop may come back to its starting point. Only stop after
        // confirming the same failure with the same file and catalogue.
        byte[] contents = SHA256.HashData(Player.LoadedData.Span);
        IReadOnlyList<TimeSpan?> lengths = Hvsc.SongLengths?.Lengths ?? [];
        _failedFiles ??= new(Paths.FileNames);
        if (_failedFiles.TryGetValue(file, out var previous) && previous.Generation == HvscGeneration &&
            contents.AsSpan().SequenceEqual(previous.Contents) && lengths.SequenceEqual(previous.Lengths))
        {
            Stop();
            return Compose(reason, "No playable tune found. Stopped.");
        }
        _failedFiles[file] = new(HvscGeneration, contents, Player.CurrentInfo.Md5, lengths);
        return null;
    }

    private bool StillFailed(string file)
    {
        if (_failedFiles is null || !_failedFiles.TryGetValue(file, out var failure) || failure.Generation != HvscGeneration)
            return false;
        try
        {
            byte[] data = SidPlayer.ReadSidFile(file);
            if (!SHA256.HashData(data).AsSpan().SequenceEqual(failure.Contents))
                return false;

            // An external catalogue edit does not change HvscGeneration.
            // Recheck this SID's indexed lengths, including later subtunes
            // which may now finish before the failed live prefill.
            var collection = HvscCollection.Resolve(file, Config.HvscRootFolder);
            var current = collection.SongLengthsPath is string path
                ? SongLengthDatabase.Lookup(path, file, SidTuneInfo.Empty with { Md5 = failure.Md5 }, data, out _,
                    collection.LocalLengths ? collection.RelativePath : null)
                : null;
            return failure.Lengths.SequenceEqual(current?.Lengths ?? []);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            return true;
        }
    }
    private bool RecheckingEnd => _recheckEnd && AutoAdvance && (_failedAdvance is not null || CurrentSongLength is not null);
    internal bool HasPendingFiles => _pendingFiles is not null || _awaitingShortTrack || RecheckingEnd;
    // Only a new transport request supersedes older media callbacks.
    // Refreshing a collection or changing the order just invalidates a draw.
    internal long SelectionGeneration { get; private set; }
    public long DropGeneration { get; private set; }

    // Both browsers show the duration of the file's start song. Playback
    // has verified the file identity, even for a renamed or external copy.
    internal TuneDetails PlayingDetails(TuneDetails? row = null)
    {
        var info = Player.CurrentInfo;
        return new TuneDetails(row?.Title ?? info.Title, row?.Author ?? info.Author, row?.Released ?? info.Released,
            info.Songs, LengthOf(info.StartSong), Hvsc.Stil is { EntryLines.Count: > 1 });
    }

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
        if (_pendingFiles is { Playlist: null } draw && _displaced?.Playlist is not null)
        {
            draw.Dispose();
            _pendingFiles = _displaced;
            _displaced = null;
        }
        else if (_pendingFiles?.Playlist is null)
            CancelPendingFiles(reconsiderEnd: true);
        else if (_displaced is { Playlist: null })
        {
            _displaced.Dispose();
            _displaced = null;
        }
    }

    private void ClearPendingEnd()
    {
        _shuffleRetry = null;
        _recheckEnd = false;
        _failedAdvance = null;
        _awaitingShortTrack = false;
        _returningToShortTrack = false;
    }

    private void CancelPendingFiles(bool reconsiderEnd = false)
    {
        // A new order or catalogue invalidates the draw, not the fact that
        // the tune ended. Poll checks the current length before trying again.
        // Explicit cancellation, pause, stop and a successful load clear it.
        if (!reconsiderEnd)
            SelectionGeneration++;
        if (reconsiderEnd && (_recheckEnd || _pendingFiles?.Ended is not null))
        {
            _shuffleRetry = null;
            _recheckEnd = true;
        }
        else
            ClearPendingEnd();
        DisposePendingFiles();
    }

    private void DisposePendingFiles()
    {
        _pendingFiles?.Dispose();
        _pendingFiles = null;
        _displaced?.Dispose();
        _displaced = null;
    }

    private string OpenNext(PendingFiles request)
    {
        // Detach only a continuation. A new drop must not discard an older
        // selection if every candidate in its first batch is rejected.
        if (_pendingFiles == request)
            _pendingFiles = null;
        try
        {
            for (int attempts = 0; ; attempts++)
            {
                if (attempts == AttemptsPerPoll)
                {
                    if (request.Playlist is null && !request.GoingBack)
                        _queue.MissedDraw();
                    if (_pendingFiles?.Ended is not null)
                        CancelPendingFiles(reconsiderEnd: true);
                    else if (_pendingFiles is not null)
                    {
                        _displaced?.Dispose();
                        _displaced = _pendingFiles;
                    }
                    SelectionGeneration++;
                    _pendingFiles = request;
                    return Compose(request.Ended, SkippedNote(request.Skipped), "Checking more files. X cancels.");
                }
                if (!request.Candidates.MoveNext())
                    break;
                if (request.Candidates.Current is not string file)
                    continue;
                // A fresh shuffle round may draw a failed file again before
                // it reaches a playable one. Skip it within this same bounded
                // draw, leaving manual selections and PgUp unrestricted.
                if (request.Ended is not null && PlayOrders.IsShuffle(Config.PlayOrder) && StillFailed(file))
                    continue;
                LoadOutcome loaded;
                try
                {
                    loaded = Load(file, goingBack: request.GoingBack, playlist: request.Playlist, automatic: request.Ended is not null);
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

            // A replacement may itself be a failed history or shuffle
            // search. Restore the displaced selection in either case.
            if (_pendingFiles is null && _displaced is not null)
            {
                _pendingFiles = _displaced;
                _displaced = null;
            }
            if (request.Playlist is not null)
                throw new InvalidOperationException("None of the dropped files would load.");
            if (request.GoingBack)
                return Compose(SkippedNote(request.Skipped), "There is no earlier tune to go back to.");
            if (request.Ended is null)
                return Compose(SkippedNote(request.Skipped), "There is no other tune to shuffle to.");

            bool failedStarts = _failedFiles is not null && PlayOrders.IsShuffle(Config.PlayOrder);
            if (HasTune)
                Stop();
            if (failedStarts)
                return Compose(request.Ended, SkippedNote(request.Skipped), "No playable tune found. Stopped.");
            return Compose(request.Ended, SkippedNote(request.Skipped), Config.PlayOrder == PlayOrders.Folder
                ? $"That was the last tune in the {(Playlist.Count > 0 ? "playlist" : "folder")}; stopped."
                : "No other tune would load; stopped.");
        }
        finally
        {
            if (_pendingFiles != request)
                request.Dispose();
        }
    }
}
