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

        static void PlayFirst(PlayerSession s, string file)
        {
            s.SetPlayOrder(PlayOrders.ShuffleFolder);
            s.Reopen(file, 1);
            WaitFor(() => s.Player.CacheInfo.Complete);
            s.Seek(TimeSpan.FromMilliseconds(900));
            s.TogglePlay();
            WaitFor(() => !s.Player.IsPlaying);
        }

        static void ShortenSecondSong(string root, bool preserveStamp = false)
        {
            string catalogue = Path.Combine(root, "DOCUMENTS", "Songlengths.md5");
            DateTime stamp = File.GetLastWriteTimeUtc(catalogue);
            string[] lines = File.ReadAllLines(catalogue);
            lines[4] = lines[4][..lines[4].IndexOf('=')] + "=0:00.100";
            File.WriteAllText(catalogue, string.Join('\n', lines) + "\n");
            if (preserveStamp)
                File.SetLastWriteTimeUtc(catalogue, stamp);
        }

        foreach (string change in new[] { "new tune True", "new tune False", "repaired", "shorter", "external", "same stamp" })
        r.Check($"folder shuffle checks the rest of the round after a failed prefill ({change})", () =>
        {
            var (root, tunes) = Fixtures.ShortTuneCollection(env.Scratch, $"shuffle-prefill-{change}",
                ["A.sid", "B.sid", "C.sid"], 1, change == "same stamp" ? "0:01.000" : "0:01", i => i == 0 ? null : EarlyJam());
            using var s = Open(root);
            PlayFirst(s, tunes[0]);
            // With this seed B is the first draw of the new round, after
            // the failed prefills of both B and C in the original round.
            File.WriteAllBytes(tunes[0], EarlyJam());
            foreach (int i in new[] { 1, 2 })
            {
                s.Poll();
                if (s.CurrentFile != tunes[i] || !s.HasPendingPlayback)
                    return false;
                WaitFor(() => !s.Player.CacheInfo.Rendering);
            }
            string extra = Path.Combine(Path.GetDirectoryName(tunes[0])!, "D.sid");
            if (change == "new tune True")
                File.WriteAllBytes(extra, Fixtures.SilentPsid(1));
            if (change == "repaired")
                File.WriteAllBytes(tunes[1], Fixtures.SilentPsid(1));
            if (change is "shorter" or "external" or "same stamp")
                ShortenSecondSong(root, preserveStamp: change == "same stamp");
            if (change == "shorter")
                s.SetHvscRoot(root);
            string? last = null;
            for (int i = 0; i < 6 && s.HasPendingFiles; i++)
            {
                last = s.Poll();
                if (s.HasPendingFiles)
                    WaitFor(() => !s.Player.CacheInfo.Rendering);
            }
            return change switch
            {
                "new tune True" => s.CurrentFile == extra && s.Player.IsPlaying,
                "repaired" => s.CurrentFile == tunes[1] && s.Player.IsPlaying,
                "shorter" or "external" or "same stamp" => s.CurrentFile == tunes[1] && s.Player.CacheInfo.PlayingFromCache
                    && s.CurrentSongLength == TimeSpan.FromMilliseconds(100) && !s.HasPendingFiles,
                _ => last?.Contains("No playable tune") == true && !s.HasPendingPlayback && !s.Player.IsPlaying,
            };
        });

        r.Check("Previous from an unheard automatic load starts with the newest history entry", () =>
        {
            foreach (string action in new[] { "direct", "media", "stop", "cancel", "disable", "older" })
            {
                var (root, tunes) = Fixtures.ShortTuneCollection(env.Scratch, $"previous-{action}",
                    ["A.sid", "B.sid", "C.sid"], 1, "0:01", i => i == 1 ? EarlyJam() : null);
                using var s = Open(root);
                string older = Path.Combine(root, "Earlier.sid");
                if (action == "older")
                {
                    File.WriteAllBytes(older, Fixtures.SilentPsid(1));
                    s.LoadTune(older);
                }
                PlayFirst(s, tunes[0]);
                s.Poll();
                WaitFor(() => !s.Player.CacheInfo.Rendering);
                if (s.CurrentFile != tunes[1] || !s.HasPendingFiles || s.Player.IsPlaying ||
                    s.Library.Recent[0].Path != tunes[0] || AppConfigStore.Load().Config.LastSidFile != tunes[0])
                    return false;
                switch (action)
                {
                    case "stop": s.Stop(); break;
                    case "cancel": s.CancelRender(); break;
                    case "disable": s.ToggleAutoAdvance(); break;
                }
                if (action == "media")
                {
                    using var driver = new SessionDriver(s, new StatusLine());
                    Action<MediaCommand>? send = null;
                    driver.UseMediaKeys(receive => { send = receive; return null; });
                    send!(MediaCommand.Previous);
                    driver.WatchPlayback();
                }
                else
                    s.StepFile(-1);
                if (s.CurrentFile != tunes[0] || !s.Player.IsPlaying || s.HasPendingFiles)
                    return false;
                if (action == "older")
                {
                    s.StepFile(-1);
                    if (s.CurrentFile != older || !s.Player.IsPlaying)
                        return false;
                }
            }
            return true;
        }, "A remains the previous tune both during and after the failed prefill of B");

        foreach (bool shortTrack in new[] { false, true })
        r.Check($"shuffle history counts a failed prefill only if PCM played (short {shortTrack})", () =>
        {
            var (root, tunes) = Fixtures.ShortTuneCollection(env.Scratch, $"history-prefill-{shortTrack}",
                ["A.sid", "B.sid", "C.sid"], 1, "0:01", i => i == 1 ? EarlyJam() : null);
            if (shortTrack)
                ShortenSecondSong(root);
            using var s = Open(root);
            PlayFirst(s, tunes[0]);
            s.Poll();
            if (s.CurrentFile != tunes[1] || !s.HasPendingFiles)
                return false;
            WaitFor(() => !s.Player.CacheInfo.Rendering);
            s.Poll();
            if (shortTrack)
            {
                if (!s.Player.CacheInfo.PlayingFromCache || s.Library.Recent[0].Path != tunes[1]
                    || AppConfigStore.Load().Config.LastSidFile != tunes[1])
                    return false;
                WaitFor(() => !s.Player.IsPlaying);
                s.Poll();
            }
            if (s.CurrentFile != tunes[2] || !s.Player.IsPlaying || s.Library.Recent[0].Path != tunes[2]
                || s.Library.Recent[1].Path != tunes[shortTrack ? 1 : 0])
                return false;
            // A history lookup must work independently of automatic advance.
            s.ToggleAutoAdvance();
            if (shortTrack)
                s.StepFile(-1);
            else
            {
                using var driver = new SessionDriver(s, new StatusLine());
                Action<MediaCommand>? send = null;
                driver.UseMediaKeys(receive => { send = receive; return null; });
                send!(MediaCommand.Previous);
                driver.WatchPlayback();
            }
            if (shortTrack)
            {
                WaitFor(() => !s.Player.CacheInfo.Rendering);
                s.Poll();
                if (s.CurrentFile != tunes[1] || !s.Player.CacheInfo.PlayingFromCache || s.HasPendingFiles)
                    return false;
                s.StepFile(-1);
            }
            return s.CurrentFile == tunes[0] && s.Player.IsPlaying;
        });

        r.Check("a shuffle of exclusively failing live streams stops after one failed round", () =>
        {
            byte[] sid = Fixtures.JamPsid();
            sid[0x7c + 8] = 24; // starts, but fails before its one-second duration
            var (root, tunes) = Fixtures.ShortTuneCollection(env.Scratch, "late-jam",
                ["Start.sid", "A.sid", "B.sid", "C.sid"], 1, "0:01", i => i == 0 ? null : sid);
            using var s = Open(root);
            PlayFirst(s, tunes[0]);
            File.Delete(tunes[0]);
            var tried = new HashSet<string>();
            for (int i = 0; i < 3; i++)
            {
                s.Poll();
                WaitFor(() => !s.Player.IsPlaying && !s.Player.CacheInfo.Rendering);
                if (s.CurrentFile is not string file || !tried.Add(file) ||
                    s.Player.CurrentTime == TimeSpan.Zero || string.IsNullOrEmpty(s.Player.AudioDebug.LastError))
                    return false;
            }
            return s.Poll()?.Contains("No playable tune") == true && !s.Player.IsPlaying && !s.HasPendingPlayback;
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

        foreach (string action in new[] { "file", "subtune", "file race", "subtune race", "failed", "reported" })
        r.Check($"one WAV outcome when a live failure triggers auto-advance ({action})", () =>
        {
            bool cancel = action is "file" or "subtune";
            int songs = action is "file" or "file race" ? 1 : 2;
            byte[] sid = cancel ? Fixtures.SilentPsid(songs) : Fixtures.JamPsid();
            sid[15] = (byte)songs;
            var (root, files) = Fixtures.ShortTuneCollection(env.Scratch, $"wav-auto-{action}",
                ["A.sid", "B.sid"], songs, "0:04", i => i == 0 ? sid : null);
            using var s = Open(root);
            var p = s.Player;
            s.LoadTune(files[0]);
            // Stop the live device below the session for the cancellation
            // cases. A long, playable source keeps the WAV worker busy.
            // With a real JAM the offline engine can hit the same fault
            // before the device has stopped. Exercise both orders below.
            if (cancel)
            {
                if (!p.IsPlaying || p.CacheInfo.PlayingFromCache)
                    return false;
                p.Pause();
            }
            WaitFor(() => !p.IsPlaying && !p.CacheInfo.Rendering);
            if ((!cancel && string.IsNullOrEmpty(p.AudioDebug.LastError)) || p.CurrentTime >= TimeSpan.FromSeconds(4))
                return false;

            // Start the export after the device has stopped, before the
            // first poll observes the failure and discards the old cache.
            var status = new StatusLine();
            using var driver = new SessionDriver(s, status);
            driver.Start();
            string path = Path.Combine(root, "first.wav");
            byte[] original = "earlier export"u8.ToArray();
            File.WriteAllBytes(path, original);
            p.StartCacheRender(TimeSpan.FromSeconds(cancel ? 60 : action == "reported" ? 1 : 4), path);
            var started = p.CacheInfo;
            if (cancel && (!started.Rendering || started.WavPath != path))
                return false;
            driver.ObserveRender(started with { Rendering = true, WavPath = path }, out _);
            if (action is "failed" or "reported")
                WaitFor(() => !p.CacheInfo.Rendering);
            if (action == "reported")
                driver.ReportFinishedRender(p.CacheInfo);
            for (int i = 0; i < 3; i++)
            {
                driver.WatchPlayback();
                driver.ReportFinishedRender(p.CacheInfo);
            }

            if (songs == 1 ? s.CurrentFile != files[1] : p.CurrentInfo.CurrentSong != 2)
                return false;
            string next = songs == 1 ? "B.sid" : "Subtune 2 of 2";
            string stopped = cancel ? "Playback stopped unexpectedly." : "Playback stopped:";
            if (!status.History.Any(e => e.Text.Contains(stopped) && e.Text.Contains(next)))
                return false;
            var reports = status.History.Where(e => e.Text.Contains("WAV")).ToArray();
            var final = p.LastExport(path);
            Console.WriteLine($"          {action}: result={final.LastResult}, reports={string.Join(" | ", reports.Select(e => e.Text))}");
            if (reports.Length != 1 || final.Rendering)
                return false;
            if (action == "reported")
                return final.LastResult == 0 && reports[0].Text.Contains("WAV written:")
                    && new FileInfo(path).Length == 44 + p.SampleRate * 4;
            if (!File.ReadAllBytes(path).SequenceEqual(original))
                return false;
            if (final.LastResult < 0)
                return !cancel && final.LastResult == -93 && reports[0].IsError && reports[0].Text.Contains("WAV export failed:");
            return action != "failed" && final.LastResult == 1 && !reports[0].IsError
                && reports[0].Text.Contains("first.wav was cancelled");
        });

        foreach (string action in new[] { "drop", "shuffle", "direct", "later batch" })
        foreach (string outcome in new[] { "success", "failure", "cancel" })
        r.Check($"one WAV {outcome} after a late SID rejection ({action})", () =>
        {
            var (root, files) = Fixtures.ShortTuneCollection(env.Scratch, $"wav-rejection-{action}-{outcome}",
                ["A.sid", "B.sid", "C.sid"], 1, "0:04");
            // A valid header with no space for the PSID driver. The engine
            // rejects B only after it has released A and joined A's worker.
            byte[] sid = Fixtures.SilentPsid(1);
            sid[0x78] = 0xff;
            File.WriteAllBytes(files[1], sid);
            using var s = Open(root);
            s.Reopen(files[0], 1);
            if (action == "shuffle")
                s.SetPlayOrder(PlayOrders.ShuffleFolder); // seed 1 draws B, then C
            var status = new StatusLine();
            using var driver = new SessionDriver(s, status);
            driver.Start();
            string path = Path.Combine(root, "first.wav");
            if (outcome == "failure")
                Directory.CreateDirectory(path);
            var p = s.Player;
            p.StartCacheRender(TimeSpan.FromMilliseconds(outcome == "cancel" ? 60_000 : 100), path);
            driver.ObserveRender(p.CacheInfo with { Rendering = true, WavPath = path }, out _);
            if (outcome != "cancel")
                WaitFor(() => !p.CacheInfo.Rendering);

            switch (action)
            {
                case "drop": driver.Run(() => s.PlayDropped([files[1], files[2]])); break;
                case "shuffle": driver.Run(() => s.StepFile(1)); break;
                case "direct": driver.Run(() => s.LoadTune(files[1])); break;
                default:
                    var missing = Enumerable.Range(0, 20).Select(i => Path.Combine(root, $"missing-{i}.sid"));
                    driver.Run(() => s.PlayDropped([.. missing, files[1]]));
                    if (!s.HasPendingFiles || s.CurrentFile != files[0])
                        return false;
                    break;
            }
            for (int i = 0; i < 3; i++)
            {
                driver.WatchPlayback();
                driver.ReportFinishedRender(p.CacheInfo);
            }
            bool rejected = action is "direct" or "later batch";
            if (rejected ? s.HasTune || status.Error is null
                : s.CurrentFile != files[2] || !p.IsPlaying || !status.History.Any(e => e.Text.Contains("Skipped 1 file")))
                return false;
            var reports = status.History.Where(e => e.Text.Contains("first.wav")).ToArray();
            var result = p.LastExport(path);
            if (reports.Length != 1 || reports[0].IsError != (rejected || outcome == "failure") || result.Rendering)
                return false;
            return outcome switch
            {
                "success" => result.LastResult == 0 && result.WavPath == path && reports[0].Text.Contains("WAV written")
                    && new FileInfo(path).Length == 44 + p.SampleRate * 4 / 10,
                "failure" => result.LastResult == -96 && reports[0].Text.Contains("replace WAV") && Directory.Exists(path),
                _ => result.LastResult == 1 && reports[0].Text.Contains("cancelled") && !File.Exists(path),
            };
        });

        foreach (string change in new[] { "load", "subtune", "cancel", "refused" })
        r.Check($"the WAV result survives a concurrent {change} and agrees with the replaced file", () =>
        {
            var (root, files) = Fixtures.ShortTuneCollection(env.Scratch, $"wav-boundary-{change}",
                ["A.sid", "B.sid"], 2, "0:01");
            using var s = Open(root);
            var p = s.Player;
            s.Reopen(files[0], 1);
            string path = Path.Combine(root, "first.wav");
            // A real, previously successful export to the same destination.
            // Neither existence nor a previous success can settle this job.
            p.StartCacheRender(TimeSpan.FromMilliseconds(100), path);
            WaitFor(() => !p.CacheInfo.Rendering);
            byte[] original = File.ReadAllBytes(path);
            if (original.Length != 44 + p.SampleRate * 4 / 10)
                return false;
            var status = new StatusLine();
            using var driver = new SessionDriver(s, status);
            driver.Start();
            var duration = TimeSpan.FromSeconds(change == "cancel" ? 60 : 1);
            if (change != "cancel")
            {
                p.StartCacheRender(duration, null);
                WaitFor(() => !p.CacheInfo.Rendering);
            }
            p.StartCacheRender(duration, path);
            // A tiny export can already be finished by the first poll.
            // Recreate the observation, never the result, in that case.
            driver.ObserveRender(p.CacheInfo with { Rendering = true, WavPath = path }, out _);
            switch (change)
            {
                case "cancel": driver.Run(s.CancelCacheRender); break;
                case "subtune": driver.Run(() => s.StepSubtune(1)); break;
                case "refused": driver.Run(() => s.LoadTune(path + ".missing")); break;
                default: driver.Run(() => s.StepFile(1)); break;
            }
            WaitFor(() => !p.CacheInfo.Rendering);
            driver.ReportFinishedRender(p.CacheInfo);
            driver.ReportFinishedRender(p.CacheInfo);
            var result = p.LastExport(path);
            byte[] destination = File.ReadAllBytes(path);
            bool replaced = !original.SequenceEqual(destination);
            int written = status.History.Count(e => e.Text.Contains("WAV written:", StringComparison.Ordinal));
            int cancelled = status.History.Count(e => e.Text.Contains("cancelled", StringComparison.Ordinal));
            if (change == "refused" && (s.CurrentFile != files[0] || !replaced))
                return false;
            if (change == "cancel" && replaced)
                return false;
            return !result.Rendering && (replaced
                ? result is { Complete: true, LastResult: 0 } && result.WavPath == path
                    && result.Total == duration && destination.Length == 44 + p.SampleRate * 4
                    && written == 1 && cancelled == 0
                : result.LastResult > 0 && result.WavPath.Length == 0 && written == 0 && cancelled == 1);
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
