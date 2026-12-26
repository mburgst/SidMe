namespace SidMe.App;

/// <summary>The one message or error the main screen shows, and the ones before it.</summary>
internal sealed class StatusLine
{
    /// <summary>How many messages the log (L) keeps.</summary>
    internal const int HistoryLimit = 200;

    /// <param name="Time">Local time, for the log.</param>
    internal readonly record struct Entry(DateTime Time, string Text, bool IsError)
    {
        /// <summary>The entry as a line of the log.</summary>
        public override string ToString() => $"{Time:HH:mm:ss}  {(IsError ? "Error: " : string.Empty)}{Text}";
    }

    private readonly List<Entry> _history = new();

    /// <summary>Moves with every change of <see cref="History"/>, for a view that shows it.</summary>
    public int Version { get; private set; }

    public string? Message { get; private set; }
    public Exception? Error { get; private set; }

    /// <summary>
    /// Everything shown, oldest first, at most <see cref="HistoryLimit"/>. A WAV
    /// path, a skipped file or an error was gone with the next event, typically
    /// the next auto-advance, with no way to read it again.
    /// </summary>
    public IReadOnlyList<Entry> History => _history;

    /// <summary>Shows a message, or nothing for null. Replaces any error.</summary>
    public void Set(string? message)
    {
        Message = message;
        Error = null;
        if (!string.IsNullOrWhiteSpace(message))
            Remember(message, isError: false);
    }

    /// <summary>Shows an error. Replaces any message.</summary>
    public void Fail(Exception error)
    {
        Message = null;
        Error = error;
        Remember(error.Message, isError: true);
    }

    public void Clear() => Set(null);

    private void Remember(string text, bool isError)
    {
        Version++;

        // A message shown again, "Paused." after "Playing." after "Paused." aside,
        // is one entry at its latest time: a held key repeats about 30 times a
        // second and would otherwise fill the log with one line.
        if (_history.Count > 0 && _history[^1].Text == text && _history[^1].IsError == isError)
        {
            _history[^1] = new Entry(DateTime.Now, text, isError);
            return;
        }

        _history.Add(new Entry(DateTime.Now, text, isError));
        if (_history.Count > HistoryLimit)
            _history.RemoveAt(0);
    }
}
