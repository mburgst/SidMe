namespace SidMe.Hvsc;

/// <summary>
/// The search both user interfaces use. It answers at once from the list of paths,
/// and from the full index as soon as that is there, which on the first search of a
/// collection takes a while in the background.
/// </summary>
internal sealed class HvscSearch(string root, string songLengthsPath, string? stilPath, bool rebuild = false) : IDisposable
{
    private CancellationTokenSource _cancel = new();
    private Version? _lengths;
    private Version? _stil;
    private Version? _paired;
    private bool _disposed;

    // Check once when opening or refreshing a search, never per matched row.
    // The small sample also catches replacements preserving size and time.
    private sealed record Version(string Path, long Size, DateTime Modified, HvscDatabaseIndex.Sample? Sample)
    {
        public static Version? Read(string? path, Version? old)
        {
            if (path is null)
                return null;
            try
            {
                var file = new FileInfo(path);
                if (old?.Path == path && old.Size == file.Length && old.Modified == file.LastWriteTimeUtc
                    && old.Sample?.Matches(path) == true)
                    return old;
                return new Version(path, file.Length, file.LastWriteTimeUtc, HvscDatabaseIndex.Sample.Read(path));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // Let the background load report the actual failure.
                return old is { Sample: null } && old.Path == path ? old : new Version(path, -1, default, null);
            }
        }
    }
    private readonly Lock _gate = new();
    private Task? _loading;
    private volatile TuneIndex? _index;
    // Keep the last complete snapshot private during a refresh. A second
    // window may have replaced the shared on-disk checkpoint meanwhile.
    private TuneIndex? _last;
    private Version? _lastStil, _lastPaired;
    private string? _lastDatabase;
    private double _progress;
    private string? _failure;
    private long _nextRetry;

    public string Root => root;

    // Transferring a request to the worker does not fulfil it. Only a
    // successful, still-current Load clears the request under this lock.
    internal bool RebuildPending { get { lock (_gate) return rebuild; } }

    private bool _checkPublished;

    // D found no update. Check the shared slot once on the next search,
    // off the UI thread, without interrupting H or a retry in progress.
    internal void CheckPublishedIndex()
    {
        lock (_gate)
            _checkPublished = !rebuild && _loading is { IsCompleted: true } && _index is not null;
    }

