using System.Runtime.InteropServices;
using System.Text.Json;
using SidMe.App;
using SidMe.Checks.Harness;
using SidMe.Config;
using SidMe.Hvsc;
using SidMe.Interop;
using SidMe.Model;
using SidMe.Text;
using SidMe.Tui;

namespace SidMe.Checks.Sections;

/// <summary>The PCM cache render, its WAV export and cache playback.</summary>
internal static class CacheChecks
{
    public static void Run(CheckRunner r, TestEnv env)
    {
        if (!r.Section("PCM cache render", Needs.Player))
            return;

        r.Check("a memory request reuses active and complete renders, including an attached export", () =>
        {
            string tune = Path.Combine(env.Scratch, "reuse.sid");
            string wav = Path.Combine(env.Scratch, "reuse.wav");
            File.WriteAllBytes(tune, Fixtures.AudiblePsid());
            using var player = new SidPlayer(env.Roms, sampleRate: 0);
            player.LoadSidFile(tune);
            var length = TimeSpan.FromSeconds(4);
            player.StartCacheRender(length, wav);
            if (!SpinWait.SpinUntil(() => player.CacheInfo.RenderedSamples > 0, TimeSpan.FromSeconds(30)))
                return false;
            var before = player.CacheInfo;
            player.StartCacheRender(length, null);
            if (player.CacheInfo.RenderedSamples < before.RenderedSamples || player.CacheInfo.WavPath != wav
                || !Fixtures.WaitWhileRendering(player, TimeSpan.FromSeconds(60)).Complete)
                return false;
            player.TakeOverCache();
            player.SeekCache(TimeSpan.FromSeconds(2));
            player.StartCacheRender(length, null);
            if (player.CacheInfo is not { Complete: true, Rendering: false, PlayingFromCache: true }
                || player.CurrentTime != TimeSpan.FromSeconds(2) || player.SampleRate != 48_000
                || Fixtures.WavSamples(wav).Length != 4 * 48_000 * 2)
                return false;
            player.StartCacheRender(TimeSpan.FromSeconds(1), null);
            return Fixtures.WaitWhileRendering(player, TimeSpan.FromSeconds(30)).Total == TimeSpan.FromSeconds(1);
        }, "the export finishes at the reported default rate, a ready cursor is retained, a different length replaces it");

        r.Check("a running export keeps its destination and position when the same settings are reapplied", () =>
        {
            using var player = new SidPlayer(env.Roms);
            player.LoadSidFile(env.TunePath);
            var position = TimeSpan.FromMilliseconds(250);
            player.StartCacheRender(TimeSpan.FromSeconds(1), null);
            if (!Fixtures.WaitWhileRendering(player, TimeSpan.FromSeconds(30)).Complete)
                return false;
            player.SeekCache(position);
            player.SetCachePlayback(true);

            string first = Path.Combine(env.Scratch, "keep-destination.wav");
            string second = Path.Combine(env.Scratch, "wrong-destination.wav");
            var length = TimeSpan.FromSeconds(8);
            player.StartCacheRender(length, first);
            player.ApplySettings(player.Settings);
            player.StartCacheRender(length, first);
            if (player.CurrentTime != position || !player.CacheInfo.PlayingFromCache || !player.CacheInfo.Rendering)
                return false;
            try
            {
                player.StartCacheRender(length, second);
                return false;
            }
            catch (InvalidOperationException ex) when (ex.Message.Contains("destination", StringComparison.Ordinal)) { }

            var done = Fixtures.WaitWhileRendering(player, TimeSpan.FromSeconds(60));
            return done is { Complete: true, LastResult: 0 } && done.WavPath == first
                && player.CurrentTime == position && File.Exists(first) && !File.Exists(second);
        }, "a different WAV path is rejected and the original file completes at the same paused position");

        r.Check("shortening complete PCM keeps exact frames and the cursor across output formats", () =>
        {
            string tune = Path.Combine(env.Scratch, "shorten.sid");
            File.WriteAllBytes(tune, Fixtures.ThreeVoicePsid());
            foreach (var (rate, stereo) in new[] { (44_100, true), (48_000, false) })
            {
                using var player = new SidPlayer(env.Roms, rate, stereo);
                player.LoadSidFile(tune);
                var longer = TimeSpan.FromSeconds(2);
                var shorter = TimeSpan.FromMilliseconds(1005);
                string original = Path.Combine(env.Scratch, $"original-{rate}.wav");
                string cut = Path.Combine(env.Scratch, $"cut-{rate}.wav");
                player.StartCacheRender(longer, original);
                if (!Fixtures.WaitWhileRendering(player, TimeSpan.FromSeconds(60)).Complete)
                    return false;
                player.SetCachePlayback(true);
                var position = TimeSpan.FromMilliseconds(500);
                player.SeekCache(position);
                player.StartCacheRender(shorter, cut);
                if (!player.CacheInfo.Complete || player.CurrentTime != position)
                    return false;
                var result = Fixtures.WaitWhileRendering(player, TimeSpan.FromSeconds(30));
                int count = rate * 1005 / 1000 * (stereo ? 2 : 1);
                var prefix = Fixtures.WavSamples(cut);
                if (result.LastResult != 0 || result.Total != shorter || result.RenderedSamples != (ulong)count
                    || prefix.Length != count || !prefix.Any(x => x != 0)
                    || !prefix.AsSpan().SequenceEqual(Fixtures.WavSamples(original).AsSpan(0, count)))
                    return false;

                var tiny = TimeSpan.FromMilliseconds(375);
                player.StartCacheRender(tiny, null);
                if (player.CacheInfo is not { Complete: true, Rendering: false, PlayingFromCache: true, WavPath.Length: 0 }
                    || player.CurrentTime != tiny)
                    return false;

                player.SetMutedVoices(15);
                string muted = Path.Combine(env.Scratch, $"muted-{rate}.wav");
                player.StartCacheRender(TimeSpan.FromMilliseconds(250), muted);
                if (!Fixtures.WaitWhileRendering(player, TimeSpan.FromSeconds(30)).Complete
                    || Fixtures.WavSamples(muted).AsSpan().SequenceEqual(prefix.AsSpan(0, rate / 4 * (stereo ? 2 : 1))))
                    return false;
            }
            return true;
        }, "no new render, exact 1005 ms prefix, clamp a later cursor, discard old WAV status and re-render a changed mix");

        r.Check("a backward jump that cannot reach the cache keeps live playback running", () =>
        {
            var (root, tunes) = Fixtures.ShortTuneCollection(env.Scratch, "seek-overrun", ["Click.sid"], 1, "0:00.250");
            using var session = new PlayerSession(new SidPlayer(env.Roms),
                new AppConfiguration { Volume = 0, AutoAdvance = false, HvscRootFolder = root }, env.Roms);
            session.Reopen(tunes[0], 1);
            var player = session.Player;
            if (!player.IsPlaying)
                session.TogglePlay();
            if (!SpinWait.SpinUntil(() => player.CacheInfo.Complete && player.CurrentTime.TotalMilliseconds >= 400,
                    TimeSpan.FromSeconds(20)))
                return false;
            string message = session.ToggleCacheSource();
            session.Seek(TimeSpan.FromMilliseconds(-50));
            if (!message.Contains("00:00.250", StringComparison.Ordinal) || !player.IsPlaying || player.CacheInfo.PlayingFromCache)
                return false;
            session.TogglePlay();
            session.Seek(-player.CurrentTime);
            if (!player.CacheInfo.PlayingFromCache || player.CurrentTime != TimeSpan.Zero)
                return false;
            session.Seek(1);
            return player.CurrentTime == TimeSpan.FromMilliseconds(250);
        }, "stay live beyond the last frame, allow a jump into the cache and a deliberate seek to its end");

        r.Check("switching mixes requires one playable frame and seeking by milliseconds is stable", () =>
        {
            foreach (int rate in new[] { 44_100, 48_000 })
            foreach (bool stereo in new[] { false, true })
            {
                using var player = new SidPlayer(env.Roms, rate, stereo);
                player.LoadSidFile(env.TunePath);
                player.StartCacheRender(TimeSpan.FromMilliseconds(1005), null);
                player.StartCompare(player.Settings, TimeSpan.FromMilliseconds(250));
                if (!SpinWait.SpinUntil(() => player.CacheInfo.Complete && player.CompareInfo.Complete, TimeSpan.FromSeconds(60)))
                    return false;
                player.SetCachePlayback(true);
                for (int ms = 0; ms <= 1005; ++ms)
                {
                    var target = TimeSpan.FromMilliseconds(ms);
                    player.SeekCache(target);
                    player.SeekCache(player.CurrentTime);
                    if (player.CurrentTime != target || player.CacheInfo.Position != target)
                        return false;
                }
                player.SeekCache(TimeSpan.FromMilliseconds(250));
                try { player.SelectCompared(true); return false; }
                catch (InvalidOperationException ex) when (ex.Message.Contains("00:00.250", StringComparison.Ordinal)) { }
                if (player.CompareInfo.HeardOther || player.CurrentTime.TotalMilliseconds != 250)
                    return false;
                player.SeekCache(TimeSpan.FromMilliseconds(249));
                if (!player.SelectCompared(true) || !player.CompareInfo.HeardOther || player.CurrentTime.TotalMilliseconds != 249)
                    return false;
            }
            return true;
        }, "reject the exact end of B, keep A, and allow the preceding millisecond in mono and stereo");

        r.Check("Space restarts at the final cursor during a remix, including after cancellation", () =>
        {
            using var player = new SidPlayer(env.Roms);
            player.SetVolume(0);
            player.LoadSidFile(env.TunePath);
            var length = TimeSpan.FromSeconds(4);
            player.StartCacheRender(length, null);
            if (!Fixtures.WaitWhileRendering(player, TimeSpan.FromSeconds(60)).Complete)
                return false;
            player.SetCachePlayback(true);
            foreach (bool cancel in new[] { false, true })
            {
                player.SeekCache(length);
                player.SetMutedVoices(cancel ? 0u : 1u);
                player.StartCacheRender(length, null);
                if (cancel)
                    player.CancelCacheRender();
                player.Play();
                if (!SpinWait.SpinUntil(() => player.IsPlaying && player.CurrentTime > TimeSpan.Zero
                        && player.CurrentTime < length, TimeSpan.FromSeconds(10)))
                    return false;
                player.Pause();
                if (!Fixtures.WaitWhileRendering(player, TimeSpan.FromSeconds(60)).Complete)
                    return false;
            }
            return true;
        }, "Space at the real end starts the new voice mix at zero and can recover a cancelled empty prefix");

        r.Check("switching from A or B prepares only a bounded live reserve and supplies the first block", () =>
        {
            using var player = new SidPlayer(env.Roms);
            player.SetVolume(0);
            player.LoadSidFile(env.TunePath);
            var length = TimeSpan.FromSeconds(3);
            player.StartCacheRender(length, null);
            player.StartCompare(player.Settings with { ForceSidModel = true, DefaultSidModel = 1 }, length);
            if (!SpinWait.SpinUntil(() => player.CacheInfo.Complete && player.CompareInfo.Complete, TimeSpan.FromSeconds(60)))
                return false;
            foreach (bool other in new[] { false, true })
            {
                player.Stop();
                player.SetCachePlayback(true);
                if (other && !player.SelectCompared(true))
                    return false;
                player.SeekCache(TimeSpan.FromSeconds(1));
                if (player.AudioDebug.QueueSamples != 0)
                    return false;
                player.Play();
                if (!SpinWait.SpinUntil(() => player.AudioDebug.QueueSamples >= 24_000, TimeSpan.FromSeconds(10)))
                    return false;
                var buffered = player.AudioDebug;
                Thread.Sleep(80);
                if (buffered.QueueSamples >= 40_384 || player.AudioDebug.RenderChunkCount != buffered.RenderChunkCount)
                    return false;
                player.SetCachePlayback(false);
                var ready = player.AudioDebug;
                if (!SpinWait.SpinUntil(() => player.CurrentTime.TotalMilliseconds >= 50, TimeSpan.FromSeconds(10)))
                    return false;
                var after = player.AudioDebug;
                Console.WriteLine($"          from {(other ? 'B' : 'A')}, ring {buffered.QueueSamples} to {ready.QueueSamples}, underruns +{after.Underruns - buffered.Underruns}");
                if (player.CacheInfo.PlayingFromCache || !player.IsPlaying || env.RealtimeAudio && after.Underruns != buffered.Underruns)
                    return false;
            }
            player.Stop();
            player.SetCachePlayback(true);
            player.Play();
            if (!SpinWait.SpinUntil(() => player.AudioDebug.QueueSamples >= 24_000, TimeSpan.FromSeconds(10)))
                return false;
            player.Pause();
            player.SetMutedVoices(1u);
            if (player.AudioDebug.QueueSamples != 0)
                return false;
            player.SetMutedVoices(0u);
            // M can arrive just before the cache ends. A short tail may
            // finish while priming or even before the call on a slow host.
            // Once priming actually began, the live source must be running.
            player.Stop();
            player.SetCachePlayback(true);
            player.Play();
            player.SeekCache(length - TimeSpan.FromMilliseconds(50));
            var before = player.AudioDebug;
            player.SetCachePlayback(false);
            if (player.AudioDebug.RenderChunkCount > before.RenderChunkCount && !player.IsPlaying && player.AudioDebug.PcmEnds == before.PcmEnds)
                return false;

            player.Stop();
            player.SetCachePlayback(true);
            player.SeekCache(TimeSpan.FromSeconds(1));
            player.SetCachePlayback(false);
            return !player.IsPlaying && player.CurrentTime == TimeSpan.Zero && player.AudioDebug.QueueSamples == 0;
        }, "M primes a cold ring before unmuting live output, but a paused switch leaves the engine idle");

        r.Check("a failed first live Play discards its unplayed samples before a retry or M", () =>
        {
            string path = Path.Combine(env.Scratch, "jam-in-first-play.sid");
            byte[] sid = Fixtures.JamPsid();
            sid[0x7c + 8] = 9;
            File.WriteAllBytes(path, sid);
            using var player = new SidPlayer(env.Roms);
            player.SetVolume(0);
            player.LoadSidFile(path);
            player.StartCacheRender(TimeSpan.FromSeconds(1), null);
            var prefix = Fixtures.WaitWhileRendering(player, TimeSpan.FromSeconds(30));
            if (prefix.LastResult >= 0 || prefix.RenderedSamples == 0)
                return false;

            bool Rejected(Action action)
            {
                try { action(); return false; }
                catch (InvalidOperationException)
                {
                    return !player.IsPlaying && player.CurrentTime == TimeSpan.Zero
                        && player.AudioDebug is { QueueSamples: 0, RenderChunkCount: > 1 };
                }
            }

            if (!Rejected(player.Play) || !Rejected(player.Play))
                return false;
            player.SetCachePlayback(true);
            if (!Rejected(() => player.SetCachePlayback(false)) || !player.CacheInfo.PlayingFromCache)
                return false;
            player.SetMutedVoices(1u);
            player.SetCachePlayback(false);
            ulong before = player.AudioDebug.RenderChunkCount;
            if (!Rejected(player.Play) || player.AudioDebug.RenderChunkCount <= before)
                return false;
            player.Stop();
            if (!Rejected(player.Play))
                return false;
            File.WriteAllBytes(path, Fixtures.SilentPsid());
            player.LoadSidFile(path);
            player.Play();
            return player.IsPlaying && SpinWait.SpinUntil(() => player.CurrentTime > TimeSpan.Zero, TimeSpan.FromSeconds(5));
        }, "no stale samples on direct retry, preserve PCM on M, a new mask reinitializes the engine and a healthy tune plays");

        r.Check("the live reserve and a late JAM start consistently across playback formats", () =>
        {
            string healthy = Path.Combine(env.Scratch, "format-good.sid");
            string faulty = Path.Combine(env.Scratch, "format-jam.sid");
            File.WriteAllBytes(healthy, Fixtures.SilentPsid());
            byte[] sid = Fixtures.JamPsid();
            sid[0x7c + 8] = 18; // about 334 ms: after the initial reserve, before the live high-water mark
            File.WriteAllBytes(faulty, sid);
            foreach (var (rate, stereo) in new[] { (32_000, false), (44_100, false), (48_000, true), (96_000, true) })
            {
                using var player = new SidPlayer(env.Roms, rate, stereo);
                player.SetVolume(0);
                player.ApplySettings(player.Settings with { PowerOnDelay = 1000 });
                player.LoadSidFile(healthy);
                player.StartCacheRender(TimeSpan.FromSeconds(2), null);
                if (!Fixtures.WaitWhileRendering(player, TimeSpan.FromSeconds(30)).Complete)
                    return false;
                player.SetCachePlayback(true);
                player.Play();
                int channels = stereo ? 2 : 1;
                int target = rate / 4 * channels;
                if (!SpinWait.SpinUntil(() => player.AudioDebug.QueueSamples >= target, TimeSpan.FromSeconds(10)))
                    return false;
                player.Pause();
                long queued = player.AudioDebug.QueueSamples;
                if (queued < target || queued > target + rate / 30 * channels || queued % channels != 0)
                    return false;
                player.Stop();
                player.LoadSidFile(faulty);
                player.Play();
                if (!SpinWait.SpinUntil(() => !player.IsPlaying, TimeSpan.FromSeconds(10))
                    || player.CurrentTime.TotalMilliseconds is < 300 or > 400)
                    return false;
            }
            return true;
        }, "250 ms plus at most one block on PCM, and a live start followed by the same playable prefix");

        r.Check("M keeps usable PCM after a later live failure has exhausted its tail", () =>
        {
            string path = Path.Combine(env.Scratch, "jam-after-start.sid");
            byte[] sid = Fixtures.JamPsid();
            sid[0x7c + 8] = 120; // about 2.4 s, well after the initial live reserve
            File.WriteAllBytes(path, sid);
            using var session = new PlayerSession(new SidPlayer(env.Roms),
                new AppConfiguration { AutoAdvance = false, Volume = 0, HvscRootFolder = null }, env.Roms);
            var player = session.Player;
            session.Reopen(path, 1);
            var prefix = Fixtures.WaitWhileRendering(player, TimeSpan.FromSeconds(30));
            if (prefix.LastResult >= 0 || prefix.Rendered < TimeSpan.FromSeconds(1))
                return false;
            session.TogglePlay();
            if (!SpinWait.SpinUntil(() => !player.IsPlaying, TimeSpan.FromSeconds(15))
                || player.AudioDebug.QueueSamples != 0 || player.CurrentTime != prefix.Rendered)
                return false;
            try { session.Poll(); return false; }
            catch (InvalidOperationException ex) when (ex.Message.Contains("Playback stopped", StringComparison.Ordinal)) { }

            long generation = session.RenderGeneration;
            for (int attempt = 0; attempt < 2; attempt++)
                if (!session.ToggleCacheSource().Contains("Seek back", StringComparison.Ordinal)
                    || session.RenderGeneration != generation || player.CacheInfo.Rendering)
                    return false;

            var position = TimeSpan.FromMilliseconds(200);
            session.Seek(position - player.CurrentTime);
            for (int attempt = 0; attempt < 3; attempt++)
                if (!session.Seek(1).Contains("Seek back", StringComparison.Ordinal)
                    || player.CurrentTime != position || session.RenderGeneration != generation || player.CacheInfo.Rendering)
                    return false;
            session.Seek(TimeSpan.FromMilliseconds(-100));
            session.Seek(TimeSpan.FromMilliseconds(100));
            if (player.CurrentTime != position || session.RenderGeneration != generation)
                return false;
            foreach (bool playing in new[] { false, true })
            {
                if (playing) session.TogglePlay();
                try { session.ToggleCacheSource(); return false; }
                catch (InvalidOperationException ex) when (ex.Message.Contains("emulation error", StringComparison.Ordinal)) { }
                if (!player.CacheInfo.PlayingFromCache || player.IsPlaying != playing
                    || (!playing && player.CurrentTime != position))
                    return false;
            }
            session.Stop();
            session.ToggleCacheSource();
            if (!player.CacheInfo.PlayingFromCache || session.RenderGeneration != generation)
                return false;
            session.ToggleCacheSource();
            return !player.CacheInfo.PlayingFromCache && !player.IsPlaying && player.CurrentTime == TimeSpan.Zero;
        }, "no render loop at the failed end, reject M both paused and playing, and reset the live engine on Stop");

        r.Check("a failed cold live prefill cannot replace playable PCM, even on a repeated M", () =>
        {
            string path = Path.Combine(env.Scratch, "jam-in-prefill.sid");
            byte[] sid = Fixtures.JamPsid();
            sid[0x7c + 8] = 9; // Trip the existing CMP on call 9, inside the 250 ms initial reserve.
            File.WriteAllBytes(path, sid);
            using var player = new SidPlayer(env.Roms);
            player.SetVolume(0);
            player.LoadSidFile(path);
            player.StartCacheRender(TimeSpan.FromSeconds(1), null);
            var prefix = Fixtures.WaitWhileRendering(player, TimeSpan.FromSeconds(30));
            if (prefix.LastResult >= 0 || prefix.RenderedSamples == 0)
                return false;
            player.SetCachePlayback(true);
            // The cache itself is a short prefix. Repeat it on slow hosts
            // until the background producer has reached the same failure.
            if (!SpinWait.SpinUntil(() =>
            {
                if (!player.IsPlaying)
                    player.Play();
                return player.AudioDebug is { RenderChunkCount: > 1, QueueSamples: 0 };
            }, TimeSpan.FromSeconds(10)))
                return false;
            player.Pause();
            for (int attempt = 0; attempt < 2; attempt++)
            {
                try { player.SetCachePlayback(false); return false; }
                catch (InvalidOperationException) { }
                if (!player.CacheInfo.PlayingFromCache || player.AudioDebug.QueueSamples != 0)
                    return false;
            }
            player.SetMutedVoices(1u);
            player.SetCachePlayback(false);
            player.Stop();
            return !player.CacheInfo.PlayingFromCache && player.AudioDebug.QueueSamples == 0 && player.CurrentTime == TimeSpan.Zero;
        }, "discard the failed live prefix, keep PCM on both attempts and reset on a voice change or stop");

        r.Check("waiting at a seek ahead of a growing mix is separate from starvation and natural ends", () =>
        {
            using var player = new SidPlayer(env.Roms);
            player.LoadSidFile(env.TunePath);
            player.StartCacheRender(TimeSpan.FromSeconds(1), null);
            if (!Fixtures.WaitWhileRendering(player, TimeSpan.FromSeconds(30)).Complete)
                return false;
            player.SetCachePlayback(true);
            player.StartCacheRender(TimeSpan.FromMinutes(10), null);
            var position = TimeSpan.FromMinutes(9);
            player.SeekCache(position);
            player.Play();
            if (!SpinWait.SpinUntil(() => player.AudioDebug.PcmWaits > 1, TimeSpan.FromSeconds(10)))
                return false;
            player.Pause();
            var debug = player.AudioDebug;
            return debug is { PcmWaits: > 1, PcmUnderruns: 0, PcmEnds: 0, Underruns: 0 }
                && player.CurrentTime == position && player.CacheInfo.Rendering;
        }, "the cursor waits for its requested audio and only the PCM wait counter advances");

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

        r.Check("fractional stereo frames at 44.1 kHz are rounded down in the cache and WAV", () =>
        {
            string tune = Path.Combine(env.Scratch, "alignment.sid");
            string wav = Path.Combine(env.Scratch, "alignment.wav");
            File.WriteAllBytes(tune, Fixtures.AudiblePsid());
            using var player = new SidPlayer(env.Roms, sampleRate: 44_100, stereo: true);
            player.LoadSidFile(tune);
            player.StartCacheRender(TimeSpan.FromMilliseconds(1005), wav);
            AudioCacheInfo info = Fixtures.WaitWhileRendering(player, TimeSpan.FromSeconds(60));
            const int frames = 44_100 * 1005 / 1000;
            player.SeekCache(TimeSpan.FromMilliseconds(1005));
            player.SetCachePlayback(true);
            using var reader = new BinaryReader(File.OpenRead(wav));
            reader.BaseStream.Position = 32;
            ushort align = reader.ReadUInt16();
            reader.BaseStream.Position = 40;
            uint bytes = reader.ReadUInt32();
            Console.WriteLine($"          {info.RenderedSamples} samples, {bytes} bytes, {align} bytes per frame");
            return info.Complete && info.LastResult == 0 && info.RenderedSamples == frames * 2
                && info.TotalSamples == info.RenderedSamples && align == 4 && bytes == frames * align
                && info.Rendered == info.Total && player.CurrentTime == TimeSpan.FromMilliseconds(1005)
                && reader.BaseStream.Length == 44 + bytes;
        }, "44,320 complete frames, 177,280 data bytes, no dangling channel");

        r.Check("a sub-second render exports the requested duration", () =>
        {
            using var player = new SidPlayer(env.Roms);
            string file = Path.Combine(env.Scratch, "half-second.sid");
            string wav = Path.ChangeExtension(file, ".wav");
            File.WriteAllBytes(file, Fixtures.SilentPsid());
            player.LoadSidFile(file);
            player.StartCacheRender(TimeSpan.FromMilliseconds(500), wav);
            var info = Fixtures.WaitWhileRendering(player, TimeSpan.FromSeconds(15));
            return info.Complete && info.Total == TimeSpan.FromMilliseconds(500) && info.Rendered == info.Total
                && info.RenderedSamples == 48_000 && new FileInfo(wav).Length == 44 + 96_000;
        }, "half a second at 48 kHz stereo in both the cache and the file");

        r.Check("a rejected subtune leaves the current position, both caches and the selected mix intact", () =>
        {
            using var player = new SidPlayer(env.Roms);
            string path = Path.Combine(env.Scratch, "subtune-keeps-cache.sid");
            File.WriteAllBytes(path, Fixtures.SilentPsid(2));
            player.LoadSidFile(path, 1);
            var duration = TimeSpan.FromSeconds(2);
            player.StartCacheRender(duration, null);
            player.StartCompare(player.Settings with { FilterEnabled = !player.Settings.FilterEnabled }, duration);
            if (!SpinWait.SpinUntil(() => player.CacheInfo.Complete && player.CompareInfo.Complete, TimeSpan.FromSeconds(60))
                || !player.SelectCompared(true))
                return false;
            player.SeekCache(TimeSpan.FromMilliseconds(900));
            try
            {
                player.SetSubtune(3);
                return false;
            }
            catch (InvalidOperationException ex) when (ex.Message.Contains("Invalid subtune", StringComparison.Ordinal))
            {
                return player.CurrentInfo.CurrentSong == 1 && player.CurrentTime == TimeSpan.FromMilliseconds(900)
                    && player.CacheInfo is { Complete: true, PlayingFromCache: true }
                    && player.CompareInfo is { Complete: true, HeardOther: true }
                    && player.SelectCompared(false) && player.CurrentTime == TimeSpan.FromMilliseconds(900);
            }
        }, "song 1 remains on B at 900 ms and switching back to A keeps the exact position");

        r.Check("exporting a cancelled partial cache preserves the cursor and produces one complete waveform", () =>
        {
            using var player = new SidPlayer(env.Roms);
            string file = Path.Combine(env.Scratch, "resume.sid");
            string wav = Path.ChangeExtension(file, ".wav");
            string reference = Path.Combine(env.Scratch, "whole.wav");
            File.WriteAllBytes(file, Fixtures.ThreeVoicePsid());
            player.LoadSidFile(file);
            var duration = TimeSpan.FromSeconds(8);
            player.StartCacheRender(duration, null);
            // Cross two PCM blocks before cancelling, including a seek into
            // the second one. Resumption must also fill the partial last block.
            if (!SpinWait.SpinUntil(() => player.CacheInfo.Rendered.TotalSeconds >= 1.5, TimeSpan.FromSeconds(30)))
                return false;
            player.SeekCache(TimeSpan.FromMilliseconds(900));
            player.SetCachePlayback(true);
            player.CancelCacheRender();
            var partial = player.CacheInfo;
            if (partial.Complete)
                CheckRunner.Skip("the worker completed before it could be cancelled");
            player.StartCacheRender(duration, wav);
            var resumed = player.CacheInfo;
            if (!resumed.PlayingFromCache || resumed.Position != TimeSpan.FromMilliseconds(900)
                || resumed.RenderedSamples < partial.RenderedSamples
                || !Fixtures.WaitWhileRendering(player, TimeSpan.FromSeconds(60)).Complete)
                return false;
            // Change the length first so the reference cannot reuse this cache.
            player.StartCacheRender(TimeSpan.FromSeconds(1), null);
            player.StartCacheRender(duration, reference);
            return Fixtures.WaitWhileRendering(player, TimeSpan.FromSeconds(60)).Complete
                && File.ReadAllBytes(wav).AsSpan().SequenceEqual(File.ReadAllBytes(reference));
        }, "same samples as a fresh uninterrupted render, without duplicating the prefix");

        r.Check("two players can export to the same WAV without sharing a temporary file", () =>
        {
            string folder = Directory.CreateDirectory(Path.Combine(env.Scratch, "parallel-wav")).FullName;
            string wav = Path.Combine(folder, "shared.wav");
            string oldPart = wav + ".part";
            File.WriteAllText(oldPart, "another writer");
            using var first = new SidPlayer(env.Roms);
            using var second = new SidPlayer(env.Roms);
            TimeSpan length = TimeSpan.FromSeconds(2);
            TimeSpan timeout = TimeSpan.FromSeconds(60);

            byte[] Render(SidPlayer player, string name, byte[] tune)
            {
                string path = Path.Combine(folder, name);
                File.WriteAllBytes(path + ".sid", tune);
                player.LoadSidFile(path + ".sid");
                player.StartCacheRender(length, path + ".wav");
                if (Fixtures.WaitWhileRendering(player, timeout) is not { Complete: true, LastResult: 0 })
                    throw new InvalidOperationException("The reference WAV did not render.");
                return File.ReadAllBytes(path + ".wav");
            }

            byte[] a = Render(first, "one", Fixtures.AudiblePsid());
            byte[] b = Render(second, "two", Fixtures.ThreeVoicePsid());
            if (a.AsSpan().SequenceEqual(b))
                return false;
            // Both exports now use cached audio. Repeat the race at the final
            // rename without spending time on another pair of renders.
            for (int attempt = 0; attempt < 12; attempt++)
            {
                File.Delete(wav);
                first.StartCacheRender(length, wav);
                second.StartCacheRender(length, wav);
                var one = Fixtures.WaitWhileRendering(first, timeout);
                var two = Fixtures.WaitWhileRendering(second, timeout);
                if (one.Rendering || two.Rendering || one.LastResult != 0 || two.LastResult != 0)
                {
                    Console.WriteLine($"          pair {attempt + 1}: {one.LastResult} {one.LastError} / {two.LastResult} {two.LastError}");
                    return false;
                }
                byte[] result = File.ReadAllBytes(wav);
                if (!a.AsSpan().SequenceEqual(result) && !b.AsSpan().SequenceEqual(result))
                    return false;
            }
            return Directory.EnumerateFiles(folder, "*.part").SequenceEqual([oldPart]) && File.ReadAllText(oldPart) == "another writer";
        }, "one complete export at the destination, both writers done, the unrelated .part file untouched");

        if (OperatingSystem.IsWindows())
        {
            r.Check("a persistent Windows lock on the WAV still reports failure and preserves the earlier file", () =>
            {
                string folder = Directory.CreateDirectory(Path.Combine(env.Scratch, "locked-wav")).FullName;
                string wav = Path.Combine(folder, "locked.wav"), sid = Path.Combine(folder, "trial.sid");
                File.WriteAllText(wav, "earlier export");
                File.WriteAllBytes(sid, Fixtures.SilentPsid());
                using var player = new SidPlayer(env.Roms);
                player.LoadSidFile(sid);
                using var held = File.Open(wav, FileMode.Open, FileAccess.Read, FileShare.Read);
                player.StartCacheRender(TimeSpan.FromMilliseconds(250), wav);
                var done = Fixtures.WaitWhileRendering(player, TimeSpan.FromSeconds(10));
                return !done.Rendering && done.LastResult != 0 && done.LastError.Contains("replace WAV", StringComparison.Ordinal)
                    && File.ReadAllText(wav) == "earlier export" && !Directory.EnumerateFiles(folder, "*.part").Any();
            }, "replace fails after a bounded wait, original bytes retained, no temporary file left");
        }

        r.Check("WAV destinations survive the UTF-8 limit of the native status buffer", () =>
        {
            // End the 511-byte prefix inside a multibyte character. Both
            // files have the same native prefix but different full paths.
            string folder = Path.Combine(env.Scratch, new string('界', 60), new string('音', 60));
            int bytes = System.Text.Encoding.UTF8.GetByteCount(folder) + 1;
            int pad = (3 - bytes % 3) % 3;
            int count = Math.Max(1, (516 - bytes - pad) / 3);
            folder = Path.Combine(folder, new string('a', pad) + new string('曲', count));
            Directory.CreateDirectory(folder);
            string first = Path.Combine(folder, "1.wav");
            string second = Path.Combine(folder, "2.wav");
            using var player = new SidPlayer(env.Roms);
            player.LoadSidFile(env.TunePath);
            var duration = TimeSpan.FromMilliseconds(400);
            foreach (string destination in new[] { first, second })
            {
                player.StartCacheRender(duration, destination);
                var written = Fixtures.WaitWhileRendering(player, TimeSpan.FromSeconds(30));
                if (!written.Complete || written.LastResult != 0 || written.WavPath != destination
                    || !File.Exists(written.WavPath))
                    return false;
                player.StartCacheRender(duration, null);
                if (!ReferenceEquals(written.WavPath, player.CacheInfo.WavPath))
                    return false;
            }
            player.StartCacheRender(TimeSpan.FromMinutes(5), first);
            if (player.CacheInfo.WavPath != first)
                return false;
            player.CancelCacheRender();
            return player.CacheInfo is { LastResult: 1, WavPath.Length: 0 } && File.Exists(first);
        }, "report each full destination, reuse its string for status reads, clear it on cancellation");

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

        r.Check("every render of a tune starts from the power-on delay of live playback, explicit or drawn once per load", () =>
        {
            // libsidplayfp's Player::config powers a loaded tune up before it stores
            // the configuration it was given, so a cache render, always a fresh
            // engine, started from a random delay whatever was set, and the live
            // engine took an explicit one a load late. Each engine seeds that
            // randomness with the time in seconds, so every render here starts in a
            // second of its own: in one second two engines agree by chance.
            string tune = Path.Combine(env.Scratch, "delay.sid");
            File.WriteAllBytes(tune, Fixtures.AudiblePsid());

            short[] Render(SidPlayer player, double seconds, string name)
            {
                long second = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
                while (DateTimeOffset.UtcNow.ToUnixTimeSeconds() == second)
                    Thread.Sleep(10);

                string wav = Path.Combine(env.Scratch, $"{name}.wav");
                player.StartCacheRender(TimeSpan.FromSeconds(seconds), wav);
                if (!Fixtures.WaitWhileRendering(player, TimeSpan.FromSeconds(60)).Complete)
                    throw new InvalidOperationException($"the {name} render did not complete");
                return Fixtures.WavSamples(wav);
            }

            short[] Explicit(string name)
            {
                using var player = new SidPlayer(env.Roms);
                player.ApplySettings(player.Settings with { PowerOnDelay = 1000 });
                player.LoadSidFile(tune);
                return Render(player, 1, name);
            }

            // An explicit delay, on two players.
            bool explicitSame = Explicit("delay-a").AsSpan().SequenceEqual(Explicit("delay-b"));

            // A random delay, drawn once for the load: two renders of it, the second
            // longer, so it is rendered again rather than taken from the first.
            using var random = new SidPlayer(env.Roms);
            random.LoadSidFile(tune);
            short[] first = Render(random, 1, "delay-c");
            short[] second = Render(random, 1.5, "delay-d");
            bool pinnedSame = second.Length >= first.Length && first.AsSpan().SequenceEqual(second.AsSpan(0, first.Length));

            Console.WriteLine($"          explicit delay on two players: {(explicitSame ? "identical" : "different")}; random delay, two renders of one load: {(pinnedSame ? "identical" : "different")}");
            return explicitSame && pinnedSame;
        }, "two players with an explicit delay, and two renders of one load with a random one, each started in a new second, render identical samples");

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

        r.Check("a WAV that cannot be written loses only the file: the rendered cache stays complete and is written from memory next time", () =>
        {
            // The render's samples went with a failed or cancelled write, so a WAV
            // that could not be created, or X or K during the write, cost the whole
            // cache: M and the seek keys stopped working and K rendered it again.
            string blocker = Path.Combine(env.Scratch, "not-a-folder");
            File.WriteAllText(blocker, "");
            using var player = new SidPlayer(env.Roms);
            player.LoadSidFile(env.TunePath);
            player.StartCacheRender(TimeSpan.FromSeconds(2), Path.Combine(blocker, "x.wav"));
            AudioCacheInfo failed = Fixtures.WaitWhileRendering(player, TimeSpan.FromSeconds(60));
            Console.WriteLine($"          result {failed.LastResult}: {failed.LastError}");
            player.StartCacheRender(TimeSpan.FromSeconds(2), null);
            if (!player.CacheInfo.ExportFailed || player.CacheInfo.LastError != failed.LastError)
                return false;

            // A complete cache is exported from memory, complete from the first look.
            string wav = Path.Combine(env.Scratch, "retry.wav");
            player.StartCacheRender(TimeSpan.FromSeconds(2), wav);
            bool fromMemory = player.CacheInfo.Complete;
            AudioCacheInfo written = Fixtures.WaitWhileRendering(player, TimeSpan.FromSeconds(60));

            return failed.LastResult < 0 && failed.LastError.Length > 0
                && failed.Complete && string.IsNullOrEmpty(failed.WavPath)
                && fromMemory && !written.ExportFailed && written.LastResult == 0 && written.WavPath == wav && File.Exists(wav);
        }, "the export fails with its reason and names no file; the cache stays complete, and the next K writes it from memory");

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
            if (!SpinWait.SpinUntil(() => player.AudioDebug.PcmEnds == 1, TimeSpan.FromSeconds(2))
                || player.AudioDebug is not { PcmWaits: 0, PcmUnderruns: 0 })
                return false;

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
            bool written = File.Exists(wav) && new FileInfo(wav).Length == expected && !Directory.EnumerateFiles(env.Scratch, "*.part").Any();

            // A longer mix needs samples that are not in the existing cache.
            player.StartCacheRender(TimeSpan.FromSeconds(5), Path.Combine(env.Scratch, "other.wav"));
            AudioCacheInfo other = player.CacheInfo;
            player.CancelCacheRender();

            return during.Complete && during.PlayingFromCache && during.RenderedSamples == ready.RenderedSamples
                && done.Complete && done.LastResult == 0 && done.WavPath == wav && done.PlayingFromCache
                && written && !other.Complete;
        }, "playing from the complete cache throughout, the WAV holds exactly its samples, and a longer duration requires rendering");

        r.Check("K while the prerender runs lets that render write the WAV, keeping its samples and cache playback", () =>
        {
            // The export used to cancel the identical render in progress and start it
            // over, discarding what was rendered and, while it was playing, dropping
            // playback back to wherever the live engine had stopped.
            string tune = Path.Combine(env.Scratch, "attach.sid");
            File.WriteAllBytes(tune, Fixtures.AudiblePsid());
            using var player = new SidPlayer(env.Roms);
            player.LoadSidFile(tune);
            player.StartCacheRender(TimeSpan.FromSeconds(20), wavPath: null);

            DateTime deadline = DateTime.UtcNow.AddSeconds(30);
            while (player.CacheInfo.RenderedSamples < 96_000 && DateTime.UtcNow < deadline)
                Thread.Sleep(10);
            player.SeekCache(TimeSpan.FromMilliseconds(200));
            player.SetCachePlayback(true);
            player.Play();

            AudioCacheInfo before = player.CacheInfo;
            if (!before.Rendering)
                CheckRunner.Skip("the prerender finished before an export could be attached to it");

            string wav = Path.Combine(env.Scratch, "attached.wav");
            player.StartCacheRender(TimeSpan.FromSeconds(20), wav);
            AudioCacheInfo after = player.CacheInfo;
            AudioCacheInfo done = Fixtures.WaitWhileRendering(player, TimeSpan.FromSeconds(120));
            bool written = File.Exists(wav) && new FileInfo(wav).Length == 44 + (long)done.RenderedSamples * sizeof(short);

            Console.WriteLine($"          {before.RenderedSamples} samples before, {after.RenderedSamples} after, {done.RenderedSamples} at the end");
            return after.Rendering && after.PlayingFromCache && after.RenderedSamples >= before.RenderedSamples && after.WavPath == wav
                && done.Complete && done.LastResult == 0 && done.WavPath == wav && written;
        }, "still rendering, still playing from the cache with every sample kept, then complete with the whole cache in the WAV");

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
                    && !Directory.EnumerateFiles(env.Scratch, "*.part").Any()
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

        r.Check("a render leaves out exactly the muted voices", () =>
        {
            string tune = Path.Combine(env.Scratch, "voices.sid");
            File.WriteAllBytes(tune, Fixtures.ThreeVoicePsid());
            using var player = new SidPlayer(env.Roms);
            player.LoadSidFile(tune);
            bool ok = true;
            foreach (uint mask in new uint[] { 0, 0b001, 0b110, 0b111 })
            {
                player.SetMutedVoices(mask);
                string wav = Path.Combine(env.Scratch, $"voices-{mask}.wav");
                player.StartCacheRender(TimeSpan.FromSeconds(2), wav);
                if (!Fixtures.WaitForCache(player, TimeSpan.FromSeconds(60)).Complete)
                    return false;
                short[] left = [.. Fixtures.WavSamples(wav).Where((_, i) => i % 2 == 0).Skip(48_000)];
                double[] levels = [.. Enumerable.Range(0, 3).Select(voice => Level(left, 0x1000 * (1 << voice) * 985248.0 / (1 << 24)))];
                Console.WriteLine($"          muted {mask:b3}: voices at {string.Join(", ", levels.Select(level => level.ToString("0")))}");
                for (int voice = 0; voice < 3; voice++)
                    ok &= (mask >> voice & 1) == 0 ? levels[voice] > 1000 : levels[voice] < 200;
            }
            return ok;

            // The strength of one frequency, by its Fourier term over the last second.
            static double Level(short[] samples, double frequency)
            {
                double re = 0, im = 0;
                for (int i = 0; i < samples.Length; i++)
                {
                    double angle = 2 * Math.PI * frequency * i / 48_000;
                    re += samples[i] * Math.Cos(angle);
                    im += samples[i] * Math.Sin(angle);
                }
                return 2 * Math.Sqrt(re * re + im * im) / samples.Length;
            }
        }, "with none, voice 1, voices 2 and 3, and all three muted, each frequency is there or gone");

        r.Check("PSID v5 mute and solo use distinct bits across all fifteen chips", () =>
        {
            Voice last = new(14, 3);
            foreach (int chips in new[] { 3, 4, 8, 9, 15 })
            {
                var set = new VoiceSet(chips, 0);
                Voice[] voices = [.. set.Voices];
                if (voices.Length != chips * 4 || voices.Select(voice => voice.Bit).Distinct().Count() != voices.Length)
                    return false;
                foreach (Voice voice in voices)
                {
                    VoiceSet solo = set.Solo(voice);
                    if (!solo.IsSolo(voice) || solo.IsMuted(voice) || voices.Count(solo.IsMuted) != voices.Length - 1
                        || solo.Solo(voice) != set || set.Toggle(voice).Toggle(voice) != set)
                        return false;
                }
            }
            var all = new VoiceSet(15, 0);
            var info = SidTuneInfo.Empty with { CurrentSong = 256, Md5 = new string('a', 32) };
            string Name(VoiceSet voices) => Path.GetFileName(CacheFiles.WavPathFor(new string('界', 64) + ".sid", info, env.Scratch, voices));
            string first = Name(all.Toggle(new Voice(0, 0))), ninth = Name(all.Toggle(new Voice(8, 0)));
            return first != ninth && System.Text.Encoding.UTF8.GetByteCount(first) <= 255
                && System.Text.Encoding.UTF8.GetByteCount(ninth) <= 255
                && Name(all.Solo(last)).EndsWith("_voices-15.s.wav", StringComparison.Ordinal)
                && all.Solo(last).WithChips(1).Muted == 0;
        }, "every one of 60 voices can be heard alone, and wide exports have distinct names of at most 255 UTF-8 bytes");

        r.Check("PSID v5 renders mute the last SID, including the upper half of the mask", () =>
        {
            using var player = new SidPlayer(env.Roms);
            player.ApplySettings(player.Settings with { PowerOnDelay = 1000, NoiseLevel = 0 });
            foreach (byte count in new byte[] { 4, 9, 15 })
            {
                // Move every STA $D4xx of the held triangle to the last chip.
                byte[] data = Fixtures.AudiblePsid();
                data[5] = 5;
                data[0x7A] = count;
                int address = 0xD400 + (count - 1) * 0x20;
                for (int i = 0x7C; i + 2 < data.Length; i++)
                {
                    if (data[i] != 0x8D || data[i + 2] != 0xD4)
                        continue;
                    int register = address + data[i + 1];
                    data[i + 1] = (byte)register;
                    data[i + 2] = (byte)(register >> 8);
                }
                string path = Path.Combine(env.Scratch, $"sid-{count}.sid");
                File.WriteAllBytes(path, data);
                player.LoadSidFile(path);
                SidTuneInfo info = player.CurrentInfo;
                if (info.InstalledSids != count || info.AdditionalSids.Count != count - 3
                    || info.AdditionalSids[^1].Address != address || info.AdditionalSids[^1].Effective is not ("6581" or "8580")
                    || !PlayerText.TuneRows(info, HvscTuneMetadata.Empty).Any(row => row.Key == "SID base(s)" && row.Value.EndsWith($"${address:X4}", StringComparison.Ordinal)))
                    return false;

                int Peak(ulong mask)
                {
                    player.SetMutedVoices(mask);
                    string wav = Path.Combine(env.Scratch, $"sid-{count}-{mask}.wav");
                    player.StartCacheRender(TimeSpan.FromMilliseconds(600), wav);
                    if (!Fixtures.WaitWhileRendering(player, TimeSpan.FromSeconds(60)).Complete)
                        throw new InvalidOperationException(player.CacheInfo.LastError);
                    short[] samples = Fixtures.WavSamples(wav);
                    return samples.Skip(samples.Length / 2).Max(sample => Math.Abs((int)sample));
                }
                int normal = Peak(0), muted = Peak(new Voice(count - 1, 0).Bit);
                Console.WriteLine($"          SID {count} at ${address:X4}: {normal} before, {muted} after");
                if (normal < 200 || muted >= normal / 4)
                    return false;
            }
            return true;
        }, "the right model and address are reported and muting the sole signal lowers its peak on chips 4, 9 and 15");

        r.Check("cancelling before a voice change catches up holds the cursor until the new mix can play", () =>
        {
            string tune = Path.Combine(env.Scratch, "cancel-mix.sid");
            File.WriteAllBytes(tune, Fixtures.ThreeVoicePsid());
            using var session = new PlayerSession(new SidPlayer(env.Roms), new AppConfiguration { AutoAdvance = false }, env.Roms);
            session.Reopen(tune, 1);
            SidPlayer player = session.Player;
            var position = TimeSpan.FromSeconds(5);
            if (!SpinWait.SpinUntil(() => player.CacheInfo.Rendered >= TimeSpan.FromSeconds(6), TimeSpan.FromSeconds(60)))
                return false;
            session.Seek(position);
            session.SetVoices(session.Voices with { Muted = 15 });
            string status = session.CancelCacheRender();
            if (player.IsPlaying || player.CurrentTime != position || !player.CacheInfo.PlayingFromCache
                || player.CacheInfo.Rendering || !status.Contains("Paused", StringComparison.Ordinal))
                return false;

            session.TogglePlay();
            if (!SpinWait.SpinUntil(() => player.CurrentTime > position + TimeSpan.FromMilliseconds(250), TimeSpan.FromSeconds(60)))
                return false;
            int peak = player.AudioDebug.OutputPeak;
            session.TogglePlay();
            session.Seek(TimeSpan.FromSeconds(-60));
            session.TogglePlay();
            return peak < 200 && SpinWait.SpinUntil(() => player.CurrentTime.TotalSeconds > 0.25, TimeSpan.FromSeconds(30))
                && player.AudioDebug.OutputPeak < 200 && player.CacheInfo.PlayingFromCache;
        }, "Space resumes the muted mix at the held time, and seeking back does not resurrect the previous voices");

        r.Check("muting is heard soon in live playback, and in cache playback without a break", () =>
        {
            string tune = Path.Combine(env.Scratch, "voices-live.sid");
            // PSID v5, 40 seconds per song: enough for the seek to 5 s plus
            // the full 30 s timeout, without a three-minute default render.
            byte[] voices = Fixtures.ThreeVoicePsid();
            voices[5] = 5;
            voices[0x76] = 0x04;
            byte[] timed = [.. voices, 0x00, 0x40, 0, 0, 0x00, 0x40, 0, 0];
            File.WriteAllBytes(tune, timed);
            using var session = new PlayerSession(new SidPlayer(env.Roms), new AppConfiguration { AutoAdvance = false }, env.Roms);
            session.LoadTune(tune);
            SidPlayer player = session.Player;
            Thread.Sleep(1500);

            double Until(bool silent)
            {
                var watch = System.Diagnostics.Stopwatch.StartNew();
                while (watch.Elapsed < TimeSpan.FromSeconds(30) && player.AudioDebug.OutputPeak < 200 != silent)
                    Thread.Sleep(5);
                return watch.Elapsed.TotalSeconds;
            }

            VoiceSet all = session.Voices, none = all with { Muted = 0xF };
            var warm = player.AudioDebug;
            session.SetVoices(none);
            double first = Until(silent: true);
            session.SetVoices(all);
            double second = Until(silent: false);
            var unmuted = player.AudioDebug;

            if (!Fixtures.WaitWhileRendering(player, TimeSpan.FromSeconds(60)).Complete)
                return false;
            var live = player.AudioDebug;
            session.Seek(TimeSpan.FromSeconds(5) - player.CurrentTime);
            TimeSpan before = player.CurrentTime;
            // Two changes at once: the second must not cut off what plays.
            session.SetVoices(all with { Muted = 1 });
            session.SetVoices(none);
            bool playsOn = player.IsPlaying && player.CacheInfo.PlayingFromCache && player.AudioDebug.OutputPeak >= 0 && player.CurrentTime >= before;
            double cached = Until(silent: true);
            TimeSpan after = player.CurrentTime;
            var pcm = player.AudioDebug;
            Console.WriteLine($"          live {first:0.00} s and {second:0.00} s, cache {cached:0.00} s; clock {before.TotalSeconds:0.0} to {after.TotalSeconds:0.0} s");
            Console.WriteLine($"          underruns: warmup {warm.Underruns}, mute +{unmuted.Underruns - warm.Underruns}, prerender +{live.Underruns - unmuted.Underruns}, PCM +{pcm.PcmUnderruns - live.PcmUnderruns}, waits +{pcm.PcmWaits - live.PcmWaits}");
            Console.WriteLine($"          longest device interval {pcm.MaxCallbackGapUs} us, live render {pcm.MaxLiveRenderUs} us");
            return pcm.MaxCallbackGapUs > 0 && pcm.MaxLiveRenderUs > 0
                && first < 3 && second < 2 && cached < 30 && playsOn && player.IsPlaying && player.CacheInfo.PlayingFromCache
                && live.CallbackCount > warm.CallbackCount && (!env.RealtimeAudio || pcm.Underruns == warm.Underruns)
                && pcm.PcmUnderruns == live.PcmUnderruns && pcm.PcmWaits == live.PcmWaits
                && after >= before && after < before + TimeSpan.FromSeconds(cached + 2);
        }, "the level falls and returns, and the cache's clock runs on from the same place");

        r.Check("voices are named, played alone and written to a file of their own", () =>
        {
            var one = new VoiceSet(1, 0);
            var two = new VoiceSet(2, 0);
            Voice second = new(0, 1);
            VoiceSet solo = one.Solo(second);
            SidTuneInfo info = SidTuneInfo.Empty with { CurrentSong = 1 };
            string name = Path.GetFileName(CacheFiles.WavPathFor("a.sid", info, "x", solo));
            string pair = Path.GetFileName(CacheFiles.WavPathFor("a.sid", info, "x", two.Solo(new Voice(1, 3))));
            Console.WriteLine($"          {solo.Describe()} {name} {pair} {two.Toggle(new Voice(1, 0)).Describe()}");
            return solo.Muted == 0b1101 && solo.Solo(second) == one && one.Toggle(second).Toggle(second) == one
                && solo.Describe() == "Only voice 2 plays." && two.Toggle(new Voice(1, 0)).Describe() == "Muted: SID 2 voice 1."
                && name.EndsWith("_voices-2.wav", StringComparison.Ordinal) && pair.EndsWith("_voices-2.s.wav", StringComparison.Ordinal)
                && Path.GetFileName(CacheFiles.WavPathFor("a.sid", info, "x")) == Path.GetFileName(CacheFiles.WavPathFor("a.sid", info, "x", one));
        }, "solo twice is all again; the file name says which voices are in it");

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
