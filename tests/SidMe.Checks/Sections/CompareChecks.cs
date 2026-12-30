using System.Diagnostics;
using SidMe.App;
using SidMe.Checks.Harness;
using SidMe.Config;
using SidMe.Model;

namespace SidMe.Checks.Sections;

/// <summary>The A/B comparison of two settings.</summary>
internal static class CompareChecks
{
    public static void Run(CheckRunner r, TestEnv env)
    {
        if (!r.Section("A/B comparison", Needs.Player))
            return;

        r.Check("a render keeps its own 6581 filter while one with another filter runs beside it", () =>
        {
            // libresidfp has one filter range and one set of capacitors for the whole
            // process: without the gate, each engine played with the values set last.
            string tune = Path.Combine(env.Scratch, "compare-filter.sid");
            File.WriteAllBytes(tune, Fixtures.FilteredPsid());
            var own = new SidPlaybackSettings { ForceSidModel = true, Filter6581Range = 0.2, PowerOnDelay = 1000 };
            SidPlaybackSettings other = own with { Filter6581Range = 0.9, Caps6581 = 1 };

            short[] Render(bool beside, SidPlaybackSettings settings, SidPlaybackSettings neighbour, string name)
            {
                using var player = new SidPlayer(env.Roms);
                player.ApplySettings(settings);
                player.LoadSidFile(tune);
                string wav = Path.Combine(env.Scratch, name + ".wav");
                if (beside)
                    player.StartCompare(neighbour, TimeSpan.FromSeconds(24));
                player.StartCacheRender(TimeSpan.FromSeconds(8), wav);
                if (!Fixtures.WaitWhileRendering(player, TimeSpan.FromSeconds(60)).Complete)
                    throw new InvalidOperationException("the render did not complete");
                return Fixtures.WavSamples(wav);
            }

            short[] alone = Render(false, own, other, "compare-alone");
            short[] together = Render(true, own, other, "compare-together");
            short[] different = Render(false, other, own, "compare-other");
            bool same = alone.AsSpan().SequenceEqual(together);
            bool heard = !alone.AsSpan().SequenceEqual(different);
            Console.WriteLine($"          alone and beside another: {(same ? "identical" : "different")}; the two settings: {(heard ? "different" : "identical")}");
            return same && heard;
        }, "8 s rendered alone and beside another filter range are identical, and the two filters differ");

        r.Check("a comparison at the same duration measures a new mix only against the matching generation", () =>
        {
            string tune = Path.Combine(env.Scratch, "compare-generation.sid");
            File.WriteAllBytes(tune, Fixtures.FilteredPsid());
            using var player = new SidPlayer(env.Roms);
            player.ApplySettings(player.Settings with { ForceSidModel = true, PowerOnDelay = 1000 });
            player.LoadSidFile(tune);
            var duration = TimeSpan.FromSeconds(2);
            player.StartCacheRender(duration, null);
            player.StartCompare(player.Settings with { FilterEnabled = false }, duration);
            if (!WaitFor(() => player.CacheInfo.Complete && player.CompareInfo.Complete)
                || player.CompareInfo.DifferenceDb is not float filtered || Math.Abs(filtered) < 0.1)
                return false;
            if (Enumerable.Range(0, 100).Any(_ => player.CompareInfo.DifferenceDb != filtered))
                return false;
            player.StartCompare(player.Settings, duration);
            if (!WaitFor(() => player.CompareInfo.Complete)
                || player.CompareInfo.DifferenceDb is not float identical || Math.Abs(identical) >= 0.001)
                return false;
            player.StartCompare(player.Settings, TimeSpan.FromMilliseconds(399));
            return WaitFor(() => player.CompareInfo.Complete) && player.CompareInfo.DifferenceDb is null;
        }, "repeated polls agree, replacing B invalidates the previous result, and 399 ms cannot fill a 400 ms block");

        r.Check("the change to B and back keeps the position, and B's loudness is measured", () =>
        {
            string tune = Path.Combine(env.Scratch, "compare-voices.sid");
            File.WriteAllBytes(tune, Fixtures.FilteredPsid());
            using var player = new SidPlayer(env.Roms);
            player.ApplySettings(player.Settings with { PowerOnDelay = 1000 });
            player.LoadSidFile(tune);
            SidPlaybackSettings unfiltered = player.Settings with { FilterEnabled = false };

            // What the meter should find, near enough: the two as files, by their plain level.
            double Level(SidPlaybackSettings settings)
            {
                using var one = new SidPlayer(env.Roms);
                one.ApplySettings(settings);
                one.LoadSidFile(tune);
                string wav = Path.Combine(env.Scratch, "compare-level.wav");
                one.StartCacheRender(TimeSpan.FromSeconds(3), wav);
                Fixtures.WaitWhileRendering(one, TimeSpan.FromSeconds(60));
                double[] samples = [.. Fixtures.WavSamples(wav).Select(sample => (double)sample)];
                double mean = samples.Average();
                return 10 * Math.Log10(samples.Average(sample => (sample - mean) * (sample - mean)));
            }
            double expected = Level(unfiltered) - Level(player.Settings);

            player.StartCacheRender(TimeSpan.FromSeconds(10), null);
            player.StartCompare(unfiltered, TimeSpan.FromSeconds(10));
            Fixtures.WaitWhileRendering(player, TimeSpan.FromSeconds(60));
            if (!WaitFor(() => player.CompareInfo.Complete))
                return false;

            player.Play();
            if (!WaitFor(() => player.CurrentTime > TimeSpan.FromMilliseconds(400)))
                return false;

            // A delayed device thread can request several blocks back to back.
            // Measure the call with the stopwatch and continuity with the device's
            // sample count. Both caches are complete, so every request must be filled.
            var start = player.PlaybackSamples;
            var steps = new List<(TimeSpan Duration, long Error)>();
            bool followed = true;
            for (int i = 0; i < 6; i++)
            {
                bool other = i % 2 == 0;
                long clock = Stopwatch.GetTimestamp();
                bool selected = player.SelectCompared(other);
                TimeSpan duration = Stopwatch.GetElapsedTime(clock);
                var now = player.PlaybackSamples;
                steps.Add((duration, (now.Position - start.Position) - (now.Requested - start.Requested)));
                followed &= selected && player.CompareInfo.HeardOther == other && player.CacheInfo.PlayingFromCache;
                Thread.Sleep(60);
            }

            var end = player.PlaybackSamples;
            CompareInfo info = player.CompareInfo;
            player.EndCompare();
            Console.WriteLine($"          switch ms / sample error: {string.Join(", ", steps.Select(s => $"{s.Duration.TotalMilliseconds:0.00}/{s.Error}"))}");
            Console.WriteLine($"          {end.Position - start.Position} samples advanced for {end.Requested - start.Requested} requested. B is {info.DifferenceDb:0.0} dB louder, by plain level {expected:0.0} dB");
            return followed && steps.All(s => s.Duration < TimeSpan.FromMilliseconds(60) && s.Error == 0)
                && end.Requested > start.Requested && end.Position - start.Position == end.Requested - start.Requested
                && info.DifferenceDb is float db && Math.Abs(db - expected) < 3
                && !player.CompareInfo.Active && player.IsPlaying && player.CacheInfo.PlayingFromCache;
        }, "six changes each under 60 ms with zero sample error, loudness within 3 dB of the level difference, and A playing on after the end");

        r.Check("B selected before a common loudness measurement is attenuated as soon as A arrives", () =>
        {
            string tune = Path.Combine(env.Scratch, "compare-early.sid");
            File.WriteAllBytes(tune, Fixtures.PulseSawPsid());
            using var player = new SidPlayer(env.Roms);
            player.ApplySettings(player.Settings with { ForceSidModel = true, DefaultSidModel = 0, PowerOnDelay = 1000, NoiseLevel = 0 });
            player.LoadSidFile(tune);
            TimeSpan length = TimeSpan.FromSeconds(3);

            // Start A later so the change happens before the first common
            // 400 ms block on every machine, independent of render speed.
            player.StartCompare(player.Settings with { StrongPulseSaw = true }, length);
            if (!WaitFor(() => player.CompareInfo.Complete) || !player.SelectCompared(true)
                || player.CompareInfo.DifferenceDb is not null)
                return false;

            int Peak()
            {
                player.SeekCache(TimeSpan.FromMilliseconds(500));
                player.Play();
                if (!WaitFor(() => player.CurrentTime > TimeSpan.FromMilliseconds(800)))
                    throw new InvalidOperationException("The device did not play B.");
                int peak = 0;
                for (int i = 0; i < 20; i++)
                {
                    peak = Math.Max(peak, player.AudioDebug.OutputPeak);
                    Thread.Sleep(5);
                }
                player.Pause();
                return peak;
            }

            int original = Peak();
            player.StartCacheRender(length, null);
            if (!Fixtures.WaitWhileRendering(player, TimeSpan.FromSeconds(60)).Complete)
                return false;
            int matched = Peak();
            CompareInfo info = player.CompareInfo;
            double attenuation = 20 * Math.Log10((double)original / matched);
            Console.WriteLine($"          B peak {original} before A, {matched} after, {attenuation:0.0} dB down, measured {info.DifferenceDb:0.0} dB");
            return info.HeardOther && info.DifferenceDb is float db && db > 3 && matched > 0
                && attenuation > 3 && Math.Abs(attenuation - db) < 3;
        }, "B stays selected and the actual output level falls without another switch");

        r.Check("B and Keep B agree when the new settings remove a solo chip", () =>
        {
            var (root, files) = Fixtures.ShortTuneCollection(env.Scratch, "compare-solo", ["A.sid"], 2, "0:03",
                _ => Fixtures.ThreeVoicePsid());
            foreach (bool solo in new[] { true, false })
            {
                using var session = new PlayerSession(new SidPlayer(env.Roms),
                    new AppConfiguration { AutoAdvance = false, HvscRootFolder = root }, env.Roms);
                var player = session.Player;
                session.Reopen(files[0], 1);
                SidPlaybackSettings single = player.Settings with { SecondSidAddress = 0, ThirdSidAddress = 0, NoiseLevel = 0 };
                session.ApplySettings(single with { SecondSidAddress = 0xD420 });
                if (solo)
                    session.SoloVoice(new Voice(1, 0));
                else
                    session.SetVoices(new VoiceSet(2, 0xff));
                VoiceSet before = session.Voices;
                session.CompareWith(single);
                if (!WaitFor(() => { session.Poll(); return player.CompareInfo is { Complete: true, HeardOther: true }; }))
                    return false;
                int Peak()
                {
                    player.Play();
                    if (!WaitFor(() => player.CurrentTime.TotalSeconds >= 0.3))
                        throw new InvalidOperationException("The device did not play the selected mix.");
                    int peak = player.AudioDebug.OutputPeak;
                    player.Pause();
                    return peak;
                }
                int preview = Peak();
                float? gain = player.CompareInfo.DifferenceDb;
                if (session.Voices != before)
                    return false;
                session.KeepCompared();
                int applied = Peak();
                Console.WriteLine($"          solo={solo}, preview={preview}, after Y={applied}, difference={gain} dB");
                if (session.Voices != before.WithChips(1) || (preview > 200) != solo || (applied > 200) != solo
                    || (solo && gain is not null))
                    return false;
            }
            return true;
        }, "both release a vanished solo, leave a deliberate mute-all silent, and preserve A during the comparison");

        r.Check("E compares with the other SID chip, changes over, and Y keeps B", () =>
        {
            string tune = Path.Combine(env.Scratch, "compare-session.sid");
            File.WriteAllBytes(tune, Fixtures.FilteredPsid());
            using var session = new PlayerSession(new SidPlayer(env.Roms), new AppConfiguration { AutoAdvance = false }, env.Roms);
            string none = session.ToggleCompare();
            session.LoadTune(tune);
            // This session check also runs on machines that cannot emulate
            // three engines faster than the device. Exercise a user's pause
            // if a renderer falls behind. The six live handovers and their
            // sample-clock tolerance are tested separately above.
            bool Switched(bool other)
            {
                var elapsed = System.Diagnostics.Stopwatch.StartNew();
                TimeSpan? paused = null;
                bool selected = WaitFor(() =>
                {
                    session.Poll();
                    var player = session.Player;
                    var info = player.CompareInfo;
                    if (info.HeardOther == other)
                        return true;
                    if (paused is null && elapsed.Elapsed >= TimeSpan.FromSeconds(2) && player.IsPlaying
                        && (other ? info.Rendered : player.CacheInfo.Rendered) < player.CurrentTime)
                    {
                        session.TogglePlay();
                        paused = player.CurrentTime;
                        Console.WriteLine($"          paused at {paused} while {(other ? "B" : "A")} caught up");
                    }
                    return false;
                });
                if (paused is TimeSpan position)
                {
                    if (session.Player.IsPlaying || session.Player.CurrentTime != position)
                        return false;
                    session.TogglePlay();
                }
                return selected && session.Player.IsPlaying;
            }
            string started = session.ToggleCompare();
            if (!Switched(true))
            {
                Console.WriteLine($"          never got to B: {started}, at {session.Player.CurrentTime}, {session.Player.CompareInfo}, {session.Player.CacheInfo}");
                return false;
            }
            string? note = session.CompareNote;
            string back = session.ToggleCompare();
            bool ownText = back.StartsWith("Hearing A", StringComparison.Ordinal) || back.StartsWith("A, your settings", StringComparison.Ordinal);
            bool own = Switched(false);

            // Voices render both again; the comparison goes on.
            session.ToggleVoice(session.Voices.Voices.First());
            bool still = session.Compared is not null;
            session.AllVoices();

            string same = session.CompareWith(session.Player.Settings);
            string kept = session.KeepCompared();
            Console.WriteLine($"          {started} / {note} / {back} / {same} / {kept}");
            return none == "Load a SID first." && note is not null && note.Contains("hearing B: MOS 8580", StringComparison.Ordinal)
                && own && ownText && still
                && same.StartsWith("Nothing to compare", StringComparison.Ordinal)
                && session.Player.CurrentInfo.EffectiveSidModel1 == "8580" && session.Compared is null
                && session.Config.Compared is { ForceSidModel: true, DefaultSidModel: 1 };
        }, "B is the 8580, E goes back to A, muting a voice keeps the comparison, and Y applies the 8580 and ends it");

        r.Check("another tune ends the comparison, E starts it again with the same settings, and X ends it", () =>
        {
            string tune = Path.Combine(env.Scratch, "compare-next.sid");
            // Exercise X with a complete A as well as the separate in-flight
            // case. The first song has a known 7.5 s length.
            File.WriteAllBytes(tune, Fixtures.PsidV5WithSongLengths());
            using var session = new PlayerSession(new SidPlayer(env.Roms), new AppConfiguration { AutoAdvance = false }, env.Roms);
            session.LoadTune(tune);
            session.CompareWith(session.Player.Settings with { Filter6581Curve = 0.9 });
            session.LoadTune(tune);
            bool ended = session.Compared is null;
            session.ToggleCompare();
            bool again = session.Compared is { Filter6581Curve: 0.9 };
            if (!Fixtures.WaitWhileRendering(session.Player, TimeSpan.FromSeconds(60)).Complete)
                return false;
            string x = session.CancelRender();
            session.Poll();
            return ended && again && x.StartsWith("Comparison ended", StringComparison.Ordinal)
                && session.Compared is null && !session.IsComparePending && session.Player.CacheInfo.LastResult == 0;
        }, "no comparison after the load, filter curve 0.9 again with E, and none after X");
    }

    private static bool WaitFor(Func<bool> condition)
    {
        DateTime deadline = DateTime.UtcNow.AddSeconds(60);
        while (!condition())
        {
            if (DateTime.UtcNow > deadline)
                return false;
            Thread.Sleep(10);
        }
        return true;
    }
}
