using System.Buffers.Binary;
using SidFpNet10Player.Config;
using SidFpNet10Player.Model;

namespace SidFpNet10Player.Checks.Harness;

internal static class Fixtures
{
    /// <summary>Minimal PSID header, enough for libsidplayfp to try to parse it.</summary>
    public static byte[] Psid(int songs, int startSong, ushort load, int payload = 0, string magic = "PSID", ushort version = 2)
    {
        const int dataOffset = 0x7c;
        byte[] b = new byte[dataOffset + Math.Max(0, payload)];
        System.Text.Encoding.ASCII.GetBytes(magic).CopyTo(b, 0);
        BinaryPrimitives.WriteUInt16BigEndian(b.AsSpan(4), version);
        BinaryPrimitives.WriteUInt16BigEndian(b.AsSpan(6), dataOffset);
        BinaryPrimitives.WriteUInt16BigEndian(b.AsSpan(8), load);
        BinaryPrimitives.WriteUInt16BigEndian(b.AsSpan(10), load);
        BinaryPrimitives.WriteUInt16BigEndian(b.AsSpan(12), (ushort)(load + 3));
        BinaryPrimitives.WriteUInt16BigEndian(b.AsSpan(14), (ushort)songs);
        BinaryPrimitives.WriteUInt16BigEndian(b.AsSpan(16), (ushort)startSong);
        return b;
    }

    /// <summary>
    /// A valid, playable, silent PSID with two subtunes: init at $1000 and play at
    /// $1003 are both RTS. Stands in for a real tune where none is available.
    /// </summary>
    public static byte[] SilentPsid()
    {
        byte[] tune = Psid(songs: 2, startSong: 1, load: 0x1000, payload: 64);
        tune[0x7c] = 0x60;       // $1000 RTS (init)
        tune[0x7c + 3] = 0x60;   // $1003 RTS (play)
        return tune;
    }

    public static byte[] RandomBytes(int count)
    {
        byte[] b = new byte[count];
        System.Security.Cryptography.RandomNumberGenerator.Fill(b);
        return b;
    }

    public static string? FindTune()
    {
        // Use the same probe the app does, so this works off Windows too instead of
        // only looking at a hardcoded C:\C64\C64Music.
        string?[] roots = [AppConfigStore.DefaultHvscRootFolder, AppContext.BaseDirectory];

        foreach (string? candidate in roots)
        {
            if (string.IsNullOrEmpty(candidate)) continue;
            string root = candidate;
            if (!Directory.Exists(root)) continue;
            try
            {
                string? hit = Directory.EnumerateFiles(root, "*.sid", SearchOption.AllDirectories).FirstOrDefault();
                if (hit is not null) return hit;
            }
            catch (UnauthorizedAccessException) { /* keep looking */ }
            catch (IOException) { /* keep looking */ }
        }
        return null;
    }

    /// <summary>Waits for a cache render to stop, polling every 20 ms, and returns its final state.</summary>
    public static AudioCacheInfo WaitForCache(SidPlayer player, TimeSpan timeout)
    {
        DateTime deadline = DateTime.UtcNow + timeout;
        AudioCacheInfo info = player.CacheInfo;
        while (!info.Complete && info.Rendering && DateTime.UtcNow < deadline)
        {
            Thread.Sleep(20);
            info = player.CacheInfo;
        }
        return info;
    }
}
