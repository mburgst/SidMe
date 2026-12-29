using SidMe.App;
using SidMe.Checks.Harness;
using SidMe.Config;
using SidMe.Model;
using SidMe.Tui;

namespace SidMe.Checks.Sections;

/// <summary>Transitions between pending operations and a new song, source or collection.</summary>
internal static class SessionTransitionChecks
{
    public static void Run(CheckRunner r, TestEnv env)
    {
        PlayerSession Open(string root, bool advance = false, string order = PlayOrders.Folder) =>
            new(new SidPlayer(env.Roms), new AppConfiguration { HvscRootFolder = root, AutoAdvance = advance, PlayOrder = order, Volume = 0 }, env.Roms)
            { Dice = new Random(13) };

        r.Check("a rejected manual file does not redirect PgUp out of the playlist", () =>
        {
            var (root, tunes) = Fixtures.ShortTuneCollection(env.Scratch, "manual-rejected", ["A.sid", "B.sid", "C.sid"], 1, "0:02");
            using var session = Open(root);
            session.PlayDropped([tunes[0], tunes[2]]);
            try { session.LoadTune(Path.Combine(root, "bad.sid")); return false; }
            catch (Exception ex) when (ex is IOException or InvalidOperationException or InvalidDataException) { }
            session.StepFile(-1);
            return session.CurrentFile == tunes[2] && session.Playlist.Count == 2;
        }, "A and C stay together and PgUp goes from A to C");

        r.Check("shuffle reaches history beyond a batch of broken tunes on PgDn and auto-advance", () =>
        {
            foreach (int failures in new[] { 19, 20, 21 })
            {
                string[] names = [.. Enumerable.Range(0, failures + 3).Select(i => $"T{i:00}.sid")];
                var (root, tunes) = Fixtures.ShortTuneCollection(env.Scratch, $"shuffle-batch-{failures}", names, 1, "0:01");
                foreach (string file in tunes.Skip(3))
                    File.WriteAllBytes(file, []);
                foreach (bool auto in new[] { false, true })
                {
                    using var session = Open(root, auto, PlayOrders.ShuffleHvsc);
                    foreach (string file in tunes.Take(3))
                        session.Reopen(file, 1);
                    if (auto)
                    {
                        if (!Fixtures.WaitWhileRendering(session.Player, TimeSpan.FromSeconds(30)).Complete)
                            return false;
                        session.Seek(TimeSpan.FromMilliseconds(975));
                        session.TogglePlay();
                        if (!SpinWait.SpinUntil(() => !session.Player.IsPlaying, TimeSpan.FromSeconds(5)))
                            return false;
                        session.Poll();
                    }
                    else
                        session.StepFile(1);
                    if (session.CurrentFile == tunes[2])
                        session.Poll();
                    if (session.CurrentFile != tunes[0])
                        return false;
                    session.StepFile(-1);
                    if (session.CurrentFile != tunes[2])
                        return false;
                }
            }
            return true;
        }, "19, 20 and 21 failures still lead to A, with C retained for PgUp");

        r.Check("a folder drop continues beyond twenty failures and can be superseded", () =>
        {
            var (root, tunes) = Fixtures.ShortTuneCollection(env.Scratch, "batch-drop", ["A.sid", "B.sid"], 1, "0:02");
            using var session = Open(root);
            session.PlayDropped(tunes);
            string folder = Directory.CreateDirectory(Path.Combine(root, "broken")).FullName;
            for (int i = 0; i < 21; i++)
                File.WriteAllBytes(Path.Combine(folder, $"{i:00}.sid"), []);
            string good = Path.Combine(folder, "Z.sid");
            File.WriteAllBytes(good, Fixtures.SilentPsid());
            session.PlayDropped([folder], out bool accepted);
            if (accepted || !session.Playlist.SequenceEqual(tunes))
                return false;
            session.CancelRender();
            session.Poll();
            if (session.CurrentFile != tunes[0])
                return false;
            session.PlayDropped([folder]);
            session.StepFile(1);
            session.Poll();
            if (session.CurrentFile != tunes[1])
                return false;
            session.PlayDropped([folder]);
            session.Poll();
            if (session.CurrentFile != good || session.Playlist.Count != 0)
                return false;
            session.PlayDropped(tunes);
            File.WriteAllBytes(good, []);
            session.PlayDropped([folder]);
            try { session.Poll(); return false; }
            catch (InvalidOperationException) { }
            return session.CurrentFile == tunes[0] && session.Playlist.SequenceEqual(tunes);
        }, "no premature rejection, a new command wins and an exhausted drop keeps the list");

        r.Check("uncommitted digits never select a song on the next file or subtune", () =>
        {
            var (root, tunes) = Fixtures.ShortTuneCollection(env.Scratch, "pending-digits", ["A.sid", "B.sid"], 12, "0:01");
            using var session = Open(root, advance: true);
            var app = new PlayerApp(session, null, null);
            void Digit(int n) => app.Dispatch(new ConsoleKeyInfo((char)('0' + n), ConsoleKey.D0 + n, false, false, false));
            session.Reopen(tunes[0], 1);
            Digit(2);
            session.StepFile(+1);
            app.ApplyTypedSubtuneForChecks();
            if (session.Player.CurrentInfo.CurrentSong != 1)
                return false;
            Digit(1);
            session.Reopen(tunes[0], 1);
            Digit(2);
            if (session.Player.CurrentInfo.CurrentSong != 1)
                return false;
            app.ApplyTypedSubtuneForChecks();
            if (session.Player.CurrentInfo.CurrentSong != 2 || !Fixtures.WaitWhileRendering(session.Player, TimeSpan.FromSeconds(30)).Complete)
                return false;
            session.Seek(TimeSpan.FromMilliseconds(975));
            session.TogglePlay();
            Digit(4);
            if (!SpinWait.SpinUntil(() => !session.Player.IsPlaying, TimeSpan.FromSeconds(5)))
                return false;
            session.Poll();
            app.ApplyTypedSubtuneForChecks();
            return session.Player.CurrentInfo.CurrentSong == 3;
        }, "an old digit cannot expire or combine with a new one after a transport change");

        r.Check("permanent startup protection never offers an ineffective retry in the terminal", () =>
        {
            using var session = new PlayerSession(new SidPlayer(env.Roms), new AppConfiguration(), env.Roms, configWritable: false);
            var app = new PlayerApp(session, null, null);
            session.AdjustVolume(-1);
            app.Dispatch(ConsoleKey.Q);
            if (app.Quitting || app.StatusMessage is not string text || text.Contains("retries") || !text.Contains("startup"))
                return false;
            app.Dispatch(ConsoleKey.R);
            if (app.Quitting || app.StatusMessage?.Contains("Still running") != true)
                return false;
            app.Dispatch(ConsoleKey.Q);
            app.Dispatch(ConsoleKey.Y);
            return app.Quitting;
        }, "startup protection survives R and only Y confirms quitting");

        r.Check("short PCM messages preserve milliseconds including the actual end", () =>
        {
            foreach (int ms in new[] { 1, 50, 99, 999, 1000 })
            {
                var t = TimeSpan.FromMilliseconds(ms);
                string cache = (AudioCacheInfo.Empty with { Enabled = true, Complete = true, PlayingFromCache = true, Total = t, Rendered = t, Position = t }).ToShortString();
                string value = ms < 1000 ? $"00:00.{ms:000}" : "00:01";
                if (!cache.Contains($"at {value}, rendered {value}/{value}"))
                    return false;
            }
            var (root, tunes) = Fixtures.ShortTuneCollection(env.Scratch, "tiny-cache", ["A.sid"], 1, "0:00.050");
            using var session = Open(root);
            session.Reopen(tunes[0], 1);
            if (!Fixtures.WaitWhileRendering(session.Player, TimeSpan.FromSeconds(30)).Complete ||
                !session.Seek(TimeSpan.FromMilliseconds(25)).Contains("00:00.025"))
                return false;
            session.TogglePlay();
            return SpinWait.SpinUntil(() => !session.Player.IsPlaying, TimeSpan.FromSeconds(5)) &&
                session.Poll()?.Contains("00:00.050") == true;
        }, "1–999 ms stay distinct, 1 s keeps the existing display and the 25 ms seek is reported");

        r.Check("returning to live immediately after the final PCM block is not a live failure", () =>
        {
            var (root, tunes) = Fixtures.ShortTuneCollection(env.Scratch, "late-live", ["Click.sid"], 1, "0:00.100");
            using var session = Open(root);
            session.Reopen(tunes[0], 1);
            if (!Fixtures.WaitWhileRendering(session.Player, TimeSpan.FromSeconds(30)).Complete)
                return false;
            session.Seek(TimeSpan.FromMilliseconds(50));
            session.TogglePlay();
            if (!SpinWait.SpinUntil(() => !session.Player.IsPlaying, TimeSpan.FromSeconds(5)))
                return false;
            session.ToggleCacheSource();
            return session.Poll() is null && !session.Player.IsPlaying && !session.Player.CacheInfo.PlayingFromCache;
        }, "M between the natural end and the next poll leaves live paused");

        r.Check("a longer catalogue entry survives the old PCM end during a WAV export", () =>
        {
            var (root, tunes) = Fixtures.ShortTuneCollection(env.Scratch, "short-export", ["One.sid"], 2, "0:04", _ => Fixtures.ThreeVoicePsid());
            var (longer, _) = Fixtures.ShortTuneCollection(env.Scratch, "long-export", ["One.sid"], 2, "0:06", _ => Fixtures.ThreeVoicePsid());
            string external = Path.Combine(env.Scratch, "external-export.sid");
            File.Copy(tunes[0], external);
            using var session = Open(root, advance: true);
            SidPlayer player = session.Player;
            TimeSpan timeout = TimeSpan.FromSeconds(60);
            foreach (bool pause in new[] { false, true })
            {
                session.SetHvscRoot(root);
                session.Reopen(external, 1);
                if (!Fixtures.WaitWhileRendering(player, timeout).Complete)
                    return false;
                session.Seek(TimeSpan.FromMilliseconds(3975));
                session.SetVoices(session.Voices with { Muted = 1 });
                string wav = Path.Combine(env.Scratch, $"resized-{pause}.wav");
                player.StartCacheRender(TimeSpan.FromSeconds(4), wav);
                session.SetHvscRoot(longer);
                if (session.CurrentSongLength != TimeSpan.FromSeconds(6) || player.CacheInfo.Total != TimeSpan.FromSeconds(4))
                    return false;
                session.TogglePlay();
                if (!SpinWait.SpinUntil(() => !player.IsPlaying, TimeSpan.FromSeconds(5)))
                    return false;
                if (pause)
                    session.TogglePlay();  // pause while the device is waiting at the old end
                else
                    session.Poll();        // a poll before the export finishes must not lose the request

                var watch = System.Diagnostics.Stopwatch.StartNew();
                while (player.CacheInfo.Total == TimeSpan.FromSeconds(4) && watch.Elapsed < timeout)
                {
                    session.Poll();
                    Thread.Sleep(10);
                }
                if (player.CacheInfo.Total != TimeSpan.FromSeconds(6) || !File.Exists(wav) ||
                    Fixtures.WavSamples(wav).Length != 4 * player.SampleRate * 2)
                    return false;
                if (pause)
                {
                    if (player.IsPlaying || player.CurrentTime != TimeSpan.FromSeconds(4))
                        return false;
                }
                else if (!SpinWait.SpinUntil(() => player.CurrentTime > TimeSpan.FromSeconds(4), timeout))
                    return false;
                session.Stop();
            }
            return true;
        }, "the WAV keeps four seconds, the cache grows to six and a pause at the boundary wins");

        r.Check("an address suppressed by the header leaves playback intact and applies on the next tune", () =>
        {
            var (root, tunes) = Fixtures.ShortTuneCollection(env.Scratch, "deferred-chip", ["Dual.sid", "Single.sid"], 1, "0:02", i =>
            {
                byte[] data = Fixtures.SilentPsid(1);
                if (i == 0) { data[5] = 3; data[0x7a] = 0x42; }
                return data;
            });
            using var session = Open(root);
            session.Reopen(tunes[0], 1);
            if (!Fixtures.WaitWhileRendering(session.Player, TimeSpan.FromSeconds(30)).Complete)
                return false;
            session.Seek(TimeSpan.FromMilliseconds(250));
            long generation = session.RenderGeneration;
            var suppressed = session.PlaybackSettings with { ThirdSidAddress = 0xd420 };
            if (!session.CompareWith(suppressed).Contains("Nothing to compare") || session.Compared is not null)
                return false;
            session.ApplySettings(suppressed);
            if (session.Player.CurrentTime.TotalMilliseconds != 250 || session.RenderGeneration != generation ||
                session.Player.CurrentInfo.InstalledSids != 2 || session.PlaybackSettings.ThirdSidAddress != 0xd420)
                return false;
            session.Reopen(tunes[1], 1);
            return session.Player.CurrentInfo.InstalledSids == 2 && session.Player.Settings.ThirdSidAddress == 0xd420;
        }, "no rewind or render restart on the dual SID and a real second chip on the single SID");

        r.Check("cancelling the WAV during a pending resize preserves the requested transport", () =>
        {
            var (root, tunes) = Fixtures.ShortTuneCollection(env.Scratch, "cancel-short", ["A.sid"], 1, "0:04");
            var (longer, _) = Fixtures.ShortTuneCollection(env.Scratch, "cancel-long", ["A.sid"], 1, "0:06");
            string external = Path.Combine(env.Scratch, "cancel-external.sid");
            File.Copy(tunes[0], external);
            foreach (bool play in new[] { false, true })
            {
                using var session = Open(root);
                SidPlayer player = session.Player;
                session.Reopen(external, 1);
                if (!Fixtures.WaitWhileRendering(player, TimeSpan.FromSeconds(30)).Complete)
                    return false;
                session.Seek(TimeSpan.FromSeconds(3));
                if (play)
                    session.TogglePlay();
                session.SetVoices(session.Voices with { Muted = 1 });
                player.StartCacheRender(TimeSpan.FromSeconds(4), Path.Combine(env.Scratch, $"cancel-{play}.wav"));
                session.SetHvscRoot(longer);
                session.CancelCacheRender();
                session.Poll();
                if (player.IsPlaying != play || player.CacheInfo.Total != TimeSpan.FromSeconds(6)
                    || player.CurrentTime < TimeSpan.FromSeconds(3))
                    return false;
            }
            return true;
        }, "cancel drops the old export only, without pausing playback or starting a paused tune");

        r.Check("keeping B preserves later edits to inactive SIDLite options", () =>
        {
            var (root, tunes) = Fixtures.ShortTuneCollection(env.Scratch, "lite-keep", ["A.sid"], 1, "0:02");
            using var session = Open(root);
            session.Reopen(tunes[0], 1);
            session.ApplySettings(session.PlaybackSettings with { EmulationEngine = 1, Filter6581Curve = .25 });
            session.CompareWith(session.PlaybackSettings with { FilterEnabled = false });
            session.ApplySettings(session.PlaybackSettings with { Filter6581Curve = .90 });
            session.KeepCompared();
            return session.PlaybackSettings is { Filter6581Curve: .90, FilterEnabled: false } &&
                AppConfigStore.Load().Config.Playback.Filter6581Curve == .90;
        }, "B's filter setting and the newly saved ReSIDfp value both survive");
    }
}
