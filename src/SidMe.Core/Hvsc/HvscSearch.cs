namespace SidMe.Hvsc;

/// <summary>
/// The search both user interfaces use. It answers at once from the list of paths,
/// and from the full index as soon as that is there, which on the first search of a
/// collection takes a while in the background.
/// </summary>
internal sealed class HvscSearch(string root, string songLengthsPath, string? stilPath) : IDisposable
{
    private readonly CancellationTokenSource _cancel = new();
    private Task? _loading;
    private volatile TuneIndex? _index;
    private double _progress;
    private string? _failure;

    public string Root => root;

    /// <summary>Whether titles, authors, years and STIL are searched, not only paths.</summary>
    public bool IsComplete => _index is not null;

    public int Count => _index?.Count ?? HvscDatabaseIndex.GetPathList(songLengthsPath).Count;

    public bool Failed => _failure is not null;

    /// <summary>What a list adds to its count: how far the reading is, and what an unfinished word is missing.</summary>
    public string NoteOn(string query) => string.Join("; ", new[] { TechnicalTerm.NoteOn(query), Progress }.Where(text => text.Length > 0));

    private string Progress => IsComplete ? string.Empty
        : _failure is not null ? $"names only: {_failure}"
        : $"names only so far, reading titles: {_progress:P0}";

    /// <summary>Starts reading the index, once.</summary>
    public Task Prepare() => _loading ??= Task.Run(() =>
    {
        try
        {
            _index = TuneIndex.Load(root, songLengthsPath, stilPath, done => _progress = done, _cancel.Token);
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            _failure = ex.Message;
        }
    });

    public (List<FoundTune> Shown, int Total) Find(string query, int max)
    {
        if (_index is TuneIndex index)
            return index.Find(query, max);

        (List<string> paths, int total) = HvscDatabaseIndex.GetPathList(songLengthsPath).Find(query, max);
        return ([.. paths.Select(path => new FoundTune(path, string.Empty, string.Empty, string.Empty))], total);
    }

    /// <summary>Stops a reading still going on.</summary>
    public void Dispose() => _cancel.Cancel();
}
