using SidMe.Measure;
using SidMe.Model;

namespace SidMe.App;

/// <summary>The measured data sheet of the song being played.</summary>
internal sealed partial class PlayerSession
{
    private sealed record Sheet(string File, int Song, TimeSpan Length, Task<IReadOnlyList<(string Key, string Value)>> Rows, CancellationTokenSource Cancel);

    private Sheet? _sheet;

    private static readonly IReadOnlyList<(string Key, string Value)> Measuring = [("Raster time", "being measured...")];

    /// <summary>
    /// The data sheet, or a row that says it is being measured: that takes from a
    /// blink to a few seconds, in the background, and is done only for who asks.
    /// </summary>
    public IReadOnlyList<(string Key, string Value)> DataSheet()
    {
        if (!HasTune || CurrentFile is not string file)
            return [];

        SidTuneInfo info = Player.CurrentInfo;
        TimeSpan length = CacheFiles.TargetLength(Hvsc, info);
        if (_sheet is null || _sheet.File != file || _sheet.Song != info.CurrentSong || _sheet.Length != length)
        {
            DropSheet();
            var cancel = new CancellationTokenSource();
            CancellationToken token = cancel.Token;
            ReadOnlyMemory<byte> data = Player.LoadedData;
            _sheet = new Sheet(file, info.CurrentSong, length, Task.Run(() => Measure(data, info.CurrentSong, length, token), token), cancel);
        }
        return _sheet.Rows.IsCompletedSuccessfully ? _sheet.Rows.Result : Measuring;
    }

    private static IReadOnlyList<(string Key, string Value)> Measure(ReadOnlyMemory<byte> data, int song, TimeSpan length, CancellationToken cancel)
    {
        try
        {
            return TuneMeter.Measure(data.Span, song, length, cancel).Rows();
        }
        catch (Exception ex) when (ex is NotSupportedException or InvalidDataException)
        {
            return [("Not measured", ex.Message)];
        }
    }

    // A tune loaded again may have been changed on the disk by who is writing it.
    private void DropSheet()
    {
        _sheet?.Cancel.Cancel();
        _sheet?.Cancel.Dispose();
        _sheet = null;
    }
}
