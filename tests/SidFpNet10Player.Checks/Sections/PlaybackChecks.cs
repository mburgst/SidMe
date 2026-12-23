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

/// <summary>Live playback: the device callback, the render thread, the clock.</summary>
internal static class PlaybackChecks
{
    public static void Run(CheckRunner r, TestEnv env)
    {
        if (!r.Section("Live playback", Needs.Player))
            return;

        r.Check("play starts, the device callback runs, and the clock advances no faster than real time", () =>
        {
            using var player = new SidPlayer(env.Roms);
            player.LoadSidFile(env.TunePath);
            var sincePlay = System.Diagnostics.Stopwatch.StartNew();
            player.Play();

            AudioDebugInfo first = player.AudioDebug;
            Thread.Sleep(600);
            AudioDebugInfo later = player.AudioDebug;

            // The heard clock can lead wall time by a device period at most. Without
            // the ring's lead subtracted it would run over a second ahead, and on CI,
            // where the drift check is skipped, nothing else would notice.
            TimeSpan heard = player.CurrentTime;
            TimeSpan wall = sincePlay.Elapsed;
            Console.WriteLine($"          heard {heard.TotalSeconds:0.00} s after {wall.TotalSeconds:0.00} s");

            if (!player.IsPlaying) return false;
            if (later.CallbackCount <= first.CallbackCount) return false;
            if (later.RenderChunkCount == 0) return false;
            if (heard <= TimeSpan.Zero || heard > wall + TimeSpan.FromMilliseconds(300)) return false;
            return string.IsNullOrEmpty(later.LastError);
        }, "IsPlaying true, counters rising, CurrentTime above zero and within 0.3 s of wall time, no native error");

        r.Check("the player names the audio backend it plays through", () =>
        {
            // With no audio device miniaudio opens its null backend and plays silently,
            // and nothing on screen said so; the Audio row now names the backend.
            using var player = new SidPlayer(env.Roms);
            string backend = player.AudioBackend;
            Console.WriteLine($"          {backend}");
            return backend.Length > 0 && backend != "none";
        }, "a backend name from miniaudio, such as WASAPI, PulseAudio or Null");

        r.Check("what reaches the device is audible, follows the volume, and comes from the cache in cache mode", () =>
        {
            // Every other playback check counts callbacks and chunks. The device path,
            // ring, callback and volume scaling, could send silence and pass them all.
            string tune = Path.Combine(env.Scratch, "peak.sid");
            File.WriteAllBytes(tune, Fixtures.AudiblePsid());
            using var player = new SidPlayer(env.Roms);
            player.LoadSidFile(tune);
            player.Play();
            Thread.Sleep(400);
            int live = player.AudioDebug.OutputPeak;

            player.SetVolume(0f);
            Thread.Sleep(150);
            int muted = player.AudioDebug.OutputPeak;
            player.SetVolume(1f);

            player.StartCacheRender(TimeSpan.FromSeconds(2), wavPath: null);
            if (!Fixtures.WaitForCache(player, TimeSpan.FromSeconds(60)).Complete)
                return false;

            // Stopped first, which empties the live ring: still holding a second of
            // the same note, it let a device that ignored cache mode pass. And the
            // cache's own position has to move while it is heard.
            player.Stop();
            player.SeekCache(TimeSpan.FromMilliseconds(500));
            player.SetCachePlayback(true);
            player.Play();
            Thread.Sleep(150);
            int cached = player.AudioDebug.OutputPeak;
            AudioCacheInfo fromCache = player.CacheInfo;

            // No callback runs after the device stops to clear it, so a paused
            // player went on showing the level of its last block.
            player.Pause();
            int paused = player.AudioDebug.OutputPeak;

            Console.WriteLine($"          peak live {live}, at volume 0 {muted}, from the cache {cached} at {fromCache.Position.TotalSeconds:0.00} s, paused {paused}");
            return live > 1000 && muted == 0 && cached > 1000
                && fromCache.PlayingFromCache && fromCache.Position > TimeSpan.FromMilliseconds(500)
                && paused == 0;
        }, "a peak above 1000 live and from the cache, whose position moves meanwhile, and exactly 0 at volume 0 and once paused");

        r.Check("polling the UI properties while playing does not stall or fault the audio thread", () =>
        {
            using var player = new SidPlayer(env.Roms);
            player.LoadSidFile(env.TunePath);
            player.Play();

            // The TUI reads these every frame. They used to contend with the device
            // callback for the same lock, and the callback did the emulation inside it.
            ulong before = player.AudioDebug.CallbackCount;
            for (int i = 0; i < 400; i++)
            {
                _ = player.CurrentTime;
                _ = player.AudioDebug;
                _ = player.CacheInfo;
                _ = player.Settings;
            }
            Thread.Sleep(300);

            return player.IsPlaying && player.AudioDebug.CallbackCount > before;
        }, "the callback keeps running while the UI polls hard");

        r.Check("sustained playback under heavy UI polling stays free of buffer underruns", () =>
        {
            using var player = new SidPlayer(env.Roms);
            player.LoadSidFile(env.TunePath);
            player.Play();

            // The render thread must keep the ring ahead of the device for the whole run,
            // even while another thread hammers the lock the renderer needs.
            var stop = new ManualResetEventSlim();
            var poller = new Thread(() =>
            {
                while (!stop.IsSet)
                {
                    _ = player.AudioDebug;
                    _ = player.CurrentTime;
                    _ = player.Settings;
                }
            }) { IsBackground = true };
            poller.Start();

            // Let the device settle first. A few underruns can occur while the backend
            // opens a stream, especially with several devices already opened and closed in
            // this process. What matters is that none accumulate afterwards.
            Thread.Sleep(500);
            AudioDebugInfo settled = player.AudioDebug with { CurrentTimeAtSample = player.CurrentTime };
            var wall = System.Diagnostics.Stopwatch.StartNew();

            Thread.Sleep(2500);

            // Sampled before the poller is stopped, and against the measured interval.
            // Comparing with a nominal 2500 ms failed on a loaded machine whenever the
            // sleep overslept, which looked exactly like a clock running ahead.
            AudioDebugInfo info = player.AudioDebug with { CurrentTimeAtSample = player.CurrentTime };
            TimeSpan wallElapsed = wall.Elapsed;
            stop.Set();
            if (!poller.Join(5000))
                return false;   // never let the poller outlive the player it is calling into

            uint during = info.Underruns - settled.Underruns;

            // The reported clock must track what has been HEARD. engine_.timeMs() is
            // emulated time, i.e. the last sample rendered, and the ring holds over a
            // second of it, so without the buffered-lead subtraction this runs ahead.
            TimeSpan playedByClock = info.CurrentTimeAtSample - settled.CurrentTimeAtSample;
            TimeSpan drift = (playedByClock - wallElapsed).Duration();
            Console.WriteLine($"          clock advanced {playedByClock.TotalSeconds:0.00}s over {wallElapsed.TotalSeconds:0.00}s wall, drift {drift.TotalSeconds:0.00}s");
            Console.WriteLine($"          buffered={info.QueueSamples} samples, underruns {settled.Underruns} at start then +{during}, callbacks={info.CallbackCount}");

            return during == 0
                && info.CallbackCount > settled.CallbackCount
                && info.QueueSamples > 10_000
                && drift < TimeSpan.FromMilliseconds(600);
        }, "no new underruns over 2.5 s, the ring stays ahead, and the clock tracks wall time", Needs.RealtimeAudio);

        r.Check("playback resumes at full speed after a pause longer than the audio server's idle timeout", () =>
        {
            // PulseAudio suspends an idle sink after 5 s, and a stream that sat corked
            // through that came back consuming about two buffers a second: a full ring,
            // a frozen clock, near silence. The TUI hit it on every first play, because
            // the device is opened at startup and then idles while the user browses.
            using var player = new SidPlayer(env.Roms);
            player.LoadSidFile(env.TunePath);
            player.Play();
            Thread.Sleep(500);
            player.Pause();
            Thread.Sleep(6500);

            // Measure from when Play returns. On Windows, Play itself blocks for most of a
            // second after a pause this long, while the audio endpoint powers back up
            // inside ma_device_start; that is the OS, not a stall, and counting it as
            // playback time made this check fail whenever no other app held the endpoint.
            var startClock = System.Diagnostics.Stopwatch.StartNew();
            player.Play();
            TimeSpan startLatency = startClock.Elapsed;

            TimeSpan before = player.CurrentTime;
            var clock = System.Diagnostics.Stopwatch.StartNew();
            Thread.Sleep(2000);
            TimeSpan played = player.CurrentTime - before;
            double ratio = played.TotalSeconds / clock.Elapsed.TotalSeconds;
            Console.WriteLine($"          Play() returned after {startLatency.TotalMilliseconds:0} ms, then the clock advanced {played.TotalSeconds:0.00}s in {clock.Elapsed.TotalSeconds:0.00}s");
            return ratio > 0.75;
        }, "the clock advances at close to real time after the resume", Needs.RealtimeAudio);
    }
}
