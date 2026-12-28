using System.Collections.Concurrent;
using System.Security.Cryptography;
using SidMe.Text;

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

    private readonly record struct Entry(string Path, long Offset, int Size);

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

    public Result Install(string archive, int expectedVersion, Action<double> unpacking, Action<int> writing, CancellationToken cancel)
    {
        long size = Math.Max(1, new FileInfo(archive).Length);
        return Install(file => SevenZip.Unpack(archive, file, position => unpacking((double)position / size), cancel),
            cancel, expectedVersion, writing);
    }

    internal Result Install(Action<SevenZip.FileFound> unpack, CancellationToken cancel, int? expectedVersion = null, Action<int>? writing = null)
    {
        // The decoder's buffers expire as each callback returns. One temporary
        // file keeps the full release off the managed heap and lets us check the
        // last entry before touching even the first file of an existing collection.
        using var stage = new FileStream(Path.Combine(Path.GetTempPath(), Path.GetRandomFileName()),
            FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None, 1 << 16, FileOptions.DeleteOnClose);
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var files = new List<Entry>();
        var documents = new Dictionary<string, byte[]>(StringComparer.Ordinal);
        var delivered = new Dictionary<string, string>(StringComparer.Ordinal);
        unpack((path, data) =>
        {
            cancel.ThrowIfCancellationRequested();
            if (!path.StartsWith(TopFolder, StringComparison.Ordinal))
                return;
            path = path[TopFolder.Length..];
            _ = FullPath(path);
            if (!names.Add(path))
                throw new InvalidDataException($"The archive repeats the path {path}.");
            if (path.StartsWith(Documents, StringComparison.Ordinal))
            {
                documents.Add(path, data.ToArray());
                return;
            }

            if (path.EndsWith(".sid", StringComparison.OrdinalIgnoreCase))
                delivered.Add(path, Md5(data));
            files.Add(new Entry(path, stage.Position, data.Length));
            stage.Write(data);
        });
        cancel.ThrowIfCancellationRequested();
        if (!documents.TryGetValue(SongLengths, out byte[]? songLengths) || !documents.TryGetValue(ReleaseNote, out byte[]? releaseNote))
            throw new InvalidDataException("The archive does not hold the HVSC.");
        using var note = new StringReader(SidCharset.HvscDocuments.GetString(releaseNote));
        if (HvscRelease.ReadVersion(note) is not int version || version <= 0 || (expectedVersion is int expected && version != expected))
            throw new InvalidDataException("The archive does not identify the announced HVSC release.");

        Dictionary<string, string> now = ReadMd5s(songLengths);
        if (now.Count == 0 || delivered.Count != now.Count ||
            delivered.Any(pair => !now.TryGetValue(pair.Key, out string? md5) || md5 != pair.Value))
            throw new InvalidDataException("The tunes in the archive do not match Songlengths.md5.");

        stage.Flush();
        var handle = stage.SafeFileHandle;
        cancel.ThrowIfCancellationRequested();
        Directory.CreateDirectory(root);
        Dictionary<string, long> present = PresentFiles(out HashSet<string> links, cancel);
        RejectLinkedTargets(names, links);
        Dictionary<string, string> before = ReadMd5s(FullPath(SongLengths));
        RejectLinkedTargets(before.Keys, links);
        // Decide before writing. On a case-sensitive volume the new spelling
        // will exist afterwards even when it denotes a second file.
        var dropped = new List<(string Path, string Md5, string? Alias)>();
        foreach ((string path, string md5) in before)
        {
            if (now.ContainsKey(path) || !present.ContainsKey(path))
                continue;
            string? alias = names.TryGetValue(path, out string? target)
                && !present.ContainsKey(target) && File.Exists(FullPath(target)) ? target : null;
            dropped.Add((path, md5, alias));
        }
        Headers.Clear();
        int written = 0, seen = 0;
        var options = new ParallelOptions { MaxDegreeOfParallelism = Writers, CancellationToken = cancel };
        Parallel.ForEach(files, options, entry =>
        {
            byte[] data = new byte[entry.Size];
            for (int offset = 0; offset < data.Length;)
            {
                int read = RandomAccess.Read(handle, data.AsSpan(offset), entry.Offset + offset);
                if (read == 0)
                    throw new EndOfStreamException("The temporary HVSC file ended early.");
                offset += read;
            }
            if (WriteTune(entry.Path, data, present))
                Interlocked.Increment(ref written);
            int done = Interlocked.Increment(ref seen);
            if (done % 100 == 0)
                writing?.Invoke(done);
        });
        cancel.ThrowIfCancellationRequested();
        int removed = Remove(dropped, cancel);
        foreach ((string path, byte[] data) in documents.OrderBy(document => document.Key switch { ReleaseNote => 2, SongLengths => 1, _ => 0 }))
        {
            cancel.ThrowIfCancellationRequested();
            string file = FullPath(path);
            if (!File.Exists(file) || !data.AsSpan().SequenceEqual(File.ReadAllBytes(file)))
            {
                Replace(file, data);
                written++;
            }
        }
        return new Result(written, removed);
    }

    private string FullPath(string path)
    {
        string full = Path.GetFullPath(Path.Combine(root, path));
        if (path.Contains('\\') || path.Contains(':') || path.Split('/').Any(part => part is "" or "." or "..")
            || full.Length <= root.Length || !HvscDatabaseLocator.IsBelowDirectory(full, root))
            throw new InvalidDataException($"The archive names a file outside the collection: {path}");
        return full;
    }

    /// <summary>
    /// One enumeration saves an individual stat for each of the 60,000 files.
    /// Never descend through a directory link, which could lead outside the
    /// collection or right back to the root. Unrelated links are left alone.
    /// </summary>
    private Dictionary<string, long> PresentFiles(out HashSet<string> links, CancellationToken cancel)
    {
        var top = new DirectoryInfo(root);
        if ((top.Attributes & FileAttributes.ReparsePoint) != 0)
            throw new InvalidDataException("The HVSC folder is a link. Choose its actual location instead.");
        var folders = new Stack<DirectoryInfo>();
        folders.Push(top);
        links = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        // Keep the actual names. Even two folders on one machine can have
        // different case rules, and a partial collection may have no MUSICIANS.
        var files = new Dictionary<string, long>(StringComparer.Ordinal);
        while (folders.TryPop(out DirectoryInfo? folder))
        {
            cancel.ThrowIfCancellationRequested();
            foreach (FileSystemInfo item in folder.EnumerateFileSystemInfos())
            {
                string path = Path.GetRelativePath(root, item.FullName).Replace(Path.DirectorySeparatorChar, '/');
                if ((item.Attributes & FileAttributes.ReparsePoint) != 0)
                    links.Add(path);
                else if (item is DirectoryInfo subfolder)
                    folders.Push(subfolder);
                else if (item is FileInfo file)
                    files[path] = file.Length;
            }
        }
        return files;
    }

    internal static void RejectLinkedTargets(IEnumerable<string> paths, HashSet<string> links)
    {
        if (links.Count == 0)
            return;
        foreach (string path in paths)
        {
            for (int end = path.Length; end > 0; end = path.LastIndexOf('/', end - 1))
                if (links.Contains(path[..end]))
                    throw new InvalidDataException($"The HVSC path {path} goes through a link.");
        }
    }

    private bool WriteTune(string path, byte[] data, Dictionary<string, long> present)
    {
        string file = FullPath(path);
        Headers["/" + path] = TuneIndex.ParseTune("/" + path, data);
        // Also check a name that this file system resolves under another spelling.
        bool listed = present.TryGetValue(path, out long length);
        if (listed || (present.Count > 0 && File.Exists(file)))
        {
            // A local edit can leave the file the same size, and the old
            // catalogue says nothing about the bytes actually on this disk.
            if ((listed ? length : new FileInfo(file).Length) == data.Length && data.AsSpan().SequenceEqual(File.ReadAllBytes(file)))
                return false;
            Replace(file, data);
        }
        else
        {
            Directory.CreateDirectory(Path.GetDirectoryName(file)!);
            using var stream = new FileStream(file, FileMode.CreateNew, FileAccess.Write, FileShare.None);
            stream.Write(data);
        }
        return true;
    }

    /// <summary>In one step, because the player may be reading the databases.</summary>
    private static void Replace(string file, byte[] data)
    {
        string directory = Path.GetDirectoryName(file)!;
        Directory.CreateDirectory(directory);
        string temporary = Path.Combine(directory, Path.GetRandomFileName());
        var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        try
        {
            using (stream)
                stream.Write(data);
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
    }

    private int Remove(List<(string Path, string Md5, string? Alias)> dropped, CancellationToken cancel)
    {
        int removed = 0;
        foreach ((string path, string md5, string? alias) in dropped)
        {
            cancel.ThrowIfCancellationRequested();
            string file = FullPath(path);
            if (!File.Exists(file))
                continue;

            if (alias is not null)
            {
                if (Path.GetFileName(path) != Path.GetFileName(alias))
                    File.Move(file, FullPath(alias));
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

    private static string Md5(ReadOnlySpan<byte> data) => Convert.ToHexStringLower(MD5.HashData(data));

    private static Dictionary<string, string> ReadMd5s(string songLengths)
    {
        try
        {
            return File.Exists(songLengths) ? ReadMd5s(File.ReadAllBytes(songLengths)) : [];
        }
        catch (InvalidDataException)
        {
            // A damaged old catalogue cannot authorize removing anything.
            return [];
        }
    }

    /// <summary>Each listed tune's MD5 by its path in the collection, without the leading slash.</summary>
    private static Dictionary<string, string> ReadMd5s(byte[] songLengths)
    {
        var md5s = new Dictionary<string, string>(songLengths.Length / 85, StringComparer.Ordinal);
        using var reader = new StringReader(SidCharset.HvscDocuments.GetString(songLengths));
        if (reader.ReadLine()?.Trim() != "[Database]")
            throw new InvalidDataException("The HVSC Songlengths.md5 header is missing.");
        while (reader.ReadLine() is string comment)
        {
            if (string.IsNullOrWhiteSpace(comment))
                continue;
            if (!comment.StartsWith("; /", StringComparison.Ordinal) || !comment.EndsWith(".sid", StringComparison.OrdinalIgnoreCase)
                || reader.ReadLine() is not string line || line.IndexOf('=') != 32 || line.Length <= 33
                || !SongLengthDatabase.IsMd5(line[..32]) || !md5s.TryAdd(comment[3..], line[..32].ToLowerInvariant()))
                throw new InvalidDataException("An entry in the HVSC Songlengths.md5 is invalid or repeated.");
            if (!SongLengthDatabase.ValidLengths(line.AsSpan(33)))
                throw new InvalidDataException($"Invalid song length in Songlengths.md5 for {comment[3..]}.");
        }
        return md5s;
    }
}
