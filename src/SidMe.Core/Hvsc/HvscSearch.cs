namespace SidMe.Hvsc;

/// <summary>
/// The search both user interfaces use. It answers at once from the list of paths,
/// and from the full index as soon as that is there, which on the first search of a
/// collection takes a while in the background.
/// </summary>
internal sealed class HvscSearch(string root, string songLengthsPath, string? stilPath, bool rebuild = false) : IDisposable
{
    private readonly CancellationTokenSource _cancel = new();
    private readonly Lock _gate = new();
    private Task? _loading;
    private volatile TuneIndex? _index;
    private double _progress;
    private string? _failure;

    public string Root => root;

    public int Count
    {
        get
        {
            try { return _index?.Count ?? HvscDatabaseIndex.GetPathList(songLengthsPath).Count; }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return 0; }
        }
    }

    /// <summary>Refresh belongs to the result. The index may finish before the UI displays it.</summary>
    internal readonly record struct Result(List<FoundTune> Shown, int Total, string Note, bool Refresh, bool Technical);

    /// <summary>Share an active build. A subsequent request can retry a failed database read.</summary>
    public Task Prepare()
    {
        lock (_gate)
        {
            if (_loading is not null && (!_loading.IsCompleted || _failure is null || _cancel.IsCancellationRequested))
                return _loading;
            _failure = null;
            Volatile.Write(ref _progress, 0);
            return _loading = Task.Run(Load);
        }
    }

    private void Load()
    {
        try
        {
            TuneIndex index = _index is { StilError: not null } previous && stilPath is not null
                ? previous.RetryStil(root, songLengthsPath, stilPath, _cancel.Token)
                : TuneIndex.Load(root, songLengthsPath, stilPath, done => Volatile.Write(ref _progress, done), _cancel.Token, rebuild: rebuild);
            lock (_gate)
            {
                _index = index;
                _failure = index.StilError;
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            lock (_gate)
                _failure = ex.Message;
        }
    }

    public Result Find(string query, int max)
    {
        TuneIndex? index;
        string? failure;
        lock (_gate)
        {
            index = _index;
            failure = _failure;
        }
        if (index is not null)
        {
            var matches = index.Find(query, max, out string hint, out bool hasFacts);
            string? warning = failure ?? index.StilError;
            if (warning is not null)
                hint = hint.Length == 0 ? warning : $"{hint}; {warning}";
            return new Result(matches.Shown, matches.Total, hint, Refresh: warning is not null && failure is null, Technical: hasFacts);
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
    public void Dispose() => _cancel.Cancel();
}
