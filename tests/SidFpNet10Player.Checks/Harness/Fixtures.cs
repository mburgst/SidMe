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

    /// <summary>
    /// About two dozen tunes spread across a collection: from a few folders at each
    /// level, first, middle and last, down to the first folder that holds tunes.
    /// Listing all 60,000 files took 15 s over a WSL /mnt mount.
    /// </summary>
    public static IEnumerable<string> SpreadSample(string root)
    {
        HashSet<string> seen = new(StringComparer.Ordinal);
        foreach (string top in new[] { "DEMOS", "GAMES", "MUSICIANS" }.Select(t => Path.Combine(root, t)).Where(Directory.Exists))
        {
            foreach (string tune in Descend(top, depth: 0))
            {
                if (seen.Add(tune))
                    yield return tune;
            }
        }

        if (LastTune(root) is string last && seen.Add(last))
            yield return last;

        static IEnumerable<string> Descend(string directory, int depth)
        {
            List<string> tunes = Directory.EnumerateFiles(directory, "*.sid").Order(StringComparer.Ordinal).ToList();
            if (tunes.Count > 0)
            {
                yield return tunes[0];
                yield return tunes[^1];
                yield break;
            }

            List<string> children = Directory.EnumerateDirectories(directory).Order(StringComparer.Ordinal).ToList();
            if (children.Count == 0 || depth > 4)
                yield break;

            int[] picks = depth == 0 ? [0, children.Count / 4, children.Count / 2, 3 * children.Count / 4, children.Count - 1] : [0, children.Count - 1];
            foreach (int pick in picks.Distinct())
            {
                foreach (string tune in Descend(children[pick], depth + 1))
                    yield return tune;
            }
        }
    }

    /// <summary>
    /// The tune that sorts last in the collection, found by descending into the last
    /// folder each time. Starts from the last music tree: HVSC's lower-case "update"
    /// folder sorts after the others and holds no tunes.
    /// </summary>
    public static string? LastTune(string root)
    {
        string? directory = new[] { "DEMOS", "GAMES", "MUSICIANS" }
            .Select(t => Path.Combine(root, t))
            .LastOrDefault(Directory.Exists);
        for (int depth = 0; directory is not null && depth < 8; depth++)
        {
            string? lastTune = Directory.EnumerateFiles(directory, "*.sid").Order(StringComparer.Ordinal).LastOrDefault();
            string? lastChild = Directory.EnumerateDirectories(directory).Order(StringComparer.Ordinal).LastOrDefault();
            if (lastChild is null)
                return lastTune;
            directory = lastChild;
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
