namespace SidMe.Tui;

/// <summary>
/// What happened while a dialog was open, for the status once it closes: the dialog's
/// command sets the status from its own result afterwards.
/// </summary>
internal sealed class Meanwhile
{
    private readonly List<string> _messages = [];
    private Exception? _error;

    /// <summary>What was collected so far, null for nothing.</summary>
    public string? Text => _messages.Count > 0 ? string.Join(' ', _messages) : null;

    public void Add(string? message)
    {
        if (message is not null)
            _messages.Add(message);
    }

    /// <summary>The first failure is the one that is told.</summary>
    public void Add(Exception? error) => _error ??= error;

    /// <summary>Runs one of the watches; it must not end the dialog.</summary>
    public void Watch(Action watch)
    {
        try
        {
            watch();
        }
        catch (Exception ex)
        {
            Add(ex);
        }
    }

    public void Clear() => Take();

    /// <summary>Everything collected, once, worded for the end of a status.</summary>
    public (string? Text, Exception? Error) Take()
    {
        string? text = Text is null && _error is null ? null
            : "Meanwhile: " + string.Join(' ', _error is null ? _messages : _messages.Append(_error.Message));
        Exception? error = _error;
        _messages.Clear();
        _error = null;
        return (text, error);
    }
}
