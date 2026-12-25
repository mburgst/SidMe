using System.Globalization;
using SidMe.Config;
using SidMe.Hvsc;

namespace SidMe.App;

/// <summary>
/// The one download or update of the collection, in the background. The user interface
/// shows <see cref="Note"/> meanwhile; the session takes the result when it polls.
/// </summary>
internal sealed class HvscDownload(Func<HttpClient>? client = null) : IDisposable
{
    /// <param name="Root">The collection, null when nothing changed.</param>
    internal sealed record Outcome(string? Root, string Message, Exception? Failure = null);

    private CancellationTokenSource? _cancel;
    private Task<Outcome>? _job;
    private volatile string? _note;

    public bool Running => _job is not null;

    /// <summary>What it is doing, null while there is none.</summary>
    public string? Note => _note;

    /// <param name="target">The collection's folder, which need not exist yet.</param>
    public void Start(string target)
    {
        if (Running)
            return;
        _note = "HVSC: asking for the current release";
        _cancel = new CancellationTokenSource();
        CancellationToken cancel = _cancel.Token;
        _job = Task.Run(() => RunAsync(target, cancel));
    }

    public void Cancel() => _cancel?.Cancel();

    /// <summary>The result, once, when the job has ended; null before.</summary>
    public Outcome? Take()
    {
        if (_job is not { IsCompleted: true } job)
            return null;
        _job = null;
        _note = null;
        _cancel?.Dispose();
        _cancel = null;
        return job.Result;
    }

    private async Task<Outcome> RunAsync(string target, CancellationToken cancel)
    {
        string archive = Path.Combine(AppConfigStore.ConfigDirectory, $"hvsc-download.{Environment.ProcessId}.7z");
        try
        {
            using HttpClient http = (client ?? HvscRelease.CreateClient)();
            HvscRelease latest = await HvscRelease.LatestAsync(http, cancel).ConfigureAwait(false);
            int? installed = HvscRelease.Installed(target);
            if (installed >= latest.Version)
                return new Outcome(target, $"HVSC {installed} is the current release; there is nothing to update.");

            string name = $"HVSC {latest.Version}";
            Directory.CreateDirectory(AppConfigStore.ConfigDirectory);
            await latest.DownloadAsync(http, archive, (done, total) => _note = total > 0
                ? $"{name}: downloading, {done >> 20} of {total >> 20} MB"
                : $"{name}: downloading, {done >> 20} MB", cancel).ConfigureAwait(false);

            _note = $"{name}: unpacking";
            // The documents come first and are few; the tunes are one block, whose
            // unpacking is over when the first of them arrives.
            var installer = new HvscInstaller(target);
            HvscInstaller.Result result = installer.Install(archive, (read, files) => _note = files < 1000
                ? $"{name}: unpacking, {read.ToString("P0", CultureInfo.CurrentCulture)}"
                : $"{name}: comparing and writing, {files:N0} files", cancel);

            _note = $"{name}: preparing the search";
            if (HvscCollection.ConfiguredDatabases(target).SongLengthsPath is string songLengths)
                TuneIndex.Save(target, songLengths, installer.Headers);

            string changes = $"{result.Written:N0} files written" + (result.Removed > 0 ? $", {result.Removed:N0} removed" : string.Empty);
            return new Outcome(target, installed is int old
                ? $"HVSC updated from release {old} to {latest.Version}: {changes}."
                : $"{name} is in {target}: {changes}.");
        }
        catch (OperationCanceledException) when (cancel.IsCancellationRequested)
        {
            return new Outcome(null, "HVSC download cancelled. Starting it again completes the collection.");
        }
        catch (Exception ex)
        {
            return new Outcome(null, string.Empty, new InvalidOperationException($"The HVSC download failed: {ex.Message}", ex));
        }
        finally
        {
            try { File.Delete(archive); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
    }

    /// <summary>Stops it, and gives it a moment to clean up after itself.</summary>
    public void Dispose()
    {
        Cancel();
        _job?.Wait(TimeSpan.FromSeconds(3));
    }
}
