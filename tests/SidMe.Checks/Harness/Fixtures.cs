using System.Buffers.Binary;
using System.Text;
using SidMe.Config;
using SidMe.Model;
using SidMe.Text;

namespace SidMe.Checks.Harness;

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
    public static byte[] SilentPsid(int songs = 2, int startSong = 1)
    {
        byte[] tune = Psid(songs: songs, startSong: startSong, load: 0x1000, payload: 64);
        tune[0x7c] = 0x60;       // $1000 RTS (init)
        tune[0x7c + 3] = 0x60;   // $1003 RTS (play)
        return tune;
    }

    /// <summary>
    /// A playable PSID with two subtunes that is not silent: init holds a triangle
    /// note of about 480 Hz at full sustain and volume, and play is an RTS. It
    /// stands in for a real tune where none is available. It used to be silent, so
    /// a bridge that produced only zeros passed every check on CI.
    /// </summary>
    public static byte[] AudiblePsid()
    {
        byte[] tune = Psid(songs: 2, startSong: 1, load: 0x1000, payload: 64);
        byte[] code =
        [
            0x4C, 0x06, 0x10,               // $1000 init: JMP $1006
            0x60, 0x00, 0x00,               // $1003 play: RTS
            0xA9, 0x0F, 0x8D, 0x18, 0xD4,   // $1006 LDA #$0F  STA $D418   volume 15, no filter
            0xA9, 0x20, 0x8D, 0x01, 0xD4,   //       LDA #$20  STA $D401   frequency high byte
            0xA9, 0xF0, 0x8D, 0x06, 0xD4,   //       LDA #$F0  STA $D406   sustain 15, release 0
            0xA9, 0x11, 0x8D, 0x04, 0xD4,   //       LDA #$11  STA $D404   triangle, gate on
            0x60,                           //       RTS
        ];
        code.CopyTo(tune, 0x7c);
        return tune;
    }

    /// <summary>
    /// Three held triangle notes, voice 1 to 3 at about 240, 480 and 960 Hz, whose
    /// play routine writes the control registers on every call, as most tunes do.
    /// </summary>
    public static byte[] ThreeVoicePsid()
    {
        byte[] tune = Psid(songs: 2, startSong: 1, load: 0x1000, payload: 128);
        byte[] code =
        [
            0x4C, 0x40, 0x10,               // $1000 init: JMP $1040
            0xA9, 0x11,                     // $1003 play: LDA #$11   triangle, gate on
            0x8D, 0x04, 0xD4, 0x8D, 0x0B, 0xD4, 0x8D, 0x12, 0xD4,   // STA $D404 $D40B $D412
            0x60,
        ];
        byte[] init =
        [
            0xA9, 0x0F, 0x8D, 0x18, 0xD4,   // $1040 volume 15
            0xA9, 0x10, 0x8D, 0x01, 0xD4,   //       frequencies
            0xA9, 0x20, 0x8D, 0x08, 0xD4,
            0xA9, 0x40, 0x8D, 0x0F, 0xD4,
            0xA9, 0xF0, 0x8D, 0x06, 0xD4, 0x8D, 0x0D, 0xD4, 0x8D, 0x14, 0xD4,   // sustain 15
            0x60,
        ];
        code.CopyTo(tune, 0x7c);
        init.CopyTo(tune, 0x7c + 0x40);
        return tune;
    }

    /// <summary>
    /// A held sawtooth of about 480 Hz through the low-pass filter at full
    /// resonance, the cutoff in the lower middle of its range: on a 6581 the filter
    /// caps decide where that cutoff lands. play is an RTS.
    /// </summary>
    public static byte[] FilteredPsid()
    {
        byte[] tune = Psid(songs: 1, startSong: 1, load: 0x1000, payload: 64);
        byte[] code =
        [
            0x4C, 0x06, 0x10,               // $1000 init: JMP $1006
            0x60, 0x00, 0x00,               // $1003 play: RTS
            0xA9, 0x00, 0x8D, 0x15, 0xD4,   // $1006 LDA #$00  STA $D415   cutoff, low bits
            0xA9, 0x30, 0x8D, 0x16, 0xD4,   //       LDA #$30  STA $D416   cutoff, high byte
            0xA9, 0xF1, 0x8D, 0x17, 0xD4,   //       LDA #$F1  STA $D417   resonance 15, voice 1 filtered
            0xA9, 0x1F, 0x8D, 0x18, 0xD4,   //       LDA #$1F  STA $D418   low-pass, volume 15
            0xA9, 0x20, 0x8D, 0x01, 0xD4,   //       LDA #$20  STA $D401   frequency high byte
            0xA9, 0xF0, 0x8D, 0x06, 0xD4,   //       LDA #$F0  STA $D406   sustain 15, release 0
            0xA9, 0x21, 0x8D, 0x04, 0xD4,   //       LDA #$21  STA $D404   sawtooth, gate on
            0x60,                           //       RTS
        ];
        code.CopyTo(tune, 0x7c);
        return tune;
    }

    /// <summary>A held note of pulse and sawtooth combined, at half pulse width; play is an RTS.</summary>
    public static byte[] PulseSawPsid()
    {
        byte[] tune = Psid(songs: 1, startSong: 1, load: 0x1000, payload: 64);
        byte[] code =
        [
            0x4C, 0x06, 0x10,               // $1000 init: JMP $1006
            0x60, 0x00, 0x00,               // $1003 play: RTS
            0xA9, 0x0F, 0x8D, 0x18, 0xD4,   // $1006 LDA #$0F  STA $D418   volume 15, no filter
            0xA9, 0x20, 0x8D, 0x01, 0xD4,   //       LDA #$20  STA $D401   frequency high byte
            0xA9, 0x08, 0x8D, 0x03, 0xD4,   //       LDA #$08  STA $D403   pulse width $800
            0xA9, 0xF0, 0x8D, 0x06, 0xD4,   //       LDA #$F0  STA $D406   sustain 15, release 0
            0xA9, 0x61, 0x8D, 0x04, 0xD4,   //       LDA #$61  STA $D404   pulse and sawtooth, gate on
            0x60,                           //       RTS
        ];
        code.CopyTo(tune, 0x7c);
        return tune;
    }

    /// <summary>A held sawtooth whose init takes the volume from X: 15 when X is 0, less or silent otherwise.</summary>
    public static byte[] VolumeFromXPsid()
    {
        byte[] tune = Psid(songs: 1, startSong: 1, load: 0x1000, payload: 64);
        byte[] code =
        [
            0x4C, 0x06, 0x10,               // $1000 init: JMP $1006
            0x60, 0x00, 0x00,               // $1003 play: RTS
            0x8A, 0x49, 0x0F,               // $1006 TXA  EOR #$0F
            0x29, 0x0F, 0x8D, 0x18, 0xD4,   //       AND #$0F  STA $D418
            0xA9, 0x20, 0x8D, 0x01, 0xD4,   //       LDA #$20  STA $D401   frequency high byte
            0xA9, 0xF0, 0x8D, 0x06, 0xD4,   //       LDA #$F0  STA $D406   sustain 15, release 0
            0xA9, 0x21, 0x8D, 0x04, 0xD4,   //       LDA #$21  STA $D404   sawtooth, gate on
            0x60,                           //       RTS
        ];
        code.CopyTo(tune, 0x7c);
        return tune;
    }

    /// <summary>
    /// A PSID v5 (libsidplayfp 3.2) with two silent subtunes whose own lengths,
    /// 0:07.5 and 1:02, end the file: four BCD bytes each, MM SS 0M MM.
    /// </summary>
    public static byte[] PsidV5WithSongLengths()
    {
        byte[] tune = SilentPsid(songs: 2);
        BinaryPrimitives.WriteUInt16BigEndian(tune.AsSpan(4), 5);              // version 5
        BinaryPrimitives.WriteUInt16BigEndian(tune.AsSpan(0x76), 1 << 10);     // flags: song lengths follow
        return [.. tune, 0x00, 0x07, 0x05, 0x00, 0x01, 0x02, 0x00, 0x00];
    }

    /// <summary>
    /// A PSID v5 that plays one held note on a Sound Expander's FM OPL chip, through
    /// $DF40 (register) and $DF50 (data), and leaves the SID silent.
    /// </summary>
    public static byte[] PsidV5WithFmOpl()
    {
        byte[] tune = Psid(songs: 1, startSong: 1, load: 0x1000, payload: 64);
        byte[] code =
        [
            0x4C, 0x06, 0x10,               // $1000 init: JMP $1006
            0x60, 0x00, 0x00,               // $1003 play: RTS
            0xA2, 0x0A,                     // $1006 LDX #10
            0xBD, 0x18, 0x10,               // $1008 LDA $1018,X   register
            0x8D, 0x40, 0xDF,               //       STA $DF40
            0xBD, 0x23, 0x10,               //       LDA $1023,X   value
            0x8D, 0x50, 0xDF,               //       STA $DF50
            0xCA,                           //       DEX
            0x10, 0xF1,                     //       BPL $1008
            0x60,                           // $1017 RTS
            // Written last to first, so the key-on in $B0 comes at the end.
            0xB0, 0xA0, 0x83, 0x63, 0x43, 0x23, 0x80, 0x60, 0x40, 0x20, 0xC0,
            0x31, 0x98, 0x00, 0xF0, 0x00, 0x21, 0x00, 0xF0, 0x10, 0x21, 0x00,
        ];
        code.CopyTo(tune, 0x7c);
        BinaryPrimitives.WriteUInt16BigEndian(tune.AsSpan(4), 5);              // version 5
        BinaryPrimitives.WriteUInt16BigEndian(tune.AsSpan(0x76), 1 << 11);     // flags: FM OPL
        return tune;
    }

    /// <summary>The 16-bit samples of a canonical 44-byte-header PCM WAV, as the bridge writes it.</summary>
    public static short[] WavSamples(string path)
    {
        byte[] bytes = File.ReadAllBytes(path);
        short[] samples = new short[Math.Max(0, (bytes.Length - 44) / 2)];
        for (int i = 0; i < samples.Length; i++)
            samples[i] = BinaryPrimitives.ReadInt16LittleEndian(bytes.AsSpan(44 + i * 2));
        return samples;
    }

    /// <summary>
    /// A PSID whose play routine counts its calls in $FB and runs into the illegal
    /// opcode $02 on the 64th, about 1.3 s in. libsidplayfp throws on it, so live
    /// playback fails partway through the tune rather than while starting.
    /// </summary>
    public static byte[] JamPsid()
    {
        byte[] tune = Psid(songs: 1, startSong: 1, load: 0x1000, payload: 32);
        byte[] code =
        [
            0x4C, 0x10, 0x10,   // $1000 init: JMP $1010
            0xE6, 0xFB,         // $1003 play: INC $FB
            0xA5, 0xFB,         //             LDA $FB
            0xC9, 0x40,         //             CMP #$40
            0xD0, 0x01,         //             BNE $100C
            0x02,               // $100B       JAM
            0x60,               // $100C       RTS
            0x00, 0x00, 0x00,
            0xA9, 0x00,         // $1010       LDA #$00
            0x85, 0xFB,         //             STA $FB
            0x60,               //             RTS
        ];
        code.CopyTo(tune, 0x7c);
        return tune;
    }

    /// <summary>
    /// An RSID with the C64 BASIC flag: load address $0801 in the data, init, play
    /// and speed zero as the format requires, and the program 10 GOTO 10.
    /// libsidplayfp runs it through the BASIC interpreter, which needs the real
    /// KERNAL and BASIC ROMs.
    /// </summary>
    public static byte[] BasicRsid()
    {
        byte[] tune = Psid(songs: 1, startSong: 1, load: 0, payload: 12, magic: "RSID");
        BinaryPrimitives.WriteUInt16BigEndian(tune.AsSpan(10), 0);        // init
        BinaryPrimitives.WriteUInt16BigEndian(tune.AsSpan(12), 0);        // play
        BinaryPrimitives.WriteUInt16BigEndian(tune.AsSpan(0x76), 0x0002); // flags: C64 BASIC
        byte[] program = [0x01, 0x08, 0x09, 0x08, 0x0A, 0x00, 0x89, 0x31, 0x30, 0x00, 0x00, 0x00];
        program.CopyTo(tune, 0x7c);
        return tune;
    }

    /// <summary>A PSID whose init routine is the illegal opcode $02, so it fails before a single frame plays.</summary>
    public static byte[] JamAtInitPsid()
    {
        byte[] tune = Psid(songs: 1, startSong: 1, load: 0x1000, payload: 16);
        tune[0x7c] = 0x02;       // $1000 init: JAM
        tune[0x7c + 3] = 0x60;   // $1003 play: RTS
        return tune;
    }

    /// <summary>
    /// A miniature HVSC in <paramref name="parent"/>/<paramref name="label"/>: tunes
    /// named <paramref name="names"/> in MUSICIANS/T, each listed with
    /// <paramref name="songs"/> subtunes of <paramref name="length"/> in
    /// DOCUMENTS/Songlengths.md5. Each is silent unless <paramref name="content"/>
    /// returns other bytes for its index. Returns the root and the tunes in name order.
    /// </summary>
    public static (string Root, string[] Tunes) ShortTuneCollection(string parent, string label, string[] names, int songs, string length,
        Func<int, byte[]?>? content = null)
    {
        string root = Path.Combine(parent, label);
        string folder = Path.Combine(root, "MUSICIANS", "T");
        Directory.CreateDirectory(folder);
        Directory.CreateDirectory(Path.Combine(root, "DOCUMENTS"));

        StringBuilder database = new("[Database]\n");
        string[] tunes = new string[names.Length];
        for (int i = 0; i < names.Length; i++)
        {
            byte[] data = content?.Invoke(i) ?? SilentPsid(songs);
            data[0x7c + 30] ^= (byte)(i + 1);   // unused in every fixture ($101E), so every MD5 differs
            tunes[i] = Path.Combine(folder, names[i]);
            File.WriteAllBytes(tunes[i], data);
            string md5 = Convert.ToHexString(System.Security.Cryptography.MD5.HashData(data)).ToLowerInvariant();
            database.Append($"; /MUSICIANS/T/{names[i]}\n{md5}={string.Join(' ', Enumerable.Repeat(length, songs))}\n");
        }

        File.WriteAllText(Path.Combine(root, "DOCUMENTS", "Songlengths.md5"), database.ToString(), SidCharset.HvscDocuments);
        return (root, tunes);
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

    /// <summary>
    /// Waits until nothing is rendering or writing, polling every 20 ms. Unlike
    /// <see cref="WaitForCache"/> this also waits out a WAV export of a cache that
    /// is complete from the start.
    /// </summary>
    public static AudioCacheInfo WaitWhileRendering(SidPlayer player, TimeSpan timeout)
    {
        DateTime deadline = DateTime.UtcNow + timeout;
        AudioCacheInfo info = player.CacheInfo;
        while (info.Rendering && DateTime.UtcNow < deadline)
        {
            Thread.Sleep(20);
            info = player.CacheInfo;
        }
        return info;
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
