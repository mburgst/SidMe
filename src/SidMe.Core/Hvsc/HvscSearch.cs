namespace SidMe.Hvsc;

/// <summary>
/// The search both user interfaces use. It answers at once from the list of paths,
/// and from the full index as soon as that is there, which on the first search of a
/// collection takes a while in the background.
/// </summary>
internal sealed class HvscSearch(string root, string songLengthsPath, string? stilPath, bool rebuild = false) : IDisposable
{
    private readonly CancellationTokenSource _cancel = new();
    private Task? _loading;
    private volatile TuneIndex? _index;
    private double _progress;
    private volatile string? _failure;

    public string Root => root;

    public int Count => _index?.Count ?? HvscDatabaseIndex.GetPathList(songLengthsPath).Count;

    /// <summary>Refresh belongs to the result. The index may finish before the UI displays it.</summary>
    internal readonly record struct Result(List<FoundTune> Shown, int Total, string Note, bool Refresh, bool Technical);

    /// <summary>Starts reading the index, once.</summary>
    public Task Prepare() => _loading ??= Task.Run(() =>
    {
        try
        {
            _index = TuneIndex.Load(root, songLengthsPath, stilPath, done => _progress = done, _cancel.Token, rebuild: rebuild);
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            _failure = ex.Message;
        }
    });

    public Result Find(string query, int max)
    {
        if (_index is TuneIndex index)
        {
            var matches = index.Find(query, max, out string hint, out bool hasFacts);
            return new Result(matches.Shown, matches.Total, hint, Refresh: false, Technical: hasFacts);
        }

        string note = TechnicalTerm.NoteOn(query, out bool technical);
        (List<string> paths, int total) = HvscDatabaseIndex.GetPathList(songLengthsPath).Find(query, max);
        string? failure = _failure;
        string progress = failure is null ? $"names only so far, reading titles: {_progress:P0}" : $"names only: {failure}";
        return new Result([.. paths.Select(path => new FoundTune(path, string.Empty, string.Empty, string.Empty))],
            total, note.Length == 0 ? progress : $"{note}; {progress}", Refresh: failure is null, Technical: technical);
    }

    /// <summary>Stops a reading still going on.</summary>
    public void Dispose() => _cancel.Cancel();
}
