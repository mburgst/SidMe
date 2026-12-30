using SharpCompress.Archives;
using SharpCompress.Archives.SevenZip;
using SharpCompress.Readers;

namespace SidMe.Hvsc;

/// <summary>Sequential extraction keeps solid archives on one decoder per block.</summary>
internal static class SevenZip
{
    /// <param name="path">The archive path with forward slashes.</param>
    /// <param name="data">Valid only during the call. The next file reuses the buffer.</param>
    public delegate void FileFound(string path, ReadOnlySpan<byte> data);

    public static void Unpack(string archive, FileFound file, Action<long> position, CancellationToken cancel)
    {
        bool notifying = false;
        try
        {
            cancel.ThrowIfCancellationRequested();
            using var input = File.OpenRead(archive);
            using var zip = SevenZipArchive.OpenArchive(input);
            using var reader = zip.ExtractAllEntries();
            using var content = new MemoryStream();
            long last = 0;
            while (reader.MoveToNextEntry())
            {
                cancel.ThrowIfCancellationRequested();
                var entry = reader.Entry;
                if (entry.IsDirectory) continue;
                if (entry.Key is not { Length: > 0 } key || entry.Size < 0 || entry.Size > Array.MaxLength
                    || entry.IsEncrypted || entry.LinkTarget is not null)
                    throw new InvalidDataException("The archive contains an unsupported entry.");

                // Grow only in response to decoded data, never from an untrusted size field.
                content.SetLength(0);
                using (var stream = reader.OpenEntryStream())
                {
                    uint crc = uint.MaxValue;
                    int count = 0;
                    while (count < entry.Size)
                    {
                        cancel.ThrowIfCancellationRequested();
                        int wanted = (int)Math.Min(entry.Size - count, 64 * 1024);
                        content.SetLength(count + wanted);
                        Span<byte> block = content.GetBuffer().AsSpan(count, wanted);
                        stream.ReadExactly(block);
                        foreach (byte value in block)
                            crc = CrcTable[(byte)(crc ^ value)] ^ (crc >> 8);
                        count += wanted;
                        if (input.Position > last)
                        {
                            notifying = true;
                            position(last = input.Position);
                            notifying = false;
                        }
                    }
                    if (stream.ReadByte() != -1 || (entry.Crc != 0 && (uint)entry.Crc != ~crc))
                        throw new InvalidDataException("The archive is damaged.");
                }
                cancel.ThrowIfCancellationRequested();
                notifying = true;
                file(key.Replace('\\', '/'), content.GetBuffer().AsSpan(0, (int)entry.Size));
                notifying = false;
            }
            cancel.ThrowIfCancellationRequested();
            if (last < input.Length)
            {
                notifying = true;
                position(input.Length);
            }
        }
        catch (Exception ex) when (!notifying && ex is not (OperationCanceledException or InvalidDataException or OutOfMemoryException))
        {
            throw new InvalidDataException("The archive could not be read.", ex);
        }
    }

    private static readonly uint[] CrcTable = Enumerable.Range(0, 256).Select(i =>
    {
        uint crc = (uint)i;
        for (int bit = 0; bit < 8; bit++)
            crc = (crc >> 1) ^ ((crc & 1) == 0 ? 0u : 0xedb88320u);
        return crc;
    }).ToArray();
}
