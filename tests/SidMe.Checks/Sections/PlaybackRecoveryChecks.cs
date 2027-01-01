using SidMe.App;
using SidMe.Checks.Harness;
using SidMe.Config;

namespace SidMe.Checks.Sections;

/// <summary>Events arriving between the last device block and the next UI poll.</summary>
internal static class PlaybackRecoveryChecks
{
    public static void Run(CheckRunner r, TestEnv env)
    {
        PlayerSession Open(string root)
        {
            var s = new PlayerSession(new SidPlayer(env.Roms),
                new AppConfiguration { Volume = 0, AutoAdvance = true, HvscRootFolder = root }, env.Roms);
            s.Player.ApplySettings(s.Player.Settings with { PowerOnDelay = 1000, DefaultC64Model = 0, ForceC64Model = true });
            return s;
        }

        static void WaitFor(Func<bool> ready)
        {
            if (!SpinWait.SpinUntil(ready, TimeSpan.FromSeconds(60)))
                throw new TimeoutException("Timed out waiting for the render or device.");
        }

        static void ReachEnd(PlayerSession s, int position = 900)
        {
            WaitFor(() => s.Player.CacheInfo.Complete);
            s.Seek(TimeSpan.FromMilliseconds(position));
            s.TogglePlay();
            WaitFor(() => !s.Player.IsPlaying);
        }

        static string[] Gaps(string[] tunes, int count) =>
            [tunes[0], .. Enumerable.Range(1, count).Select(i => tunes[0] + i + ".sid"), tunes[1]];

        foreach (bool fail in new[] { false, true })
        foreach (string order in new[] { "same tick", "while writing", "already reported", "auto off" })
        r.Check($"one WAV {(fail ? "error" : "success")} at song end ({order})", () =>
        {
            bool subtune = order == "while writing";
            var (root, tunes) = Fixtures.ShortTuneCollection(env.Scratch, $"wav-end-{fail}-{order}",
                ["A.sid", "B.sid"], subtune ? 2 : 1, "0:06");
            using var s = Open(root);
            var p = s.Player;
            if (order == "auto off")
                s.ToggleAutoAdvance();
            s.Reopen(tunes[0], 1);
            WaitFor(() => p.CacheInfo.Complete);
            s.Seek(TimeSpan.FromMilliseconds(100));
            s.TogglePlay();
            // A new mix gives the watcher time to see the running export.
            s.ToggleVoice(s.Voices.Voices.First());
            string wav = Path.Combine(root, "finish.wav");
            if (fail)
                Directory.CreateDirectory(wav);
            p.StartCacheRender(TimeSpan.FromSeconds(6), wav);
            var status = new StatusLine();
            using var driver = new SessionDriver(s, status);
            driver.Start();
            if (!p.CacheInfo.Rendering)
                return false;
            driver.Run(() => s.Seek(2));
            WaitFor(() => !p.IsPlaying);
            if (order == "while writing")
                driver.WatchPlayback();
            WaitFor(() => !p.CacheInfo.Rendering);
            if (order == "already reported")
                driver.ReportFinishedRender(p.CacheInfo);
            for (int i = 0; i < 2; i++)
            {
                driver.WatchPlayback();
                driver.ReportFinishedRender(p.CacheInfo);
            }
            var reports = status.History.Where(e => e.Text.Contains("finish.wav")).ToArray();
            return reports.Length == 1 && reports[0].IsError == fail && File.Exists(wav) != fail
                && s.CurrentFile == tunes[subtune || !s.AutoAdvance ? 0 : 1]
                && p.CurrentInfo.CurrentSong == (subtune ? 2 : 1);
        });

        foreach (int missing in new[] { 19, 20, 21 })
        r.Check($"disabling auto discards an old end across {missing} missing files", () =>
        {
            var (root, tunes) = Fixtures.ShortTuneCollection(env.Scratch, $"auto-{missing}", ["A.sid", "B.sid"], 1, "0:01");
            using var s = Open(root);
            s.PlayFromList(Gaps(tunes, missing), tunes[0]);
            s.Stop();
            ReachEnd(s);
            if (missing >= 20)
            {
                s.Poll();
                if (!s.HasPendingFiles)
                    return false;
            }
            s.ToggleAutoAdvance();
            if (missing == 20)
                s.Poll();
            s.ToggleAutoAdvance();
            s.Poll();
            s.Poll();
            return !s.HasPendingPlayback && !s.Player.IsPlaying && s.CurrentFile == tunes[0];
        });

        foreach (string action in new[] { "Z", "H" })
        r.Check($"a live failure before the scheduled end still advances after {action}", () =>
        {
            var (root, tunes) = Fixtures.ShortTuneCollection(env.Scratch, $"live-{action}",
                ["A.sid", "B.sid"], 1, "0:10", i => i == 0 ? Fixtures.JamPsid() : null);
            using var s = Open(root);
            s.PlayFromList(Gaps(tunes, 20), tunes[0]);
            WaitFor(() => !s.Player.IsPlaying);
            s.Poll();
            if (!s.HasPendingFiles)
                return false;
            if (action == "Z")
                s.CyclePlayOrder();
            else
                s.SetHvscRoot(root);
            for (int i = 0; i < 3 && s.CurrentFile == tunes[0]; i++)
                s.Poll();
            return s.CurrentFile == tunes[1] && s.Player.IsPlaying;
        });

        foreach (string action in new[] { "advance", "short PCM", "cancel", "manual" })
        r.Check($"a failed live prefill respects {action}", () =>
        {
            var jam = Fixtures.JamPsid();
            jam[0x7c + 8] = 8; // inside the live prefill but beyond 100 ms
            bool shortPcm = action == "short PCM";
            var (root, tunes) = Fixtures.ShortTuneCollection(env.Scratch, $"prefill-{action}",
                ["A.sid", "B.sid", "C.sid"], 1, shortPcm ? "0:00.100" : "0:01", i => i == 1 ? jam : null);
            using var s = Open(root);
            if (action == "manual")
                s.LoadTune(tunes[1]);
            else
            {
                s.Reopen(tunes[0], 1);
                ReachEnd(s, shortPcm ? 10 : 900);
                s.Poll();
                if (!s.HasPendingPlayback)
                    return false;
            }
            if (s.CurrentFile != tunes[1])
                return false;
            if (action == "cancel")
                s.CancelRender();
            WaitFor(() => !s.Player.CacheInfo.Rendering);
            s.Poll();
            if (action is "cancel" or "manual")
                return s.CurrentFile == tunes[1] && !s.HasPendingPlayback && !s.Player.IsPlaying;
            if (shortPcm)
            {
                if (s.CurrentFile != tunes[1] || !s.Player.CacheInfo.PlayingFromCache)
                    return false;
                WaitFor(() => !s.Player.IsPlaying);
                if (s.Player.CurrentTime != TimeSpan.FromMilliseconds(100))
                    return false;
                s.Poll();
            }
            return s.CurrentFile == tunes[2] && s.Player.IsPlaying;
        });

        r.Check("a loop of broken live prefills stops after revisiting a failure", () =>
        {
            var jam = Fixtures.JamPsid();
            jam[0x7c + 8] = 8;
            var (root, tunes) = Fixtures.ShortTuneCollection(env.Scratch, "prefill-loop",
                ["A.sid", "B.sid"], 1, "0:01", i => i == 1 ? jam : null);
            using var s = Open(root);
            s.SetPlayOrder(PlayOrders.FolderLoop);
            s.Reopen(tunes[0], 1);
            ReachEnd(s);
            // Both candidates are now broken, including the one that just ended.
            File.WriteAllBytes(tunes[0], jam);
            foreach (int index in new[] { 1, 0, 1 })
            {
                s.Poll();
                if (!s.HasPendingPlayback || s.CurrentFile != tunes[index])
                    return false;
                WaitFor(() => !s.Player.CacheInfo.Rendering);
            }
            return s.Poll()?.Contains("No playable tune") == true && s.Poll() is null
                && !s.HasPendingPlayback && !s.Player.IsPlaying;
        });

        r.Check("a delayed comparison selects B at the exact shared end of two failed renders", () =>
        {
            var (root, tunes) = Fixtures.ShortTuneCollection(env.Scratch, "late-B-shared",
                ["A.sid"], 1, "0:06", _ => Fixtures.JamPsid());
            using var s = Open(root);
            var p = s.Player;
            s.Reopen(tunes[0], 1);
            WaitFor(() => !p.CacheInfo.Rendering);
            // Seeking beyond a failed render is refused. Play its last
            // block to reach the exact sample without rounding to ms.
            var end = p.CacheInfo.Rendered;
            s.Seek(end - TimeSpan.FromMilliseconds(100));
            s.TogglePlay();
            WaitFor(() => !p.IsPlaying);
            s.Poll();
            if (p.CurrentTime != end || !p.CacheInfo.PlayingFromCache)
                return false;
            s.ToggleCompare(); // different chip, same clock and failure point
            WaitFor(() => !p.CompareInfo.Rendering);
            s.Poll();
            return p.CacheInfo.LastResult < 0 && p.CompareInfo.LastResult < 0
                && p.CompareInfo.Rendered == end && p.CurrentTime == end && end > TimeSpan.Zero
                && !s.IsComparePending && p.CompareInfo.HeardOther && !p.IsPlaying;
        });

        foreach (var (position, timing) in new[] { (1000, "early"), (1000, "late"), (4200, "late") })
        r.Check($"the {timing} comparison poll observes B's playable prefix at {position} ms without status allocations", () =>
        {
            var jam = Fixtures.JamPsid();
            jam[0x7c + 8] = 235; // PAL A reaches 4.67 s, NTSC B reaches 3.92 s
            var (root, tunes) = Fixtures.ShortTuneCollection(env.Scratch, $"{timing}-B-{position}", ["A.sid"], 1, "0:06", _ => jam);
            using var s = Open(root);
            var p = s.Player;
            s.Reopen(tunes[0], 1);
            WaitFor(() => !p.CacheInfo.Rendering);
            s.Seek(TimeSpan.FromMilliseconds(position));
            string requested = s.CompareWith(p.Settings with { DefaultC64Model = 1 });
            WaitFor(() => !p.CompareInfo.Rendering || (timing == "early" && p.CompareInfo.Rendered >= TimeSpan.FromMilliseconds(1500)));
            string message = s.Poll() ?? requested;
            WaitFor(() => !p.CompareInfo.Rendering);
            if (p.CompareInfo.LastResult >= 0 || s.IsComparePending || p.CompareInfo.HeardOther != (position == 1000)
                || (timing == "late" && position == 1000 && !message.Contains("B ends")))
                return false;
            for (int i = 0; i < 80; i++)
                _ = s.ComparisonStatus();
            long before = GC.GetAllocatedBytesForCurrentThread();
            int heard = 0;
            for (int i = 0; i < 1000; i++)
                if (s.ComparisonStatus().HeardOther)
                    heard++;
            return GC.GetAllocatedBytesForCurrentThread() - before < 4096 && heard == (position == 1000 ? 1000 : 0);
        });
    }
}
