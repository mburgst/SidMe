namespace SidFpNet10Player.App;

/// <summary>The one-line message under the main screen: a result, an error, or nothing.</summary>
internal sealed class StatusLine
{
    public string? Message { get; private set; }
    public Exception? Error { get; private set; }

    /// <summary>Shows a message, or nothing for null. Replaces any error.</summary>
    public void Set(string? message)
    {
        Message = message;
        Error = null;
    }

    /// <summary>Shows an error. Replaces any message.</summary>
    public void Fail(Exception error)
    {
        Message = null;
        Error = error;
    }

    public void Clear() => Set(null);
}
