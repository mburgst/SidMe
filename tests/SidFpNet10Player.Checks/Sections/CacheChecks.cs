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
