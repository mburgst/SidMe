using System.Collections.Concurrent;
using System.Security.Cryptography;

namespace SidMe.Hvsc;

/// <summary>
/// Brings a folder to the state of an HVSC release. Only what differs is written, and
/// only tunes the release before had, unchanged since, are removed: files the user
/// added stay. DOCUMENTS comes last and HVSC.txt, which names the release, at the very
/// end, so a collection left half done still counts as the old one and the next try
/// completes it.
/// </summary>
internal sealed class HvscInstaller(string root)
{
    private const string TopFolder = "C64Music/";
    private const string Documents = "DOCUMENTS/";
    private const string SongLengths = Documents + "Songlengths.md5";
    private const string ReleaseNote = Documents + "HVSC.txt";

    // Creating files is what takes the time, most of it in a virus scanner.
    private const int Writers = 8;

    private int _written;

    /// <param name="Written">Files that are new or had changed.</param>
    /// <param name="Removed">Tunes the release no longer has at their old place.</param>
    internal readonly record struct Result(int Written, int Removed);

    /// <summary>What the headers of the release's tunes say, by their HVSC path.</summary>
    public ConcurrentDictionary<string, FoundTune> Headers { get; } = new(StringComparer.Ordinal);

    /// <summary>The folder a collection goes to when the user names <paramref name="folder"/>: that one, if it is a collection, else C64Music in it.</summary>
    public static string TargetFor(string folder)
    {
        folder = Path.TrimEndingDirectorySeparator(Path.GetFullPath(folder));
        return HvscCollection.IsCollection(folder) ? folder : Path.Combine(folder, "C64Music");
    }

    /// <param name="progress">Hears how far the archive is read, 0 to 1, and how many files have been gone through.</param>
    public Result Install(string archive, Action<double, int> progress, CancellationToken cancel)
    {
        long size = Math.Max(1, new FileInfo(archive).Length);
        double read = 0;
        int seen = 0;
        return Install(
            file => SevenZip.Unpack(archive,
                (path, data) =>
                {
                    file(path, data);
                    if (++seen % 100 == 0)
                        progress(read, seen);
                },
                position => progress(read = (double)position / size, seen),
                cancel),
            cancel);
    }

    internal Result Install(Action<SevenZip.FileFound> unpack, CancellationToken cancel)
    {
        Directory.CreateDirectory(root);
        Dictionary<string, string> before = ReadMd5s(FullPath(SongLengths));
        Dictionary<string, long> present = PresentFiles();
        var documents = new Dictionary<string, byte[]>(StringComparer.Ordinal);

        using var stop = CancellationTokenSource.CreateLinkedTokenSource(cancel);
        using var waiting = new BlockingCollection<(string Path, byte[] Data)>(boundedCapacity: 512);
        Exception? failure = null;
        Task[] writers = [.. Enumerable.Range(0, Writers).Select(_ => Task.Factory.StartNew(() =>
        {
            try
            {
                foreach ((string path, byte[] data) in waiting.GetConsumingEnumerable(stop.Token))
                    WriteTune(path, data, before, present);
            }
            catch (OperationCanceledException)
            {
            }
            catch (Exception ex)
            {
                Interlocked.CompareExchange(ref failure, ex, null);
                stop.Cancel();
            }
        }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default))];

        try
        {
            unpack((path, data) =>
            {
                if (!path.StartsWith(TopFolder, StringComparison.Ordinal))
                    return;
                path = path[TopFolder.Length..];
                _ = FullPath(path);   // refuses a path that leads out
                if (path.StartsWith(Documents, StringComparison.Ordinal))
                    documents[path] = data.ToArray();
                else
                    waiting.Add((path, data.ToArray()), stop.Token);
            });
        }
        catch (OperationCanceledException) when (failure is not null)
        {
        }
        catch
        {
            stop.Cancel();
            throw;
        }
        finally
        {
            waiting.CompleteAdding();
            Task.WaitAll(writers, CancellationToken.None);
        }

        if (failure is not null)
            throw new IOException(failure.Message, failure);
        cancel.ThrowIfCancellationRequested();
        if (!documents.TryGetValue(SongLengths, out byte[]? songLengths) || !documents.ContainsKey(ReleaseNote))
            throw new InvalidDataException("The archive does not hold the HVSC.");

        int removed = Remove(before, ReadMd5s(songLengths), cancel);
        foreach ((string path, byte[] data) in documents.OrderBy(document => document.Key switch { ReleaseNote => 2, SongLengths => 1, _ => 0 }))
            WriteDocument(path, data);
        return new Result(_written, removed);
    }