    public int Count
    {
        get
        {
            try { return _index?.Count ?? HvscDatabaseIndex.GetPathList(songLengthsPath).DistinctCount; }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return 0; }
        }
    }

    /// <summary>Refresh belongs to the result. The index may finish before the UI displays it.</summary>
    internal readonly record struct Result(List<FoundTune> Shown, int Total, string Note, bool Refresh, bool Technical);

    /// <summary>Share an active build. A subsequent request can retry a failed database read.</summary>
    public Task Prepare() => Prepare(songLengthsPath, stilPath);

    internal Task Prepare(string lengthsPath, string? textPath)
    {
        lock (_gate)
        {
            if (_disposed)
                return _loading ?? Task.CompletedTask;
            songLengthsPath = lengthsPath;
            stilPath = textPath;
            Version? lengths = Version.Read(lengthsPath, _lengths);
            Version? stil = Version.Read(textPath, _stil);
            string? companion = textPath is null ? null : HvscCollection.StilCatalogue(root, lengthsPath, textPath);
            Version? paired = Version.Read(companion == lengthsPath ? null : companion, _paired);
            bool sameTitles = lengths == _lengths;
            bool sameFiles = sameTitles && stil == _stil && paired == _paired;
            // A small number of temporarily unavailable titles can recover
            // on reopening. Do not constantly rebuild an incomplete collection
            // while typing, or automatically rescan a disconnected drive.
            bool retry = sameTitles && _index is { Unavailable: > 0 and <= 32 }
                && Environment.TickCount64 >= _nextRetry;
            if (sameFiles && _loading is not null && (!_loading.IsCompleted || (_failure is null && !retry && !_checkPublished)))
                return _loading;
            if (retry)
                _nextRetry = Environment.TickCount64 + 30_000;
            else if (!sameTitles)
                _nextRetry = 0;

            if (_loading is { IsCompleted: false })
            {
                _cancel.Cancel();
                _cancel = new();
            }
            // Changed attributes trigger a new catalogue read. The content
            // fingerprint decides whether the persisted titles are still valid.
            // Only an explicit rescan bypasses them unconditionally.
            TuneIndex? previous = !rebuild && lengthsPath == _lastDatabase ? _last : null;
            bool validate = !sameTitles || _index is null;
            bool refreshStil = stil != _lastStil || paired != _lastPaired || previous?.StilError is not null;
            bool checkText = refreshStil && textPath is not null && textPath == _lastStil?.Path
                && paired == _lastPaired && previous?.StilError is null;
            if (!sameFiles)
                _index = null;
            (_lengths, _stil, _paired) = (lengths, stil, paired);
            _failure = null;
            Volatile.Write(ref _progress, 0);
            CancellationToken token = _cancel.Token;
            bool rescan = rebuild;
            bool checkPublished = _checkPublished;
            _checkPublished = false;
            return _loading = Task.Run(() => Load(previous, lengthsPath, textPath, token, rescan, validate, retry, refreshStil, checkText, checkPublished));
        }
    }

    private void Load(TuneIndex? previous, string lengths, string? text, CancellationToken token,
        bool rescan, bool validate, bool retry, bool refreshStil, bool checkText, bool checkPublished)
    {
        try
        {
            TuneIndex index;
            if (previous is null || (validate && !previous.MatchesCatalogue(lengths, token)))
                index = TuneIndex.Load(root, lengths, text, done => Volatile.Write(ref _progress, done), token, rebuild: rescan);
            else
            {
                index = checkPublished ? previous.RefreshPublished(root, lengths, text, token) : previous;
                if (ReferenceEquals(index, previous))
                {
                    if (checkText && text is not null && previous.MatchesStil(text))
                        refreshStil = false;
                    index = retry || (validate && previous.Unavailable is > 0 and <= 32)
                        ? previous.RetryTitles(root, lengths, text, refreshStil, token)
                        : refreshStil ? previous.RetryStil(root, lengths, text, token) : previous;
                }
            }
            lock (_gate)
            {
                if (token.IsCancellationRequested)
                    return;
                _index = _last = index;
                (_lastDatabase, _lastStil, _lastPaired) = (lengths, _stil, _paired);
                _failure = index.StilError;
                rebuild = false;
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            lock (_gate)
                if (!token.IsCancellationRequested)
                    _failure = ex.Message;
        }
    }

    public Result Find(string query, int max)
    {
        TuneIndex? index;
        string? failure;
        bool pending;
        lock (_gate)
        {
            pending = _loading is { IsCompleted: false };
            index = _index;
            failure = _failure;
        }
        if (index is not null)
        {
            var matches = index.Find(query, max, out string hint, out bool hasFacts);
            string? warning = failure ?? index.StilError;
            if (warning is not null)
                hint = hint.Length == 0 ? warning : $"{hint}; {warning}";
            if (index.Unavailable > 0)
            {
                string missing = $"unavailable SID files: {index.Unavailable}, rescan HVSC to retry";
                hint = hint.Length == 0 ? missing : $"{hint}; {missing}";
            }
            return new Result(matches.Shown, matches.Total, hint, Refresh: pending, Technical: hasFacts);
        }

        string note = TechnicalTerm.NoteOn(query, out bool technical);
        List<string> paths;
        int total;
        try
        {
            (paths, total) = HvscDatabaseIndex.GetPathList(songLengthsPath).Find(query, max);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return new Result([], 0, $"Songlengths.md5 could not be read: {ex.Message}", Refresh: failure is null, Technical: technical);
        }
        string progress = failure is null ? $"names only so far, reading titles: {Volatile.Read(ref _progress):P0}" : $"names only: {failure}";
        return new Result([.. paths.Select(path => new FoundTune(path, string.Empty, string.Empty, string.Empty))],
            total, note.Length == 0 ? progress : $"{note}; {progress}", Refresh: failure is null, Technical: technical);
    }

    /// <summary>Stops a reading still going on.</summary>
    public void Dispose()
    {
        lock (_gate)
        {
            _disposed = true;
            _cancel.Cancel();
        }
    }
}
