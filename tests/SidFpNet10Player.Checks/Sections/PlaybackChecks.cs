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

        r.Check("play starts, the device callback runs, and the clock advances", () =>
        {
            using var player = new SidPlayer(env.Roms);
            player.LoadSidFile(env.TunePath);
            player.Play();

            AudioDebugInfo first = player.AudioDebug;
            Thread.Sleep(600);
            AudioDebugInfo later = player.AudioDebug;

            if (!player.IsPlaying) return false;
            if (later.CallbackCount <= first.CallbackCount) return false;
            if (later.RenderChunkCount == 0) return false;
            if (player.CurrentTime <= TimeSpan.Zero) return false;
            return string.IsNullOrEmpty(later.LastError);
        }, "IsPlaying true, callback and chunk counters rising, CurrentTime above zero, no native error");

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
