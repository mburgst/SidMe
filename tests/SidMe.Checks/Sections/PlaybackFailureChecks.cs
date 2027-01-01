using SidMe.App;
using SidMe.Checks.Harness;
using SidMe.Config;
using SidMe.Media;

namespace SidMe.Checks.Sections;

internal static class PlaybackFailureChecks
{
    public static void Run(CheckRunner r, TestEnv env)
    {
        if (!r.Section("Playback failures", Needs.Player))
            return;

        PlayerSession Open(string root)
        {
            var s = new PlayerSession(new SidPlayer(env.Roms),
                new AppConfiguration { Volume = 0, AutoAdvance = true, HvscRootFolder = root }, env.Roms)
            {
                Dice = new Random(1),
            };
            s.Player.ApplySettings(s.Player.Settings with { PowerOnDelay = 1000, DefaultC64Model = 0, ForceC64Model = true });
            return s;
        }

        static void WaitFor(Func<bool> ready)
        {
            if (!SpinWait.SpinUntil(ready, TimeSpan.FromSeconds(60)))
                throw new TimeoutException("Timed out waiting for the render or device.");
        }

        static byte[] EarlyJam()
        {
            byte[] sid = Fixtures.JamPsid();
            sid[0x7c + 8] = 8; // beyond 100 ms, within the live prefill
            return sid;
        }

        foreach (bool addTune in new[] { true, false })
        r.Check($"folder shuffle checks the rest of the round after a failed prefill (new tune {addTune})", () =>
        {
            var (root, tunes) = Fixtures.ShortTuneCollection(env.Scratch, $"shuffle-prefill-{addTune}",
                ["A.sid", "B.sid", "C.sid"], 1, "0:01", i => i == 0 ? null : EarlyJam());
            using var s = Open(root);
            s.SetPlayOrder(PlayOrders.ShuffleFolder);
            s.Reopen(tunes[0], 1);
            WaitFor(() => s.Player.CacheInfo.Complete);
            s.Seek(TimeSpan.FromMilliseconds(900));
            s.TogglePlay();
            WaitFor(() => !s.Player.IsPlaying);
            // Only D will play in the new round. With this seed its first
            // candidate is B, whose prefill has already failed.
            File.WriteAllBytes(tunes[0], EarlyJam());
            foreach (int i in new[] { 1, 2 })
            {
                s.Poll();
                if (s.CurrentFile != tunes[i] || !s.HasPendingPlayback)
                    return false;
                WaitFor(() => !s.Player.CacheInfo.Rendering);
            }
            string extra = Path.Combine(Path.GetDirectoryName(tunes[0])!, "D.sid");
            if (addTune)
                File.WriteAllBytes(extra, Fixtures.SilentPsid(1));
            string? last = null;
            for (int i = 0; i < 6 && s.HasPendingFiles; i++)
            {
                last = s.Poll();
                if (s.HasPendingFiles)
                    WaitFor(() => !s.Player.CacheInfo.Rendering);
            }
            return addTune ? s.CurrentFile == extra && s.Player.IsPlaying
                : last?.Contains("No playable tune") == true && !s.HasPendingPlayback && !s.Player.IsPlaying;
        });

        r.Check("a manual subtune keeps its playable PCM after a failed live prefill", () =>
        {
            byte[] sid = Fixtures.SilentPsid(2);
            // Init saves the zero-based song. Song 1 stays silent forever.
            // Song 2 trips at the eighth play, after its 100 ms of audio.
            byte[] code = [
                0x85, 0xFB, 0x60,              // STA $FB, RTS
                0xA5, 0xFB, 0xF0, 0x07,        // LDA $FB, BEQ return
                0xE6, 0xFB, 0xC9, 0x08,        // INC $FB, CMP #8
                0xD0, 0x01, 0x02, 0x60,        // BNE return, JAM, RTS
            ];
            code.CopyTo(sid, 0x7c);
            var (root, tunes) = Fixtures.ShortTuneCollection(env.Scratch, "manual-short-prefill",
                ["A.sid"], 2, "0:00.100", _ => sid);
            using var s = Open(root);
            var status = new StatusLine();
            using var driver = new SessionDriver(s, status);
            s.Reopen(tunes[0], 1);
            driver.Start();
            s.TogglePlay();
            driver.Run(() => s.StepSubtune(1));
            WaitFor(() => !s.Player.CacheInfo.Rendering);
            driver.WatchPlayback();
            if (s.Player.CurrentInfo.CurrentSong != 2 || s.Player.IsPlaying || s.HasPendingPlayback
                || !s.Player.CacheInfo.Complete || status.Error?.Message.Contains("PCM") != true)
                return false;
            s.ToggleCacheSource();
            s.TogglePlay();
            WaitFor(() => !s.Player.IsPlaying);
            return s.Player.CacheInfo.PlayingFromCache && s.Player.CurrentTime == TimeSpan.FromMilliseconds(100);
        });

        foreach (string action in new[] { "PgDn", "N", "mute", "Next", "reported", "success", "resize", "resize-reported", "resize-cancel" })
        r.Check($"one correctly marked WAV result across {action}", () =>
        {
            bool resize = action.StartsWith("resize", StringComparison.Ordinal);
            // Allow time for the collection refresh even on a busy runner.
            int seconds = action == "resize-cancel" ? 55 : resize ? 20 : 6;
            var oldLength = TimeSpan.FromSeconds(seconds);
            var (root, files) = Fixtures.ShortTuneCollection(env.Scratch, $"wav-command-{action}",
                ["A.sid", "B.sid"], 2, $"0:{seconds:00}");
            bool fail = action != "success";
            string first = files[0];
            string? other = null;
            if (resize)
            {
                other = Fixtures.ShortTuneCollection(env.Scratch, $"longer-{action}", ["A.sid"], 2, "0:08").Root;
                first = Path.Combine(env.Scratch, $"external-{action}.sid");
                File.Copy(files[0], first);
            }
            using var s = Open(root);
            var p = s.Player;
            s.Reopen(first, 1);
            string wav = Path.Combine(root, "finish.wav");
            if (fail)
                Directory.CreateDirectory(wav);
            var status = new StatusLine();
            using var driver = new SessionDriver(s, status);
            driver.Start();
            p.StartCacheRender(oldLength, wav);
            var running = p.CacheInfo;
            if (!running.Rendering || running.WavPath.Length == 0)
                return false;
            driver.ObserveRender(running, out _);
            if (resize)
            {
                driver.Run(() => s.SetHvscRoot(other));
                // The worker can finish before the command returns. Prove a
                // deferred resize by the two lengths, not a second timing race.
                if (s.CurrentSongLength != TimeSpan.FromSeconds(8) || p.CacheInfo.Total != oldLength)
                    return false;
            }
            if (action == "resize-cancel")
            {
                driver.Run(s.CancelCacheRender);
                driver.WatchPlayback();
                return !File.Exists(wav) && p.CacheInfo.Total == TimeSpan.FromSeconds(8)
                    && status.History.Count(e => e.Text.Contains("cancelled")) == 1;
            }
            WaitFor(() => !p.CacheInfo.Rendering);
            if (action is "reported" or "resize-reported")
                driver.ReportFinishedRender(p.CacheInfo);
            switch (action)
            {
                case "Next":
                    Action<MediaCommand>? key = null;
                    driver.UseMediaKeys(receive => { key = receive; return null; });
                    key!(MediaCommand.Next);
                    break;
                case "N": driver.Run(() => s.StepSubtune(1)); break;
                case "mute": driver.Run(() => s.ToggleVoice(s.Voices.Voices.First())); break;
                default:
                    if (!resize)
                        driver.Run(() => s.StepFile(1));
                    break;
            }
            for (int i = 0; i < 3; i++)
            {
                driver.WatchPlayback();
                driver.ReportFinishedRender(p.CacheInfo);
            }
            var reports = status.History.Where(e => e.Text.Contains("finish.wav")).ToArray();
            bool changed = resize ? p.CacheInfo.Total == TimeSpan.FromSeconds(8)
                : action == "mute" ? s.Voices.Muted != 0
                : action == "N" ? p.CurrentInfo.CurrentSong == 2 : s.CurrentFile == files[1];
            return changed && reports.Length == 1 && reports[0].IsError == fail && File.Exists(wav) != fail;
        });
    }
}
