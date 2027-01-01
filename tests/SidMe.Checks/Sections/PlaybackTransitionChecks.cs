using SidMe.App;
using SidMe.Checks.Harness;
using SidMe.Config;
using SidMe.Model;

namespace SidMe.Checks.Sections;

/// <summary>Control actions while a different mix or a comparison is rendering.</summary>
internal static class PlaybackTransitionChecks
{
    public static void Run(CheckRunner r, TestEnv env)
    {
        if (!r.Section("Playback transitions", Needs.Player))
            return;

        PlaybackRecoveryChecks.Run(r, env);

        string tune = Path.Combine(env.Scratch, "transitions.sid");
        File.WriteAllBytes(tune, Fixtures.SilentPsid());
        PlayerSession Open()
        {
            var session = new PlayerSession(new SidPlayer(env.Roms),
                new AppConfiguration { AutoAdvance = false, HvscRootFolder = null }, env.Roms);
            session.Reopen(tune, 1);   // paused, so cursor assertions can be exact
            return session;
        }

        static bool WaitFor(Func<bool> ready) => SpinWait.SpinUntil(ready, TimeSpan.FromSeconds(60));

        r.Check("two open players save only their own edits and report damage after startup", () =>
        {
            string dir = Directory.CreateDirectory(Path.Combine(env.Scratch, "two-players")).FullName;
            string? before = Environment.GetEnvironmentVariable(AppConfigStore.ConfigDirectoryVariable);
            Environment.SetEnvironmentVariable(AppConfigStore.ConfigDirectoryVariable, dir);
            try
            {
                AppConfigStore.Save(new AppConfiguration { Volume = 1, HvscRootFolder = null });
                using var a = Startup.Open().Session;
                using var b = Startup.Open().Session;
                string? previous = a.Config.LastSidFile;
                a.Reopen(tune, 1);
                a.ToggleAutoAdvance();
                a.SetPlayOrder(PlayOrders.ShuffleFolder);
                // Changing the order must not turn a passive open into a
                // selection. Only Play establishes the new resume point.
                if (AppConfigStore.Load().Config.LastSidFile != previous)
                    return false;
                a.TogglePlay();
                a.Stop();
                b.AdjustVolume(-5);
                if (b.SavePendingSettings() is not null)
                    return false;
                a.Config.WindowWidth = 1100;
                if (a.TrySaveConfig() is not null)
                    return false;
                var saved = AppConfigStore.Load().Config;
                if (saved.AutoAdvance || saved.Volume != 0.75f || saved.WindowWidth != 1100
                    || saved.PlayOrder != PlayOrders.ShuffleFolder || saved.LastSidFile != tune || saved.LastSubtune != 1)
                    return false;
                const string damaged = "{\"Volume\":0.2,";
                File.WriteAllText(AppConfigStore.ConfigPath, damaged);
                b.AdjustVolume(-1);
                return b.SavePendingSettings()?.Contains("left untouched", StringComparison.Ordinal) == true
                    && File.ReadAllText(AppConfigStore.ConfigPath) == damaged;
            }
            finally { Environment.SetEnvironmentVariable(AppConfigStore.ConfigDirectoryVariable, before); }
        }, "changing window width keeps volume, order and tune, and a later invalid file triggers a warning");

        r.Check("a refused settings backup protects both the original and an existing backup for this session", () =>
        {
            string dir = Directory.CreateDirectory(Path.Combine(env.Scratch, "refused-backup")).FullName;
            string file = Path.Combine(dir, "settings.json");
            string? before = Environment.GetEnvironmentVariable(AppConfigStore.ConfigDirectoryVariable);
            Environment.SetEnvironmentVariable(AppConfigStore.ConfigDirectoryVariable, dir);
            try
            {
                const string broken = "{ \"Volume\": 0.7, broken";
                File.WriteAllText(file, broken);
                File.WriteAllText(file + ".bad", "earlier backup");
                var (session, status, _) = Startup.Open();
                using (session)
                {
                    if (status?.Contains("could not be moved", StringComparison.Ordinal) != true
                        || File.ReadAllText(file + ".bad") != "earlier backup")
                        return false;
                    File.Delete(file + ".bad");
                    session.AdjustVolume(-1);
                    session.Reopen(tune, 1);
                    session.ToggleAutoAdvance();
                    if (session.TrySaveConfig() is null || File.ReadAllText(file) != broken)
                        return false;
                }
                Directory.CreateDirectory(file + ".bad");
                if (AppConfigStore.Load().Result != AppConfigStore.ConfigLoadResult.BackupFailed)
                    return false;
                Directory.Delete(file + ".bad");
                return AppConfigStore.Load().Result == AppConfigStore.ConfigLoadResult.Corrupt
                    && !File.Exists(file) && File.ReadAllText(file + ".bad") == broken;
            }
            finally
            {
                Environment.SetEnvironmentVariable(AppConfigStore.ConfigDirectoryVariable, before);
            }
        }, "blocked backup, later saves and a successful recovery keep every original byte");

        r.Check("auto-advance handles consecutive endings even when the next poll is late", () =>
        {
            var (root, files) = Fixtures.ShortTuneCollection(env.Scratch, "late-poll", ["A.sid"], 3, "0:00.250");
            using var session = new PlayerSession(new SidPlayer(env.Roms),
                new AppConfiguration { AutoAdvance = true, HvscRootFolder = root }, env.Roms);
            session.LoadTune(files[0], 1);
            for (int expected = 2; expected <= 3; expected++)
            {
                // No poll inside either song. A busy dialog can span a short sound effect.
                if (!WaitFor(() => session.Player.CurrentTime.TotalMilliseconds >= 250))
                    return false;
                session.Poll();
                if (session.Player.CurrentInfo.CurrentSong != expected)
                    return false;
            }
            return true;
        }, "each new subtune has its own end even if its first poll comes after it has ended");

        r.Check("a volume command between the PCM end and the next poll preserves auto-advance", () =>
        {
            var (root, files) = Fixtures.ShortTuneCollection(env.Scratch, "volume-end", ["A.sid"], 2, "0:00.500");
            using var session = new PlayerSession(new SidPlayer(env.Roms),
                new AppConfiguration { AutoAdvance = true, HvscRootFolder = root }, env.Roms);
            using var driver = new SessionDriver(session, new StatusLine());
            session.Reopen(files[0], 1);
            if (!WaitFor(() => session.Player.CacheInfo.Complete))
                return false;
            session.Seek(TimeSpan.FromMilliseconds(250));
            driver.Run(session.TogglePlay);
            if (!WaitFor(() => !session.Player.IsPlaying))
                return false;
            driver.Run(() => session.AdjustVolume(-1));
            driver.WatchPlayback();
            if (session.Player.CurrentInfo.CurrentSong != 2 || !session.Player.IsPlaying)
                return false;
            driver.Run(session.Stop);
            driver.WatchPlayback();
            return !session.Player.IsPlaying && driver.Status.Error is null;
        }, "advance on a natural end, never after a deliberate stop");

        r.Check("a ROM probe compares contents with the running engine on every request", () =>
        {
            var active = new RomSet(null, null, null, "startup");
            using var session = new PlayerSession(new SidPlayer(active), new AppConfiguration(), active);
            var found = new RomSet(new byte[8192], null, null, "new");
            return session.ReprobeRoms(found).Contains("restart", StringComparison.Ordinal)
                && session.ReprobeRoms(found).Contains("restart", StringComparison.Ordinal)
                && session.ReprobeRoms(active).Contains("unchanged", StringComparison.Ordinal)
                && !found.SameContents(found with { Kernal = [1, .. new byte[8191]] })
                && found.SameContents(found with { Kernal = new byte[8192], SourceDirectory = "copy" });
        }, "a second probe cannot imply that the emulator has loaded new ROMs");

        r.Check("quitting immediately after a subtune change saves the new selection", () =>
        {
            using (var session = Open())
            {
                session.SelectSubtune(2);
                if (session.Config.LastSubtune != 2 || AppConfigStore.Load().Config.LastSubtune != 1
                    || session.SavePendingSettings() is not null)
                    return false;
            }
            return AppConfigStore.Load().Config.LastSubtune == 2;
        }, "subtune 2 on disk without waiting for the delayed save");

        r.Check("X ends a comparison during a render and leaves the WAV export alone", () =>
        {
            using var session = Open();
            var player = session.Player;
            string path = Path.Combine(env.Scratch, "still-exporting.wav");
            player.StartCacheRender(CacheFiles.DefaultTargetLength, path);
            session.ToggleCompare();
            if (session.Compared is null || !player.CacheInfo.Rendering)
                return false;
            string message = session.CancelRender();
            session.Poll();
            var after = player.CacheInfo;
            return message.StartsWith("Comparison ended", StringComparison.Ordinal)
                && session.Compared is null && !session.IsComparePending && !player.CompareInfo.Active
                && after.Rendering && after.WavPath == path;
        }, "no pending or active B, the same WAV still rendering");

        r.Check("the cache button stops A without ending B", () =>
        {
            using var session = Open();
            session.ToggleCompare();
            session.CancelCacheRender();
            return !session.Player.CacheInfo.Rendering && session.Compared is not null;
        }, "only the requested job stopped");

        r.Check("when B is heard, seek uses B's extent and reports the clamped time", () =>
        {
            using var session = Open();
            var player = session.Player;
            player.StartCacheRender(TimeSpan.FromSeconds(2), null);
            player.StartCompare(player.Settings with { ForceSidModel = true, DefaultSidModel = 1 }, TimeSpan.FromSeconds(12));
            if (!WaitFor(() => player.CacheInfo.Complete && player.CompareInfo.Complete) || !player.SelectCompared(true))
                return false;
            player.SeekCache(TimeSpan.FromSeconds(4));
            string forward = session.Seek(1);
            bool moved = player.CurrentTime == TimeSpan.FromSeconds(9);
            string end = session.Seek(1);
            Console.WriteLine($"          {forward} / {end}");
            return moved && player.CompareInfo.HeardOther && player.CurrentTime == TimeSpan.FromSeconds(12)
                && forward.Contains("00:09.0", StringComparison.Ordinal) && end.Contains("00:12.0", StringComparison.Ordinal);
        }, "from 4 s to 9 s, then to the end of B at 12 s, even though A ends at 2 s");

        r.Check("seeking forward after a voice change can still use the old mix", () =>
        {
            using var session = Open();
            var player = session.Player;
            if (!WaitFor(() => player.CacheInfo.Rendered >= TimeSpan.FromSeconds(15)))
                return false;
            session.Seek(TimeSpan.FromSeconds(10));
            session.ToggleVoice(session.Voices.Voices.First());
            string forward = session.Seek(1);
            if (player.CurrentTime != TimeSpan.FromSeconds(15))
                return false;

            // Catching up with a cursor near the start must not throw away the
            // rest of the playable range before the second seek.
            session.Seek(TimeSpan.FromSeconds(-15));
            if (!WaitFor(() => player.CacheInfo.Rendered >= TimeSpan.FromSeconds(1)))
                return false;
            string caughtUp = session.Seek(TimeSpan.FromSeconds(12));
            Console.WriteLine($"          {forward} / {caughtUp}");
            bool once = !player.IsPlaying && player.CurrentTime == TimeSpan.FromSeconds(12)
                && forward.Contains("00:15.0", StringComparison.Ordinal) && caughtUp.Contains("00:12.0", StringComparison.Ordinal);
            session.Seek(TimeSpan.FromSeconds(-12));
            session.ToggleVoice(session.Voices.Voices.ElementAt(1));
            session.Seek(TimeSpan.FromSeconds(12));
            return once && player.CurrentTime == TimeSpan.FromSeconds(12) && player.CacheInfo.PlayingFromCache
                && WaitFor(() => player.CacheInfo.Rendered >= TimeSpan.FromSeconds(12)) && player.CurrentTime == TimeSpan.FromSeconds(12);
        }, "seek to 12 s after one and two changes, retaining the target while the new mix catches up");

        r.Check("a seek after X restarts the interrupted PCM job without losing the paused position", () =>
        {
            using var session = Open();
            var player = session.Player;
            if (!WaitFor(() => player.CacheInfo.Rendered >= TimeSpan.FromSeconds(2)))
                return false;
            session.Seek(TimeSpan.FromSeconds(1));
            session.CancelCacheRender();
            var before = player.CacheInfo;
            string note = session.Seek(TimeSpan.FromMinutes(2));
            var after = player.CacheInfo;
            return before is { Complete: false, Rendering: false, PlayingFromCache: true }
                && note.StartsWith("Rendering the PCM cache again.", StringComparison.Ordinal)
                && after is { Rendering: true, PlayingFromCache: true } && after.RenderedSamples >= before.RenderedSamples
                && !player.IsPlaying && player.CurrentTime == TimeSpan.FromSeconds(1)
                && WaitFor(() => player.CacheInfo.Rendered > before.Rendered);
        }, "resume rendering, keep the prefix and cursor, and grow past the previous end");

        r.Check("a cancelled mix cannot fall back to the old voices near its end", () =>
        {
            using var session = Open();
            var player = session.Player;
            if (!WaitFor(() => player.CacheInfo.Rendered >= TimeSpan.FromSeconds(6)))
                return false;
            session.Seek(TimeSpan.FromMilliseconds(100));
            session.ToggleVoice(session.Voices.Voices.First());
            if (!WaitFor(() => player.CacheInfo.Rendered > TimeSpan.FromSeconds(1)))
                return false;
            session.CancelCacheRender();
            TimeSpan end = player.CacheInfo.Rendered;
            // Inside the last 250 ms the previous mix used to take over again.
            player.SeekCache(end - TimeSpan.FromMilliseconds(80));
            player.Play();
            return WaitFor(() => !player.IsPlaying) && player.CurrentTime == end;
        }, "play to the end of the interrupted mix, never the end of the longer original");

        r.Check("a longer catalogue entry keeps the play request on both sides of the end-of-song poll", () =>
        {
            var (shortRoot, files) = Fixtures.ShortTuneCollection(env.Scratch, "extension-before", ["A.sid", "B.sid"], 1, "0:06");
            var (longRoot, _) = Fixtures.ShortTuneCollection(env.Scratch, "extension-after", ["A.sid", "B.sid"], 1, "0:09");
            string outside = Directory.CreateDirectory(Path.Combine(env.Scratch, "extension-files")).FullName;
            foreach (string file in files)
                File.Copy(file, Path.Combine(outside, Path.GetFileName(file)));
            var oldEnd = TimeSpan.FromSeconds(6);
            var newEnd = TimeSpan.FromSeconds(9);

            bool Check(string name, bool pollFirst, bool cancel)
            {
                // A finished export cannot be cancelled. Only recreate a
                // missed setup, never retry a failed transport assertion.
                for (int attempt = 1; attempt <= 2; attempt++)
                {
                    if (Observe(name, pollFirst, cancel, attempt) is bool result)
                        return result;
                    Console.WriteLine($"          {name}, poll first={pollFirst}: render already finished during setup {attempt}");
                }
                return false;
            }

            bool? Observe(string name, bool pollFirst, bool cancel, int attempt)
            {
                using var session = new PlayerSession(new SidPlayer(env.Roms),
                    new AppConfiguration { AutoAdvance = true, Volume = 0, HvscRootFolder = shortRoot }, env.Roms);
                var player = session.Player;
                string wav = Path.Combine(env.Scratch, $"extension-{name}-{pollFirst}-{attempt}.wav");
                bool WavComplete() => File.Exists(wav) && new FileInfo(wav).Length == 44 + 6 * 48_000 * 4;
                bool Failed(string stage)
                {
                    Console.WriteLine($"          {name}, poll first={pollFirst}, {stage}: {session.CurrentFile}, " +
                        $"playing={player.IsPlaying}, position={player.CurrentTime}, cache={player.CacheInfo}");
                    return false;
                }
                string first = Path.Combine(outside, "A.sid");
                session.Reopen(first, 1);
                if (!WaitFor(() => player.CacheInfo.Complete) || player.CacheInfo.Total != oldEnd)
                    return Failed("initial render");
                session.Seek(TimeSpan.FromMilliseconds(100));
                session.TogglePlay();
                // Play the old mix to its end while the new mix owns the export.
                session.ToggleVoice(session.Voices.Voices.First());
                bool export = name != "advance-pcm";
                if (export)
                    player.StartCacheRender(oldEnd, wav);
                session.Seek(2);
                if (!WaitFor(() => !player.IsPlaying) || player.CurrentTime != oldEnd)
                    return Failed("old end");
                var atEnd = player.CacheInfo;
                if (!atEnd.Rendering && atEnd.Complete && atEnd.LastResult == 0 && (!export || WavComplete()))
                    return null;
                if (!atEnd.Rendering || (atEnd.WavPath.Length > 0) != export)
                    return Failed("expected a pending render");
                if (pollFirst && session.Poll()?.Contains("Moving on", StringComparison.Ordinal) != true)
                    return Failed("end poll");
                if (name == "pause-before")
                {
                    session.Pause();
                    session.CancelRender();
                    session.Poll();
                    return (!player.IsPlaying && session.CurrentFile == first) || Failed("pause before poll");
                }
                if (name is "advance" or "advance-pcm" or "already-finished")
                {
                    // Exercise X on both sides of the actual worker completion.
                    bool finished = name == "already-finished";
                    if (finished && !WaitFor(() => !player.CacheInfo.Rendering))
                        return Failed("wait for WAV");
                    string message = session.CancelRender();
                    var after = player.CacheInfo;
                    session.Poll();
                    if (session.CurrentFile != Path.Combine(outside, "B.sid") || !player.IsPlaying)
                        return Failed($"advance after X ({message})");
                    if (!after.Rendering && after.Complete && after.LastResult == 0 && (!export || WavComplete()))
                    {
                        if (!finished)
                            return null;
                        return message.Contains("No PCM cache render", StringComparison.Ordinal) || Failed(message);
                    }
                    return (!finished && after.LastResult == 1 && !File.Exists(wav)
                        && message.Contains("Moving on", StringComparison.Ordinal)) || Failed(message);
                }
                if (name == "pause") session.Pause();
                if (name == "stop") session.Stop();
                session.SetHvscRoot(longRoot);
                if (cancel)
                {
                    if (session.ExportInProgress is null && WavComplete())
                        return null;
                    session.CancelRender();
                }
                bool continuePlaying = name is not ("pause" or "stop");
                if (!WaitFor(() =>
                    {
                        session.Poll();
                        return player.CacheInfo.Total == newEnd
                            && (continuePlaying ? player.CurrentTime > oldEnd : player.CacheInfo.Complete);
                    }))
                    return Failed("new duration");
                if (cancel ? File.Exists(wav) : !WavComplete())
                    return Failed("WAV contents");
                return (session.CurrentFile == first && player.IsPlaying == continuePlaying
                    && (continuePlaying || player.CurrentTime == (name == "stop" ? TimeSpan.Zero : oldEnd)))
                    || Failed("transport after resize");
            }

            return Check("before-poll", false, false) && Check("after-poll", true, false)
                && Check("cancel", true, true) && Check("pause", true, true)
                && Check("stop", true, true) && Check("advance", true, true)
                && Check("advance", false, true) && Check("advance-pcm", false, true)
                && Check("already-finished", true, false) && Check("already-finished", false, false)
                && Check("pause-before", false, true);
        }, "finish or cancel the old WAV, continue at 6 s unless paused or stopped, and announce an actual advance");

        r.Check("a longer catalogue entry continues the last PCM block without an active WAV", () =>
        {
            var (shortRoot, files) = Fixtures.ShortTuneCollection(env.Scratch, "direct-before", ["A.sid"], 1, "0:03");
            var (longRoot, _) = Fixtures.ShortTuneCollection(env.Scratch, "direct-after", ["A.sid"], 1, "0:09");
            string external = Path.Combine(env.Scratch, "direct.sid");
            File.Copy(files[0], external);
            var oldEnd = TimeSpan.FromSeconds(3);
            foreach (string action in new[] { "end", "finished", "pause", "during" })
            {
                using var session = new PlayerSession(new SidPlayer(env.Roms),
                    new AppConfiguration { AutoAdvance = true, Volume = 0, HvscRootFolder = shortRoot }, env.Roms);
                var player = session.Player;
                session.Reopen(external, 1);
                if (!WaitFor(() => player.CacheInfo.Complete) || player.CacheInfo.Total != oldEnd)
                    return false;
                session.Seek(TimeSpan.FromMilliseconds(100));
                session.TogglePlay();
                if (action != "during")
                {
                    session.Seek(2);
                    if (!WaitFor(() => !player.IsPlaying) || player.CurrentTime != oldEnd)
                        return false;
                }
                if (action == "finished")
                {
                    string wav = Path.Combine(env.Scratch, "direct-finished.wav");
                    player.StartCacheRender(oldEnd, wav);
                    if (!WaitFor(() => !player.CacheInfo.Rendering) || !File.Exists(wav))
                        return false;
                }
                if (action == "pause") session.Pause();
                // No Poll between the last device block and the length change.
                session.SetHvscRoot(longRoot);
                session.Poll();
                if (player.CacheInfo.Total != TimeSpan.FromSeconds(9) || session.CurrentFile != external)
                    return false;
                if (action == "pause")
                {
                    if (player.IsPlaying || player.CurrentTime != oldEnd) return false;
                }
                else if (!player.IsPlaying || !WaitFor(() => player.CurrentTime > oldEnd))
                    return false;
            }
            return true;
        }, "play past the old end before or after its last block, but respect an explicit pause");

        r.Check("turning auto-advance off retires a change waiting for a WAV", () =>
        {
            var (root, files) = Fixtures.ShortTuneCollection(env.Scratch, "retire-advance", ["A.sid", "B.sid"], 1, "0:06");
            var end = TimeSpan.FromSeconds(6);
            foreach (string action in new[] { "finish", "cancel", "before-poll" })
            {
                using var session = new PlayerSession(new SidPlayer(env.Roms),
                    new AppConfiguration { AutoAdvance = true, Volume = 0, HvscRootFolder = root }, env.Roms);
                var player = session.Player;
                session.Reopen(files[0], 1);
                if (!WaitFor(() => player.CacheInfo.Complete) || player.CacheInfo.Total != end)
                    return false;
                session.Seek(TimeSpan.FromMilliseconds(100));
                session.TogglePlay();
                session.ToggleVoice(session.Voices.Voices.First());
                string wav = Path.Combine(env.Scratch, $"retire-{action}.wav");
                player.StartCacheRender(end, wav);
                session.Seek(2);
                if (!WaitFor(() => !player.IsPlaying) || player.CurrentTime != end || session.ExportInProgress is null)
                    return false;
                if (action != "before-poll" && session.Poll()?.Contains("Moving on", StringComparison.Ordinal) != true)
                    return false;
                session.ToggleAutoAdvance();
                if (action != "finish") session.CancelRender();
                if (!WaitFor(() => !player.CacheInfo.Rendering) || File.Exists(wav) != (action == "finish"))
                    return false;
                session.Poll();
                session.ToggleAutoAdvance();
                session.Poll();
                if (player.IsPlaying || session.HasPendingPlayback || session.CurrentFile != files[0] || player.CurrentTime != end)
                    return false;
                if (action == "finish")
                {
                    // A fresh start and end should still advance normally.
                    session.TogglePlay();
                    session.Seek(2);
                    if (!WaitFor(() => !player.IsPlaying)) return false;
                    session.Poll();
                    if (session.CurrentFile != files[1] || !player.IsPlaying) return false;
                }
            }
            return true;
        }, "no delayed start on re-enabling, whether the old WAV finished or was cancelled");

        r.Check("a first Play delayed by a WAV records the choice only when playback starts", () =>
        {
            var (shortRoot, files) = Fixtures.ShortTuneCollection(env.Scratch, "delayed-before", ["A.sid", "B.sid"], 2, "0:06");
            var (longRoot, _) = Fixtures.ShortTuneCollection(env.Scratch, "delayed-after", ["A.sid", "B.sid"], 2, "0:12");
            string external = Path.Combine(env.Scratch, "delayed.sid");
            File.Copy(files[0], external);
            var oldEnd = TimeSpan.FromSeconds(6);
            PlayerSession NewSession()
            {
                // Keep the persisted baseline, as at application startup.
                // Saving a new collection must merge with the other player's selection.
                var config = AppConfigStore.Load().Config;
                config.Volume = 0;
                config.AutoAdvance = false;
                config.HvscRootFolder = shortRoot;
                return new PlayerSession(new SidPlayer(env.Roms), config, env.Roms);
            }
            foreach (string action in new[] { "finish", "cancel", "pause", "stop", "settings", "subtune" })
            {
                using var session = NewSession();
                var player = session.Player;
                bool Fail(string step, string? message = null)
                {
                    var cache = player.CacheInfo;
                    Console.WriteLine($"          delayed Play [{action}] {step}: {message} " +
                        $"disk={AppConfigStore.Load().Config.LastSidFile}, recent={session.Library.Recent.FirstOrDefault()?.Path}, " +
                        $"playing={player.IsPlaying}, requested={session.PlaybackRequested}, position={player.CurrentTime}, " +
                        $"rendered={cache.Rendered}/{cache.Total}, rendering={cache.Rendering}, result={cache.LastResult}");
                    return false;
                }
                void ChooseOther()
                {
                    using var other = NewSession();
                    other.Reopen(files[1], 1);
                    other.TogglePlay();
                    other.Stop();
                }
                bool Chosen(string path) => AppConfigStore.Load().Config.LastSidFile == path
                    && session.Library.Recent.FirstOrDefault()?.Path == path;
                session.Reopen(external, 1);
                if (!WaitFor(() => player.CacheInfo.Complete) || player.CacheInfo.Total != oldEnd)
                    return Fail("initial 6 s render");
                ChooseOther();
                if (!Chosen(files[1])) return Fail("second session selects B");
                session.Seek(oldEnd);
                session.ToggleVoice(session.Voices.Voices.First());
                player.StartCacheRender(oldEnd, Path.Combine(env.Scratch, $"delayed-{action}.wav"));
                string changed = session.SetHvscRoot(longRoot);
                if (!Chosen(files[1])) return Fail("collection change lost B", changed);
                string firstPlay = session.TogglePlay();
                if (!firstPlay.Contains("Waiting", StringComparison.Ordinal)) return Fail("first Play did not wait", firstPlay);
                if (!Chosen(files[1])) return Fail("waiting Play replaced B", firstPlay);
                if (action == "pause") session.Pause();
                if (action == "stop") session.Stop();
                if (action == "settings")
                    session.ApplySettings(player.Settings with { DefaultSidModel = 1 - player.Settings.DefaultSidModel, ForceSidModel = true });
                else if (action == "subtune")
                    session.StepSubtune(1);
                else if (action != "finish")
                    session.CancelRender();
                session.Poll();
                if (action is "pause" or "stop")
                {
                    if (player.IsPlaying) return Fail("withdrawn Play started");
                    if (!Chosen(files[1])) return Fail("withdrawn Play replaced B");
                    continue;
                }
                if (action is "settings" or "subtune")
                {
                    int expected = action == "subtune" ? 2 : 1;
                    if (!player.IsPlaying || player.CurrentInfo.CurrentSong != expected
                        || AppConfigStore.Load().Config.LastSubtune != expected)
                        return Fail("deferred restart lost the subtune");
                }
                else if (!WaitFor(() => { session.Poll(); return player.CurrentTime > oldEnd; }))
                    return Fail("no playback beyond 6 s");
                if (!Chosen(external)) return Fail("deferred start did not select external SID");
                session.Pause();
                ChooseOther();
                if (!Chosen(files[1])) return Fail("second session reselects B");
                string resumed = session.TogglePlay();
                if (!player.IsPlaying) return Fail("resume failed", resumed);
                if (!Chosen(files[1])) return Fail("resume replaced B", resumed);
            }
            return true;
        }, "record the first actual start after finish or X, respect a cancelled play request and a later choice on resume");

        r.Check("a new HVSC length updates both mixes, but a WAV already started keeps its length", () =>
        {
            var (shortRoot, files) = Fixtures.ShortTuneCollection(env.Scratch, "short-root", ["A.sid"], 1, "0:02");
            var (longRoot, _) = Fixtures.ShortTuneCollection(env.Scratch, "long-root", ["A.sid"], 1, "0:12");
            string external = Path.Combine(env.Scratch, "outside.sid");
            File.Copy(files[0], external);
            using var session = new PlayerSession(new SidPlayer(env.Roms),
                new AppConfiguration { AutoAdvance = false, HvscRootFolder = shortRoot }, env.Roms);
            session.Reopen(external, 1);
            var player = session.Player;
            if (!WaitFor(() => player.CacheInfo.Complete) || player.CacheInfo.Total != TimeSpan.FromSeconds(2))
                return false;
            session.Seek(TimeSpan.FromSeconds(1));
            session.ToggleCompare();
            if (!WaitFor(() => { session.Poll(); return player.CompareInfo.HeardOther; }))
                return false;
            session.SetHvscRoot(longRoot);
            bool kept = player.CompareInfo.HeardOther && player.CurrentTime == TimeSpan.FromSeconds(1);
            string message = session.Seek(TimeSpan.FromSeconds(7));
            if (player.CompareInfo.Rendered < TimeSpan.FromSeconds(8) && !message.Contains("still rendering", StringComparison.Ordinal))
                return false;
            if (!kept || player.CurrentTime != TimeSpan.FromSeconds(8)
                || !WaitFor(() => player.CacheInfo.Complete && player.CompareInfo.Complete)
                || player.CompareInfo.Rendered != TimeSpan.FromSeconds(12))
                return false;
            session.EndCompare();
            if (player.CurrentTime != TimeSpan.FromSeconds(8))
                return false;
            string wav = Path.Combine(env.Scratch, "before-resize.wav");
            player.StartCacheRender(TimeSpan.FromSeconds(6), wav);
            session.SetHvscRoot(shortRoot);
            if (!WaitFor(() => { session.Poll(); return player.CacheInfo.Total == TimeSpan.FromSeconds(2) && player.CacheInfo.Complete; }))
                return false;
            return player.CacheInfo.PlayingFromCache && player.CurrentTime == TimeSpan.FromSeconds(2)
                && File.Exists(wav) && new FileInfo(wav).Length == 44 + 6 * 48_000 * 4;
        }, "external tune from 2 to 12 seconds on A and B, then clamp to 2 only after exporting all 6 seconds");

        r.Check("clearing the active collection leaves shuffle HVSC in folder order", () =>
        {
            var (root, files) = Fixtures.ShortTuneCollection(env.Scratch, "shuffle-removed", ["A.sid", "B.sid"], 1, "0:01");
            using var session = new PlayerSession(new SidPlayer(env.Roms),
                new AppConfiguration { HvscRootFolder = root }, env.Roms);
            session.Reopen(files[0], 1);
            session.SetPlayOrder(PlayOrders.ShuffleHvsc);
            if (session.Config.PlayOrder != PlayOrders.ShuffleHvsc)
                return false;
            string message = session.SetHvscRoot("");
            return message.Contains("folder order", StringComparison.Ordinal)
                && session.Config.PlayOrder == PlayOrders.Folder && AppConfigStore.Load().Config.PlayOrder == PlayOrders.Folder;
        }, "the player explains the fallback and saves it when the root is cleared");

        r.Check("a manual switch to live supersedes a pending B even after the next play", () =>
        {
            using var session = Open();
            var player = session.Player;
            if (!WaitFor(() => player.CacheInfo.Rendered.TotalSeconds > 4))
                return false;
            session.Seek(TimeSpan.FromSeconds(4));
            session.ToggleCompare();
            session.ToggleCacheSource();
            bool Live() => !session.IsComparePending && !session.IsReturnPending && !player.CacheInfo.PlayingFromCache
                && player.CompareInfo is { Active: true, HeardOther: false };
            if (!Live() || !WaitFor(() => player.CompareInfo.Rendered.TotalSeconds > 4))
                return false;
            session.Poll();
            if (!Live() || player.IsPlaying)
                return false;
            session.TogglePlay();
            session.Poll();
            if (!Live() || !player.IsPlaying)
                return false;
            session.ToggleCompare();
            return WaitFor(() => { session.Poll(); return player.CompareInfo.HeardOther; });
        }, "M stays live, E can still select B afterwards");

        r.Check("M cancels an outstanding return, end or draft replacement without discarding B", () =>
        {
            using var session = Open();
            var player = session.Player;
            session.ToggleCompare();
            if (!WaitFor(() => { session.Poll(); return player.CompareInfo.HeardOther && player.CompareInfo.Rendered.TotalSeconds > 5; }))
                return false;
            var original = session.Compared;
            foreach (Func<string> request in new Func<string>[]
                { session.ToggleCompare, session.EndCompare, () => session.CompareWith(player.Settings with { Filter6581Curve = 0.9 }) })
            {
                if (!player.CompareInfo.HeardOther && !player.SelectCompared(true))
                    return false;
                player.SeekCache(TimeSpan.FromSeconds(4));
                // Force a new, cancellable A even on the second and third pass.
                player.StartCacheRender(TimeSpan.FromMinutes(2), null);
                string cancelled = session.CancelCacheRender();
                if (!cancelled.Contains("Switch to A", StringComparison.Ordinal))
                    return false;
                request();
                session.ToggleCacheSource();
                if (session.IsReturnPending || session.IsComparePending || !WaitFor(() => player.CacheInfo.Rendered.TotalSeconds > 4.5))
                    return false;
                session.Poll();
                if (player.IsPlaying || player.CacheInfo.PlayingFromCache || session.Compared != original)
                    return false;
            }
            return true;
        }, "live remains paused when A catches up, the previous B stays available and the cancellation hint names A");

        r.Check("cancelling A's render withdraws a queued return, end or draft replacement", () =>
        {
            var (root, files) = Fixtures.ShortTuneCollection(env.Scratch, "cancel-return", ["A.sid"], 1, "0:10");
            using var session = new PlayerSession(new SidPlayer(env.Roms),
                new AppConfiguration { Volume = 0, AutoAdvance = false, HvscRootFolder = root }, env.Roms);
            var p = session.Player;
            session.Reopen(files[0], 1);
            session.ToggleCompare();
            session.CancelCacheRender();
            if (!WaitFor(() => { session.Poll(); return p.CompareInfo is { HeardOther: true, Complete: true }; }))
                return false;
            var original = session.Compared;
            var position = TimeSpan.FromSeconds(8);
            session.Seek(position);
            foreach (Func<string> request in new Func<string>[]
                { session.ToggleCompare, session.EndCompare, () => session.CompareWith(p.Settings with { Filter6581Curve = 0.9 }) })
            {
                request();
                if (!session.IsReturnPending || !session.CancelCacheRender().Contains("B stays selected"))
                    return false;
                if (session.IsReturnPending || session.Poll() is not null || session.Compared != original
                    || !p.CompareInfo.HeardOther || p.IsPlaying || p.CurrentTime != position)
                    return false;
            }
            // Cancelling too late must leave an already rendered A available.
            session.EndCompare();
            if (!WaitFor(() => p.CacheInfo.Complete && !p.CacheInfo.Rendering))
                return false;
            session.CancelCacheRender();
            session.Poll();
            return session.Compared is null && !p.CompareInfo.HeardOther && !p.IsPlaying && p.CurrentTime == position;
        });

        r.Check("the direct API refuses to replace an audible B without losing the paused position", () =>
        {
            using var session = Open();
            var player = session.Player;
            player.StartCompare(player.Settings with { FilterEnabled = false }, TimeSpan.FromSeconds(2));
            if (!WaitFor(() => player.CompareInfo.Complete) || !player.SelectCompared(true))
                return false;
            var position = TimeSpan.FromSeconds(1);
            player.SeekCache(position);
            try
            {
                player.StartCompare(player.Settings with { FilterEnabled = true }, TimeSpan.FromSeconds(3));
                return false;
            }
            catch (InvalidOperationException ex) when (ex.Message.Contains("Select A", StringComparison.Ordinal))
            {
                return player.CompareInfo is { HeardOther: true, Complete: true } && player.CurrentTime == position
                    && player.CacheInfo.PlayingFromCache && !player.IsPlaying;
            }
        }, "an explicit error leaves the current B ready at exactly 1 s");

        r.Check("Stop cancels a queued B handover and returns to A regardless of render timing", () =>
        {
            using var session = Open();
            var player = session.Player;
            if (!WaitFor(() => player.CacheInfo.Rendered > TimeSpan.FromSeconds(4)))
                return false;
            session.Seek(TimeSpan.FromSeconds(4));
            session.ToggleCompare();
            session.Stop();
            bool StoppedOnA() => !session.IsComparePending && !session.IsReturnPending && !player.IsPlaying
                && player.CurrentTime == TimeSpan.Zero && !player.CacheInfo.PlayingFromCache && !player.CompareInfo.HeardOther;
            if (!StoppedOnA() || !WaitFor(() => player.CompareInfo.Rendered > TimeSpan.FromSeconds(1))
                || session.Poll() is not null || !StoppedOnA())
                return false;
            session.ToggleCompare();
            if (!WaitFor(() => { session.Poll(); return player.CompareInfo.HeardOther; }))
                return false;
            session.Stop();
            if (session.Poll() is not null || !StoppedOnA())
                return false;
            session.TogglePlay();
            if (!WaitFor(() => player.CurrentTime > TimeSpan.Zero))
                return false;
            session.Poll();
            return player.IsPlaying && !player.CompareInfo.HeardOther && !session.IsComparePending;
        }, "a late B cannot switch the source after Stop, and a new explicit comparison still works");

        r.Check("Stop discards a replacement draft that was waiting for A", () =>
        {
            using var session = Open();
            var player = session.Player;
            session.ToggleCompare();
            session.CancelCacheRender();
            if (!WaitFor(() => { session.Poll(); return player.CompareInfo.HeardOther && player.CompareInfo.Rendered > TimeSpan.FromSeconds(4); }))
                return false;
            session.Seek(TimeSpan.FromSeconds(4));
            session.CompareWith(player.Settings with { Filter6581Curve = 0.9 });
            var before = session.Compared;
            session.Stop();
            if (!WaitFor(() => player.CacheInfo.Rendered > TimeSpan.FromSeconds(4)))
                return false;
            session.Poll();
            return !session.IsComparePending && !session.IsReturnPending && session.Compared == before
                && !player.IsPlaying && !player.CacheInfo.PlayingFromCache && !player.CompareInfo.HeardOther;
        }, "the next poll on A never starts an old draft");

        r.Check("fine profile differences are audible comparison choices, even between display steps", () =>
        {
            using var session = Open();
            var current = session.Player.Settings;
            var draft = current with { Filter6581Curve = 0.501 };
            string difference = ConfigOptions.Difference(current, draft);
            string exact = draft.Filter6581Curve.ToString("R", System.Globalization.CultureInfo.CurrentCulture);
            session.CompareWith(draft);
            return session.Compared?.Filter6581Curve == 0.501 && difference.Contains(exact, StringComparison.Ordinal)
                && ConfigOptions.Difference(current, current with { }).Length == 0
                && ConfigOptions.Difference(draft, current).Length > 0;
        }, "0.500 and 0.501 compare in both directions, identical settings do not");

        r.Check("the comparison reuses its description until the settings change", () =>
        {
            using var session = Open();
            session.ToggleCompare();
            bool HearingB() => WaitFor(() => { session.Poll(); return session.Player.CompareInfo.HeardOther; });
            if (!HearingB() || session.CompareNote is not string initial)
                return false;
            long before = GC.GetAllocatedBytesForCurrentThread();
            for (int i = 0; i < 100; i++)
                if (!ReferenceEquals(initial, session.CompareNote))
                    return false;
            long allocated = GC.GetAllocatedBytesForCurrentThread() - before;
            var other = session.Player.Settings;
            other.FilterEnabled = !other.FilterEnabled;
            string started = session.CompareWith(other);
            // Until A catches up, the previous B can still be heard. Wait
            // for the replacement draft as well as the actual handover.
            bool replaced = WaitFor(() =>
            {
                session.Poll();
                return session.Compared?.FilterEnabled == other.FilterEnabled && session.Player.CompareInfo.HeardOther;
            });
            Console.WriteLine($"          {allocated} bytes, {initial} / {started} / {session.CompareNote}");
            return allocated < 32_000 && replaced && session.CompareNote is string changed && changed != initial;
        }, "100 status polls under 32 KB, a fresh label for the new B");

        r.Check("the B end message only offers an immediate return to A within the shared prefix", () =>
        {
            string path = Path.Combine(env.Scratch, "compare-unequal-end.sid");
            byte[] sid = Fixtures.JamPsid();
            sid[0x7c + 8] = 95;
            File.WriteAllBytes(path, sid);
            foreach (int model in new[] { 1, 0 })
            {
                using var session = new PlayerSession(new SidPlayer(env.Roms),
                    new AppConfiguration { AutoAdvance = false, Volume = 0, HvscRootFolder = null }, env.Roms);
                var player = session.Player;
                player.ApplySettings(player.Settings with { DefaultC64Model = model, ForceC64Model = true, PowerOnDelay = 1000 });
                session.Reopen(path, 1);
                if (!WaitFor(() => !player.CacheInfo.Rendering))
                    return false;
                session.CompareWith(player.Settings with { DefaultC64Model = 1 - model, ForceC64Model = true });
                if (!WaitFor(() => !player.CompareInfo.Rendering && !player.CacheInfo.Rendering)
                    || player.CacheInfo.LastResult >= 0 || player.CompareInfo.LastResult >= 0)
                    return false;
                if (session.IsComparePending)
                {
                    try { session.Poll(); }
                    catch (InvalidOperationException ex) when (ex.Message.Contains("could not be rendered", StringComparison.Ordinal)) { }
                }
                if (!player.CompareInfo.HeardOther) session.ToggleCompare();
                var end = player.CompareInfo.Rendered;
                if (!player.CompareInfo.HeardOther || player.CacheInfo.Rendered == end)
                    return false;
                bool withinA = player.CacheInfo.Rendered > end;
                session.Seek(end - TimeSpan.FromMilliseconds(170));
                session.TogglePlay();
                if (!WaitFor(() => !player.IsPlaying) || player.CurrentTime != end)
                    return false;
                if (session.Poll()?.Contains(withinA ? "X returns to A" : "Seek back", StringComparison.Ordinal) != true)
                    return false;
                session.CancelRender();
                if (player.CompareInfo.Active == withinA)
                    return false;
            }
            return true;
        }, "use PAL and NTSC in both orders, checking the actual effect of X as well as the prompt");

        r.Check("returning from a complete B never restarts a failed A", () =>
        {
            // This JAM occurs at 1.57 s on NTSC and 1.88 s on PAL.
            var (root, files) = Fixtures.ShortTuneCollection(env.Scratch, "compare-one-failure", ["A.sid"], 1, "0:01.700", _ =>
            {
                byte[] sid = Fixtures.JamPsid();
                sid[0x7c + 8] = 95;
                return sid;
            });
            using var session = new PlayerSession(new SidPlayer(env.Roms),
                new AppConfiguration { AutoAdvance = false, Volume = 0, HvscRootFolder = root }, env.Roms);
            var player = session.Player;
            player.ApplySettings(player.Settings with { DefaultC64Model = 1, ForceC64Model = true, PowerOnDelay = 1000 });
            session.Reopen(files[0], 1);
            if (!WaitFor(() => !player.CacheInfo.Rendering) || player.CacheInfo.LastResult >= 0)
                return false;
            long generation = session.RenderGeneration;
            session.CompareWith(player.Settings with { DefaultC64Model = 0 });
            if (!WaitFor(() => !player.CompareInfo.Rendering) || !player.CompareInfo.Complete)
                return false;
            session.Poll();
            var end = player.CompareInfo.Rendered;
            if (!player.CompareInfo.HeardOther || player.CacheInfo.Rendered >= end)
                return false;
            session.Seek(end - TimeSpan.FromMilliseconds(170));
            session.TogglePlay();
            if (!WaitFor(() => !player.IsPlaying) || player.CurrentTime != end
                || session.Poll()?.Contains("Seek back", StringComparison.Ordinal) != true)
                return false;
            for (int attempt = 0; attempt < 3; attempt++)
            {
                string message = attempt == 1 ? session.ToggleCompare() : session.CancelRender();
                if (!message.Contains("Seek back", StringComparison.Ordinal) || session.IsReturnPending
                    || !player.CompareInfo.HeardOther || session.RenderGeneration != generation)
                    return false;
            }
            session.Seek(-1);
            session.CancelRender();
            return !player.CompareInfo.Active && player.CurrentTime == TimeSpan.Zero
                && player.CacheInfo.PlayingFromCache && session.RenderGeneration == generation;
        }, "reject X and E beyond A's prefix, then exit immediately inside it without recalculating A");

        r.Check("X exits B at the shared end of two failed renders without another render", () =>
        {
            string path = Path.Combine(env.Scratch, "compare-failed-end.sid");
            byte[] sid = Fixtures.JamPsid();
            sid[0x7c + 8] = 9;
            File.WriteAllBytes(path, sid);
            using var session = new PlayerSession(new SidPlayer(env.Roms),
                new AppConfiguration { AutoAdvance = false, Volume = 0, HvscRootFolder = null }, env.Roms);
            session.Reopen(path, 1);
            var player = session.Player;
            session.ToggleCompare();
            if (!WaitFor(() => !player.CompareInfo.Rendering && !player.CacheInfo.Rendering)
                || player.CacheInfo.LastResult >= 0 || player.CompareInfo.LastResult >= 0)
                return false;
            if (session.IsComparePending)
            {
                try { session.Poll(); }
                catch (InvalidOperationException ex) when (ex.Message.Contains("could not be rendered", StringComparison.Ordinal)) { }
            }
            if (!player.CompareInfo.HeardOther)
                session.ToggleCompare();
            var end = player.CompareInfo.Rendered;
            session.Seek(1);
            if (!player.CompareInfo.HeardOther || end <= TimeSpan.Zero || player.CurrentTime != end
                || player.CacheInfo.Rendered != end)
                return false;
            long generation = session.RenderGeneration;
            session.CancelRender();
            return !player.CompareInfo.Active && !session.IsReturnPending && !player.IsPlaying
                && player.CacheInfo.PlayingFromCache && player.CurrentTime == end
                && session.RenderGeneration == generation;
        }, "the exact shared prefix remains selected at its end on A, with no pending handover");

        r.Check("a cancelled voice change at the last sample announces a restart", () =>
        {
            var (root, files) = Fixtures.ShortTuneCollection(env.Scratch, "mute-end", ["A.sid"], 1, "0:04");
            using var session = new PlayerSession(new SidPlayer(env.Roms),
                new AppConfiguration { AutoAdvance = false, Volume = 0, HvscRootFolder = root }, env.Roms);
            session.Reopen(files[0], 1);
            var player = session.Player;
            var end = TimeSpan.FromSeconds(4);
            if (!WaitFor(() => player.CacheInfo.Complete))
                return false;
            session.Seek(1);
            session.ToggleVoice(session.Voices.Voices.First());
            string message = session.CancelRender();
            return !player.IsPlaying && player.CurrentTime == end
                && message.Contains("from the start", StringComparison.Ordinal);
        }, "Space restarts the mix at the final position, while an interior cancellation still resumes in place");

        r.Check("a comparison can switch, replace B and exit at the shared end of both mixes", () =>
        {
            var (root, files) = Fixtures.ShortTuneCollection(env.Scratch, "compare-end", ["End.sid"], 1, "0:02");
            using var session = new PlayerSession(new SidPlayer(env.Roms),
                new AppConfiguration { AutoAdvance = false, HvscRootFolder = null, Volume = 0 }, env.Roms);
            session.SetHvscRoot(root);
            session.Reopen(files[0], 1);
            var player = session.Player;
            var end = TimeSpan.FromSeconds(2);
            bool AtEnd(bool b) => !player.IsPlaying && player.CurrentTime == end
                && player.CacheInfo.PlayingFromCache && player.CompareInfo.HeardOther == b;
            bool Ready() => WaitFor(() =>
            {
                session.Poll();
                return player.CacheInfo.Complete && player.CompareInfo is { Complete: true, HeardOther: true };
            });

            session.ToggleCompare();
            if (!Ready())
                return false;
            session.Seek(1);
            if (!AtEnd(true))
                return false;
            session.ToggleCompare();
            if (!AtEnd(false))
                return false;
            session.ToggleCompare();
            if (!AtEnd(true))
                return false;
            session.CompareWith(player.Settings with { Filter6581Curve = 0.9 });
            if (!Ready() || session.Compared?.Filter6581Curve != 0.9 || !AtEnd(true))
                return false;
            session.CancelRender();
            if (player.CompareInfo.Active || !AtEnd(false))
                return false;

            session.ToggleCompare();
            if (!Ready() || !AtEnd(true))
                return false;
            session.Seek(TimeSpan.FromMilliseconds(-200));
            session.TogglePlay();
            if (!WaitFor(() => !player.IsPlaying))
                return false;
            session.Poll();
            if (!AtEnd(true))
                return false;
            session.CancelRender();
            if (player.CompareInfo.Active || !AtEnd(false))
                return false;
            session.TogglePlay();
            return player.IsPlaying && player.CurrentTime < end && player.CacheInfo.PlayingFromCache
                && !player.CompareInfo.Active;
        }, "E and a new draft preserve the paused cursor, X selects A after seeking or natural completion, Space replays A");

        r.Check("the end of a cancelled PCM prefix reports the restart that Space will perform", () =>
        {
            foreach (bool seekFirst in new[] { false, true })
            {
                using var session = Open();
                var player = session.Player;
                player.SetVolume(0);
                if (!WaitFor(() => player.CacheInfo.Rendered >= TimeSpan.FromSeconds(2)))
                    return false;
                if (seekFirst)
                    session.Seek(TimeSpan.FromMilliseconds(300));
                session.CancelCacheRender();
                var cache = player.CacheInfo;
                if (cache.Rendering || cache.Complete || cache.LastResult != 1)
                    return false;
                session.Seek(cache.Rendered - player.CurrentTime - TimeSpan.FromMilliseconds(200));
                session.TogglePlay();
                if (!WaitFor(() => !player.IsPlaying) || player.CurrentTime != cache.Rendered)
                    return false;
                string? notice = session.Poll();
                if (notice is null || !notice.Contains("Space replays", StringComparison.Ordinal)
                    || !notice.Contains("render again", StringComparison.Ordinal))
                    return false;
                string second = Path.Combine(env.Scratch, "other-selection.sid");
                File.WriteAllBytes(second, Fixtures.SilentPsid());
                using (var other = new PlayerSession(new SidPlayer(env.Roms),
                    new AppConfiguration { AutoAdvance = false, Volume = 0, HvscRootFolder = null }, env.Roms))
                {
                    other.Reopen(second, 1);
                    other.TogglePlay();
                    other.Stop();
                }
                if (AppConfigStore.Load().Config.LastSidFile != second)
                    return false;
                session.TogglePlay();
                if (!player.IsPlaying || player.CurrentTime >= cache.Rendered || player.CacheInfo.Rendering
                    || AppConfigStore.Load().Config.LastSidFile != session.CurrentFile
                    || session.Library.Recent.FirstOrDefault()?.Path != session.CurrentFile)
                    return false;
            }
            return true;
        }, "cancel before or after entering PCM, hear the available part again and offer a way to resume rendering");

        r.Check("returning from B after cancelling A waits for the current position", () =>
        {
            using var session = Open();
            var player = session.Player;
            session.ToggleCompare();
            session.CancelCacheRender();
            if (!WaitFor(() => { session.Poll(); return player.CompareInfo.HeardOther && player.CompareInfo.Rendered > TimeSpan.FromSeconds(4); }))
                return false;
            session.Seek(TimeSpan.FromSeconds(4));
            session.EndCompare();
            return WaitFor(() => { session.Poll(); return !player.CompareInfo.Active; })
                && !player.IsPlaying && player.CacheInfo.PlayingFromCache && player.CurrentTime == TimeSpan.FromSeconds(4);
        }, "end comparison on A at 4 s without falling back to the live cursor");

        r.Check("a new draft while listening to B waits for the cancelled A at the same position", () =>
        {
            using var session = Open();
            var player = session.Player;
            session.ToggleCompare();
            session.CancelCacheRender();
            if (!WaitFor(() => { session.Poll(); return player.CompareInfo.HeardOther && player.CompareInfo.Rendered > TimeSpan.FromSeconds(3); }))
                return false;
            session.Seek(TimeSpan.FromSeconds(3));
            var draft = player.Settings with { Filter6581Curve = 0.9 };
            session.CompareWith(draft);
            return player.CurrentTime == TimeSpan.FromSeconds(3)
                && WaitFor(() => { session.Poll(); return session.Compared?.Filter6581Curve == 0.9 && player.CompareInfo.HeardOther; })
                && player.CurrentTime == TimeSpan.FromSeconds(3);
        }, "the replacement B starts at 3 s, without falling back to live first");
    }
}
