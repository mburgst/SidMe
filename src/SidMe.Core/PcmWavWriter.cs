using System.Runtime.InteropServices;

namespace SidMe;

/// <summary>Exports a stable PCM prefix, replacing any existing WAV only on success.</summary>
internal static class PcmWavWriter
{
    public static string? Write(string path, PcmSamples samples, int sampleRate, int channels, Func<bool> cancelled)
    {
        if (path.Length == 0)
            return null;
        if (samples.Size > (uint.MaxValue - 44u) / sizeof(short))
            return "WAV export would exceed classic RIFF/WAV 4 GB size limit.";

        string? cleanup = null;
        string failure = "Could not create WAV cache file: ";
        try
        {
            // Different windows can export to the same destination concurrently.
            string target = Path.GetFullPath(path);
            string temporary = Path.Combine(Path.GetDirectoryName(target)!, $".sidme-{Path.GetRandomFileName()}.part");
            using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                cleanup = temporary;
                failure = "Failed while writing WAV cache file: ";
                using var writer = new BinaryWriter(stream, System.Text.Encoding.UTF8, leaveOpen: true);
                WriteHeader(writer, (uint)samples.Size * sizeof(short), sampleRate, channels);
                for (ulong position = 0; position < samples.Size;)
                {
                    if (cancelled())
                        return "WAV export cancelled.";
                    var run = samples.Read(position);
                    if (BitConverter.IsLittleEndian)
                        writer.Write(MemoryMarshal.AsBytes(run));
                    else
                        foreach (short sample in run)
                            writer.Write(sample);
                    position += (uint)run.Length;
                }
                writer.Flush();
                failure = "Failed while closing WAV cache file: ";
            }

            // A cancellation during flush or close still wins. The rename is
            // the commit point, after which the export must report success.
            failure = "Could not replace WAV file ";
            for (int delay = 1; ; delay *= 2)
            {
                if (cancelled())
                    return "WAV export cancelled.";
                try
                {
                    File.Move(temporary, target, overwrite: true);
                    cleanup = null;
                    return null;
                }
                catch (Exception ex) when (OperatingSystem.IsWindows() && delay <= 32
                    && ex is IOException or UnauthorizedAccessException && (ex.HResult & 0xffff) is 5 or 32 or 33)
                {
                    // Simultaneous renames on Windows can briefly exclude one another.
                    Thread.Sleep(delay);
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return failure + path + ": " + ex.Message;
        }
        finally
        {
            if (cleanup != null)
            {
                try { File.Delete(cleanup); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            }
        }
    }

    private static void WriteHeader(BinaryWriter writer, uint bytes, int sampleRate, int channels)
    {
        ushort blockAlign = (ushort)(channels * sizeof(short));
        writer.Write("RIFF"u8);
        writer.Write(36u + bytes);
        writer.Write("WAVEfmt "u8);
        writer.Write(16u);
        writer.Write((ushort)1); // linear PCM
        writer.Write((ushort)channels);
        writer.Write((uint)sampleRate);
        writer.Write((uint)sampleRate * blockAlign);
        writer.Write(blockAlign);
        writer.Write((ushort)16);
        writer.Write("data"u8);
        writer.Write(bytes);
    }
}