    private string FullPath(string path)
    {
        string full = Path.GetFullPath(Path.Combine(root, path));
        if (path.Length == 0 || full.Length <= root.Length || !HvscDatabaseLocator.IsBelowDirectory(full, root))
            throw new InvalidDataException($"The archive names a file outside the collection: {path}");
        return full;
    }

    /// <summary>
    /// The files there are and their sizes. Asking for each of 60,000 by itself, or
    /// reading them to compare, takes minutes where a virus scanner looks at each.
    /// </summary>
    private Dictionary<string, long> PresentFiles()
    {
        var options = new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = 0, IgnoreInaccessible = true };
        var files = new Dictionary<string, long>(OperatingSystem.IsLinux() ? StringComparer.Ordinal : StringComparer.OrdinalIgnoreCase);
        foreach (FileInfo file in new DirectoryInfo(root).EnumerateFiles("*", options))
            files[Path.GetRelativePath(root, file.FullName).Replace(Path.DirectorySeparatorChar, '/')] = file.Length;
        return files;
    }

    private void WriteTune(string path, byte[] data, Dictionary<string, string> before, Dictionary<string, long> present)
    {
        string file = FullPath(path);
        Headers["/" + path] = TuneIndex.ParseHeader("/" + path, data);
        if (present.TryGetValue(path, out long length))
        {
            // The same size, and the MD5 the old release lists for it: unchanged.
            if (length == data.Length
                && (before.TryGetValue(path, out string? md5) ? md5 == Md5(data) : data.AsSpan().SequenceEqual(File.ReadAllBytes(file))))
                return;
        }
        else
        {
            Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        }
        File.WriteAllBytes(file, data);
        Interlocked.Increment(ref _written);
    }

    /// <summary>In one step, because the player may be reading the databases.</summary>
    private void WriteDocument(string path, byte[] data)
    {
        string file = FullPath(path);
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        if (File.Exists(file) && data.AsSpan().SequenceEqual(File.ReadAllBytes(file)))
            return;

        string temporary = file + ".new";
        try
        {
            File.WriteAllBytes(temporary, data);
            for (int attempt = 1; ; attempt++)
            {
                try
                {
                    File.Move(temporary, file, overwrite: true);
                    break;
                }
                catch (Exception ex) when (attempt < 20 && ex is IOException or UnauthorizedAccessException)
                {
                    Thread.Sleep(100);   // Windows does not replace a file that is being read
                }
            }
        }
        finally
        {
            File.Delete(temporary);
        }
        _written++;
    }

    private int Remove(Dictionary<string, string> before, Dictionary<string, string> now, CancellationToken cancel)
    {
        bool ignoresCase = Directory.Exists(Path.Combine(root, "mUsIcIaNs"));
        Dictionary<string, string> anyCase = new(StringComparer.OrdinalIgnoreCase);
        foreach (string path in now.Keys)
            anyCase[path] = path;

        int removed = 0;
        foreach ((string path, string md5) in before)
        {
            if (now.ContainsKey(path))
                continue;
            cancel.ThrowIfCancellationRequested();
            string file = FullPath(path);
            if (!File.Exists(file))
                continue;

            if (ignoresCase && anyCase.TryGetValue(path, out string? renamed))
            {
                File.Move(file, FullPath(renamed));   // the same file, spelt differently now
                continue;
            }
            if (Md5(File.ReadAllBytes(file)) != md5)
                continue;

            File.Delete(file);
            removed++;
            for (string? folder = Path.GetDirectoryName(file);
                 folder is not null && folder.Length > root.Length && !Directory.EnumerateFileSystemEntries(folder).Any();
                 folder = Path.GetDirectoryName(folder))
                Directory.Delete(folder);
        }
        return removed;
    }

    private static string Md5(byte[] data) => Convert.ToHexStringLower(MD5.HashData(data));

    private static Dictionary<string, string> ReadMd5s(string songLengths) =>
        File.Exists(songLengths) ? ReadMd5s(File.ReadAllBytes(songLengths)) : [];

    /// <summary>Each listed tune's MD5 by its path in the collection, without the leading slash.</summary>
    private static Dictionary<string, string> ReadMd5s(byte[] songLengths)
    {
        var md5s = new Dictionary<string, string>(songLengths.Length / 85, StringComparer.Ordinal);
        foreach ((string path, string line) in HvscDatabaseIndex.SongLengthsIn(songLengths))
        {
            if (line.IndexOf('=') == 32)
                md5s[path.TrimStart('/')] = line[..32].ToLowerInvariant();
        }
        return md5s;
    }
}
