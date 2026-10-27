using System.Runtime.InteropServices;
using System.Text.Json;
using SidFpNet10Player.App;
using SidFpNet10Player.Checks.Harness;
using SidFpNet10Player.Config;
using SidFpNet10Player.Hvsc;
using SidFpNet10Player.Interop;
using SidFpNet10Player.Model;
using SidFpNet10Player.Text;
using SidFpNet10Player.Tui;

namespace SidFpNet10Player.Checks.Sections;

/// <summary>The PCM cache render, its WAV export and cache playback.</summary>
internal static class CacheChecks
{
    public static void Run(CheckRunner r, TestEnv env)
    {
        if (!r.Section("PCM cache render", Needs.Player))
            return;

        r.Check("a short render completes, seeks, and writes a WAV", () =>
        {
            using var player = new SidPlayer(env.Roms);
            player.LoadSidFile(env.TunePath);

            string wav = Path.Combine(env.Scratch, "check.wav");
            try
            {
                player.StartCacheRender(TimeSpan.FromSeconds(3), wav);

                AudioCacheInfo info = Fixtures.WaitForCache(player, TimeSpan.FromSeconds(60));

                if (!info.Complete) return false;
                if (!File.Exists(wav) || new FileInfo(wav).Length < 1024) return false;

                player.SetCachePlayback(true);
                player.SeekCache(TimeSpan.FromSeconds(1));
                return player.CacheInfo.PlayingFromCache;
            }
            finally
            {
                try { if (File.Exists(wav)) File.Delete(wav); } catch { /* best effort */ }
            }
        }, "the render reports complete, the WAV is written, and cache playback engages");

        r.Check("a WAV exports to a path containing non-ASCII characters", () =>
        {
            // The bridge takes the path as UTF-8, but a narrow std::ofstream goes through
            // fopen and the process ANSI code page, so this failed for anyone whose
            // Windows profile name is not plain ASCII.
            string dir = Path.Combine(env.Scratch, "Müller-Jörg");
            Directory.CreateDirectory(dir);
            string wav = Path.Combine(dir, "Ein Fall für Zwei.wav");
            try
            {
                using var player = new SidPlayer(env.Roms);
                player.LoadSidFile(env.TunePath);
                player.StartCacheRender(TimeSpan.FromSeconds(2), wav);

                AudioCacheInfo info = Fixtures.WaitForCache(player, TimeSpan.FromSeconds(60));

                if (!info.Complete)
                {
                    Console.WriteLine("          render did not complete: " + info.LastError);
                    return false;
                }

                return File.Exists(wav) && new FileInfo(wav).Length > 1024;
            }
            finally
            {
                try { Directory.Delete(dir, recursive: true); } catch { /* best effort */ }
            }
        }, "the file is created and non-empty under a path with umlauts");

        r.Check("a render with no path produces a playable cache and writes no file", () =>
        {
            // Loading a tune prerenders to memory. It used to also write tens of megabytes
            // of WAV per tune into LocalAppData that nothing ever read back.
            using var player = new SidPlayer(env.Roms);
            player.LoadSidFile(env.TunePath);
            player.StartCacheRender(TimeSpan.FromSeconds(2), wavPath: null);

            AudioCacheInfo info = Fixtures.WaitForCache(player, TimeSpan.FromSeconds(60));

            return info.Complete && info.RenderedSamples > 0 && string.IsNullOrEmpty(info.WavPath);
        }, "the cache fills, and no WAV path is reported");

        r.Check("Space plays a PCM cache again once it has played to its end", () =>
        {
            // play() never rewound an exhausted cursor, so the first callback ended
            // the stream again and "Playing." was reported over silence.
            using var player = new SidPlayer(env.Roms);
            player.LoadSidFile(env.TunePath);
            player.StartCacheRender(TimeSpan.FromSeconds(1), wavPath: null);
            if (!Fixtures.WaitForCache(player, TimeSpan.FromSeconds(60)).Complete)
                return false;

            player.SeekCache(TimeSpan.FromMilliseconds(700));
            player.SetCachePlayback(true);
            player.Play();
            DateTime deadline = DateTime.UtcNow.AddSeconds(5);
            while (player.IsPlaying && DateTime.UtcNow < deadline)
                Thread.Sleep(20);
            bool ended = !player.IsPlaying && player.CurrentTime >= TimeSpan.FromMilliseconds(990);

            player.Play();
            Thread.Sleep(200);
            bool replaying = player.IsPlaying && player.CurrentTime < TimeSpan.FromMilliseconds(700);
            Console.WriteLine($"          ended {ended}, then playing {player.IsPlaying} at {player.CurrentTime.TotalMilliseconds:0} ms");
            return ended && replaying;
        }, "the cache ends at 1 s, and Play starts it over from the beginning");

        r.Check("exporting a complete cache writes it from memory, without rendering again or interrupting cache playback", () =>
        {
            // K used to throw the identical cache away and render the whole tune again,
            // dropping cache playback back to live on the way.
            using var player = new SidPlayer(env.Roms);
            player.LoadSidFile(env.TunePath);
            player.StartCacheRender(TimeSpan.FromSeconds(4), wavPath: null);
            AudioCacheInfo ready = Fixtures.WaitForCache(player, TimeSpan.FromSeconds(60));
            if (!ready.Complete)
                return false;

            player.SeekCache(TimeSpan.FromSeconds(1));
            player.SetCachePlayback(true);
            player.Play();

            // An earlier export at the same path is replaced only by a complete one.
            string wav = Path.Combine(env.Scratch, "export.wav");
            File.WriteAllText(wav, "an earlier export");
            player.StartCacheRender(TimeSpan.FromSeconds(4), wav);
            AudioCacheInfo during = player.CacheInfo;
            AudioCacheInfo done = Fixtures.WaitWhileRendering(player, TimeSpan.FromSeconds(60));
            long expected = 44 + (long)ready.RenderedSamples * sizeof(short);
            bool written = File.Exists(wav) && new FileInfo(wav).Length == expected && !File.Exists(wav + ".part");

            // A different length is a different cache, so that one is rendered.
            player.StartCacheRender(TimeSpan.FromSeconds(3), Path.Combine(env.Scratch, "other.wav"));
            AudioCacheInfo other = player.CacheInfo;
            player.CancelCacheRender();

            return during.Complete && during.PlayingFromCache && during.RenderedSamples == ready.RenderedSamples
                && done.Complete && done.LastResult == 0 && done.WavPath == wav && done.PlayingFromCache
                && written && !other.Complete;
        }, "playing from the complete cache throughout, the WAV holds exactly its samples, and a new length re-renders");

        r.Check("a cancelled WAV export leaves the file that was there before untouched", () =>
        {
            // The writer used to open the target with truncation and delete it on a
            // cancel, so exporting the same subtune again and cancelling destroyed
            // the earlier export. Cancelled on the export-only path, which opens the
            // file before it first looks at the cancel flag, so the old writer fails
            // this every time it is reached.
            using var player = new SidPlayer(env.Roms);
            player.LoadSidFile(env.TunePath);
            player.StartCacheRender(TimeSpan.FromSeconds(30), wavPath: null);
            if (!Fixtures.WaitForCache(player, TimeSpan.FromSeconds(120)).Complete)
                return false;

            string wav = Path.Combine(env.Scratch, "keep.wav");
            for (int attempt = 0; attempt < 5; attempt++)
            {
                File.WriteAllText(wav, "an earlier export");
                player.StartCacheRender(TimeSpan.FromSeconds(30), wav);
                player.CancelCacheRender();
                AudioCacheInfo after = player.CacheInfo;
                if (after.LastResult != 1)
                    continue;   // the export won the race and replaced the file; try again

                return File.ReadAllText(wav) == "an earlier export"
                    && !File.Exists(wav + ".part")
                    && after.Complete && string.IsNullOrEmpty(after.WavPath);
            }

            CheckRunner.Skip("every export finished before its cancel arrived");
            return false;
        }, "the earlier file keeps its content, no .part file is left, and the cache stays complete");

        r.Check("the synthetic tune is audible on both engines, so silent output cannot pass", () =>
        {
            // Every other check counts callbacks, chunks and file sizes; none looked at
            // a sample, and the CI tune used to be silent by construction.
            string tune = Path.Combine(env.Scratch, "audible.sid");
            File.WriteAllBytes(tune, Fixtures.AudiblePsid());
            using var player = new SidPlayer(env.Roms);
            bool ok = true;
            foreach (int engine in new[] { 0, 1 })
            {
                player.ApplySettings(player.Settings with { EmulationEngine = engine });
                player.LoadSidFile(tune);
                string wav = Path.Combine(env.Scratch, $"audible-{engine}.wav");
                player.StartCacheRender(TimeSpan.FromSeconds(1), wav);
                if (!Fixtures.WaitForCache(player, TimeSpan.FromSeconds(60)).Complete)
                    return false;

                short[] samples = Fixtures.WavSamples(wav);
                int peak = samples.Length == 0 ? 0 : samples.Max(s => Math.Abs((int)s));
                bool varies = samples.Distinct().Skip(1).Any();
                Console.WriteLine($"          {SettingsLabels.Pick(SettingsLabels.EmulationEngines, engine)}: {samples.Length} samples, peak {peak}");
                ok &= peak > 1000 && varies;
            }
            return ok;
        }, "a 1 s render on ReSIDfp and on SIDLite each peaks above 1000 and is not constant");

        r.Check("an absurd render length is clamped instead of attempting a huge allocation", () =>
        {
            using var player = new SidPlayer(env.Roms);
            player.LoadSidFile(env.TunePath);

            // Without the upper clamp this asks for roughly 800 GB of int16 samples.
            player.StartCacheRender(TimeSpan.FromMilliseconds(uint.MaxValue), null);
            AudioCacheInfo info = player.CacheInfo;
            player.CancelCacheRender();

            return info.Total <= TimeSpan.FromHours(1);
        }, "the reported total length is at most one hour");
    }
}
