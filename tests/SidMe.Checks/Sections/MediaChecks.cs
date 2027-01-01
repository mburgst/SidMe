using SidMe.App;
using SidMe.Checks.Harness;
using SidMe.Config;
using SidMe.Interop;
using SidMe.Media;
using SidMe.Tui;

namespace SidMe.Checks.Sections;

/// <summary>Media keys: the system's controls, and what their commands do to a session.</summary>
internal static class MediaChecks
{
    private sealed class LastIndex : Random
    {
        public int Draws { get; private set; }
        public override int Next(int maxValue)
        {
            Draws++;
            return maxValue - 1;
        }
    }

    private sealed class FakeMedia(Action<MediaCommand> press) : ISystemMedia
    {
        public Action<MediaCommand> Press => press;
        public NowPlaying Now { get; private set; }
        public int Shown { get; private set; }
        public void Show(NowPlaying now) { Now = now; Shown++; }
        public void At(TimeSpan position) { }
        public void Dispose() { }
    }

    public static void Run(CheckRunner r, TestEnv env)
    {
        if (!r.Section("Media keys", Needs.Player))
            return;

        r.Check("media keys pause, play, step through the folder and show the tune", () =>
        {
            (_, string[] tunes) = Fixtures.ShortTuneCollection(env.Scratch, "media", ["A.sid", "B.sid"], songs: 1, length: "0:30");
            using var session = new PlayerSession(new SidPlayer(env.Roms), new AppConfiguration(), env.Roms);
            FakeMedia? fake = null;
            using var driver = new SessionDriver(session, new StatusLine());
            driver.UseMediaKeys(press => fake = new FakeMedia(press));
            driver.WatchPlayback();
            bool quiet = fake!.Shown == 0;

            session.LoadTune(tunes[0]);
            driver.WatchPlayback();
            NowPlaying first = fake.Now;
            fake.Press(MediaCommand.Play);          // plays already: nothing to do
            bool ignored = !driver.WatchPlayback() && session.Player.IsPlaying;
            fake.Press(MediaCommand.Pause);
            driver.WatchPlayback();
            bool paused = !session.Player.IsPlaying && !fake.Now.Playing;
            fake.Press(MediaCommand.Toggle);
            driver.WatchPlayback();
            bool playing = session.Player.IsPlaying && fake.Now.Playing;
            fake.Press(MediaCommand.Next);
            driver.WatchPlayback();
            bool next = session.CurrentFile == tunes[1] && fake.Now.Title == "B";
            Console.WriteLine($"          {first}; {(quiet, ignored, paused, playing, next)}");
            return quiet && ignored && paused && playing && next && first is { HasTune: true, Playing: true, Title: "A" } && first.Length == TimeSpan.FromSeconds(30);
        }, "Pause, Toggle and Next act on the loop's next pass, and the shown state follows");

        r.Check("media bursts use one batch per pass on the main screen and in terminal dialogs", () =>
        {
            var (root, tunes) = Fixtures.ShortTuneCollection(env.Scratch, "media-burst", ["A.sid", "B.sid"], 1, "0:05");
            string database = Path.Combine(root, "DOCUMENTS", "Songlengths.md5");
            File.AppendAllLines(database, Enumerable.Range(1, 150).Select(i => $"; /MUSICIANS/T/Gone{i}.sid\n{i:x32}=0:05"));
            foreach (bool dialog in new[] { false, true })
            {
                var dice = new LastIndex();
                using var session = new PlayerSession(new SidPlayer(env.Roms),
                    new AppConfiguration { HvscRootFolder = root, AutoAdvance = false, PlayOrder = PlayOrders.ShuffleHvsc, Volume = 0 },
                    env.Roms) { Dice = dice };
                session.Reopen(tunes[0], 1);
                session.Reopen(tunes[1], 1);
                using var driver = new SessionDriver(session, new StatusLine());
                var app = new PlayerApp(session, null, null);
                Action<MediaCommand>? send = null;
                ISystemMedia? Attach(Action<MediaCommand> press) { send = press; return null; }
                if (dialog)
                    app.UseMediaKeys(Attach);
                else
                    driver.UseMediaKeys(Attach);
                void Watch()
                {
                    if (dialog)
                        app.IdleForChecks();
                    else
                        driver.WatchPlayback();
                }
                void Burst()
                {
                    for (int i = 0; i < 7; i++)
                        send!(MediaCommand.Next);
                }
                Burst();
                Watch();
                if (!session.HasPendingFiles || dice.Draws != 20)
                    return false;
                Watch();
                if (dice.Draws != 40)
                    return false;
                send!(MediaCommand.Previous);
                Watch();
                if (session.CurrentFile != tunes[0] || session.HasPendingFiles || dice.Draws != 40)
                    return false;
                foreach (var command in new[] { MediaCommand.Pause, MediaCommand.Stop })
                {
                    Burst();
                    Watch();
                    int before = dice.Draws;
                    if (!session.HasPendingFiles)
                        return false;
                    Burst();
                    send!(command);
                    Watch();
                    Watch();
                    if (dice.Draws != before || session.HasPendingFiles || session.Player.IsPlaying)
                        return false;
                }
            }
            return true;
        }, "seven Next events cost 20 lookups, a reversal goes back and Pause or Stop clears later starts");

        r.Check("local transport actions supersede only older media events", () =>
        {
            var (root, tunes) = Fixtures.ShortTuneCollection(env.Scratch, "media-older", ["A.sid", "B.sid", "C.sid", "D.sid"], 1, "0:05");
            string[] drop = [.. Enumerable.Range(1, 20).Select(i => Path.Combine(root, $"gone{i}.sid")), tunes[2]];
            using var session = new PlayerSession(new SidPlayer(env.Roms),
                new AppConfiguration { HvscRootFolder = root, AutoAdvance = false, Volume = 0 }, env.Roms);
            var app = new PlayerApp(session, null, null);
            IDialogHost dialog = app;
            Action<MediaCommand>? send = null;
            app.UseMediaKeys(press => { send = press; return null; });
            foreach (ConsoleKey key in new[] { ConsoleKey.S, ConsoleKey.Spacebar, ConsoleKey.X })
            {
                session.LoadTune(tunes[0]);
                session.PlayDropped(drop);
                send!(MediaCommand.Next);
                if (!app.InputReady(() => true))
                    return false;
                app.Dispatch(key);
                app.InputReady(() => false);
                if (session.CurrentFile != tunes[0] || session.HasPendingFiles || session.Player.IsPlaying != (key == ConsoleKey.X))
                    return false;
                send(MediaCommand.Next);
                dialog.Idle();
                if (session.CurrentFile != tunes[1] || !session.Player.IsPlaying)
                    return false;
            }
            foreach (MediaCommand command in new[] { MediaCommand.Next, MediaCommand.Pause, MediaCommand.Stop })
            {
                send!(command);
                dialog.Run(() => session.PlayFromList([tunes[2], tunes[3]], tunes[2]));
                dialog.Idle();
                if (session.CurrentFile != tunes[2] || !session.Player.IsPlaying)
                    return false;
                send(MediaCommand.Next);
                dialog.Run(() => session.AdjustVolume(1));
                dialog.Idle();
                if (session.CurrentFile != tunes[3])
                    return false;
            }
            dialog.Run(() => { send!(MediaCommand.Next); return session.Stop(); });
            dialog.Idle();
            return session.CurrentFile == tunes[2] && session.Player.IsPlaying;
        }, "S, Space, X and a new list win over queued keys. Volume and callbacks during or after a command preserve Next");

        r.Check("changing order or refreshing the collection keeps pending media commands", () =>
        {
            var (root, tunes) = Fixtures.ShortTuneCollection(env.Scratch, "media-order", ["A.sid", "B.sid"], 1, "0:05");
            foreach (bool refresh in new[] { false, true })
            foreach (var command in new[] { MediaCommand.Stop, MediaCommand.Pause, MediaCommand.Next })
            {
                using var session = new PlayerSession(new SidPlayer(env.Roms),
                    new AppConfiguration { HvscRootFolder = root, AutoAdvance = false, Volume = 0 }, env.Roms);
                session.LoadTune(tunes[0]);
                var app = new PlayerApp(session, null, null);
                app.UseMediaKeys(press => { press(command); return null; });
                if (refresh)
                    ((IDialogHost)app).Run(() => session.SetHvscRoot(root));
                else
                    app.Dispatch(ConsoleKey.Z);
                app.InputReady(() => false);
                bool next = command == MediaCommand.Next;
                if (session.CurrentFile != tunes[next ? 1 : 0] || session.Player.IsPlaying != next ||
                    (command == MediaCommand.Stop && session.Player.CurrentTime != TimeSpan.Zero))
                    return false;
            }
            return true;
        }, "Stop, Pause and Next survive Z and a refresh of the current HVSC folder");

        r.Check("a media Pause after a live failure prevents an unannounced advance", () =>
        {
            var (root, tunes) = Fixtures.ShortTuneCollection(env.Scratch, "media-live-failure", ["A.sid", "B.sid"], 1, "0:10",
                i => i == 0 ? Fixtures.JamPsid() : null);
            using var session = new PlayerSession(new SidPlayer(env.Roms),
                new AppConfiguration { HvscRootFolder = root, AutoAdvance = true, Volume = 0 }, env.Roms);
            using var driver = new SessionDriver(session, new StatusLine());
            session.LoadTune(tunes[0]);
            if (!SpinWait.SpinUntil(() => !session.Player.IsPlaying, TimeSpan.FromSeconds(10)))
                return false;
            driver.UseMediaKeys(press => { press(MediaCommand.Pause); return null; });
            driver.WatchPlayback();
            driver.WatchPlayback();
            return driver.Status.Message?.Contains("Illegal instruction", StringComparison.Ordinal) == true &&
                session.CurrentFile == tunes[0] && !session.HasPendingFiles && !session.Player.IsPlaying;
        }, "A stays quiet and its playback error is retained when Pause arrives before Poll");

        r.Check("Play respects a pending shuffle across batch boundaries", () =>
        {
            var (root, tunes) = Fixtures.ShortTuneCollection(env.Scratch, "media-resume", ["A.sid", "B.sid"], 1, "0:05");
            string[] gaps = [.. Enumerable.Range(1, 40).Select(i => Path.Combine(root, $"gone{i}.sid"))];
            foreach (int missing in new[] { 19, 20, 21, 40 })
            foreach (bool split in new[] { false, true })
            {
                using var session = new PlayerSession(new SidPlayer(env.Roms),
                    new AppConfiguration { HvscRootFolder = root, AutoAdvance = false, Volume = 0, PlayOrder = PlayOrders.ShuffleFolder },
                    env.Roms) { Dice = new LastIndex() };
                session.PlayFromList([.. tunes, .. gaps.Take(missing)], tunes[0]);
                session.Stop();
                var app = new PlayerApp(session, null, null);
                Action<MediaCommand>? send = null;
                app.UseMediaKeys(press => { send = press; return null; });
                send!(MediaCommand.Next);
                if (split)
                    app.IdleForChecks();
                send(MediaCommand.Play);
                for (int i = 0; i < 4; i++)
                    app.IdleForChecks();
                if (session.HasPendingFiles || session.CurrentFile != tunes[1] || !session.Player.IsPlaying)
                    return false;
            }
            return true;
        }, "Next and Play together or apart reach B after 19, 20, 21 or 40 missing files, even in a dialog");

        r.Check("a relative media toggle acts on the stepped tune", () =>
        {
            var (root, tunes) = Fixtures.ShortTuneCollection(env.Scratch, "media-toggle", ["A.sid", "B.sid", "C.sid"], 1, "0:05");
            using var session = new PlayerSession(new SidPlayer(env.Roms),
                new AppConfiguration { HvscRootFolder = root, AutoAdvance = false, Volume = 0 }, env.Roms);
            using var driver = new SessionDriver(session, new StatusLine());
            FakeMedia? fake = null;
            driver.UseMediaKeys(press => fake = new FakeMedia(press));
            foreach (MediaCommand step in new[] { MediaCommand.Next, MediaCommand.Previous })
            foreach (bool split in new[] { false, true })
            {
                session.Reopen(tunes[0], 1);
                fake!.Press(step);
                if (split)
                    driver.WatchPlayback();
                fake.Press(MediaCommand.Toggle);
                driver.WatchPlayback();
                if (session.CurrentFile != tunes[step == MediaCommand.Next ? 1 : 2] || session.Player.IsPlaying)
                    return false;
            }
            session.Reopen(tunes[0], 1);
            fake!.Press(MediaCommand.Next);
            fake.Press(MediaCommand.Next);
            fake.Press(MediaCommand.Toggle);
            driver.WatchPlayback();
            if (session.CurrentFile != tunes[1] || !session.Player.IsPlaying)
                return false;
            driver.WatchPlayback();
            return session.CurrentFile == tunes[2] && !session.Player.IsPlaying;
        }, "Next or Previous then Toggle pause the new tune. Two steps then Toggle still take two passes");

        r.Check("queued successful media steps retain their order across passes", () =>
        {
            var (root, tunes) = Fixtures.ShortTuneCollection(env.Scratch, "media-repeat", ["A.sid", "B.sid", "C.sid"], 1, "0:05");
            using var session = new PlayerSession(new SidPlayer(env.Roms),
                new AppConfiguration { HvscRootFolder = root, AutoAdvance = false, Volume = 0 }, env.Roms);
            session.Reopen(tunes[0], 1);
            using var driver = new SessionDriver(session, new StatusLine());
            driver.UseMediaKeys(press =>
            {
                press(MediaCommand.Next);
                press(MediaCommand.Next);
                press(MediaCommand.Previous);
                press(MediaCommand.Next);
                return null;
            });
            driver.WatchPlayback();
            if (session.CurrentFile != tunes[1])
                return false;
            driver.WatchPlayback();
            if (session.CurrentFile != tunes[2])
                return false;
            driver.WatchPlayback();
            session.TogglePlay(); // the user pauses before the last queued Next
            driver.WatchPlayback();
            return session.CurrentFile == tunes[1] && !session.Player.IsPlaying;
        }, "B then C then B on three consecutive passes, with a manual pause cancelling the fourth step");

        r.Check("the system Stop command rewinds a paused tune", () =>
        {
            (string root, string[] tunes) = Fixtures.ShortTuneCollection(env.Scratch, "media-stop", ["Pause.sid"], 1, "0:02");
            using var session = new PlayerSession(new SidPlayer(env.Roms), new AppConfiguration { HvscRootFolder = root }, env.Roms);
            FakeMedia? fake = null;
            using var driver = new SessionDriver(session, new StatusLine());
            driver.UseMediaKeys(press => fake = new FakeMedia(press));
            session.Reopen(tunes[0], 1);
            if (!Fixtures.WaitWhileRendering(session.Player, TimeSpan.FromSeconds(30)).Complete)
                return false;
            session.Seek(TimeSpan.FromSeconds(1));
            fake!.Press(MediaCommand.Pause);
            if (driver.RunMedia(out _) is not null || session.Player.IsPlaying || session.Player.CurrentTime != TimeSpan.FromSeconds(1))
                return false;
            fake.Press(MediaCommand.Stop);
            string? stopped = driver.RunMedia(out Exception? error);
            fake.Press(MediaCommand.Stop);
            return stopped == "Stopped and reset to tune start." && error is null && driver.RunMedia(out _) is null
                && !session.Player.IsPlaying && !session.Player.CacheInfo.PlayingFromCache && session.Player.CurrentTime == TimeSpan.Zero;
        }, "Pause while paused is ignored, Stop returns to zero and a second Stop has no effect");

        r.Check("media Play continues a pending drop even on an empty player", () =>
        {
            var (root, tunes) = Fixtures.ShortTuneCollection(env.Scratch, "media-drop-play", ["A.sid", "B.sid"], 1, "0:05");
            string[] drop = [.. Enumerable.Range(1, 20).Select(i => Path.Combine(root, $"gone{i}.sid")), tunes[1]];
            using var session = new PlayerSession(new SidPlayer(env.Roms),
                new AppConfiguration { HvscRootFolder = root, AutoAdvance = false, Volume = 0 }, env.Roms);
            using var driver = new SessionDriver(session, new StatusLine());
            FakeMedia? fake = null;
            driver.UseMediaKeys(press => fake = new FakeMedia(press));
            foreach (bool empty in new[] { true, false })
            {
                if (!empty)
                    session.Reopen(tunes[0], 1);
                session.PlayDropped(drop);
                fake!.Press(MediaCommand.Play);
                if (driver.RunMedia(out Exception? error) is not null || error is not null || !session.HasPendingFiles)
                    return false;
                driver.WatchPlayback();
                if (session.CurrentFile != tunes[1] || !session.Player.IsPlaying)
                    return false;
            }
            return true;
        }, "Play causes neither a misleading loading prompt nor a restart of the previous tune");

        r.Check("media Pause, Toggle and Stop cancel a pending file even on a silent device", () =>
        {
            (string root, string[] tunes) = Fixtures.ShortTuneCollection(env.Scratch, "media-pending", ["A.sid", "B.sid"], 1, "0:01");
            string[] drop = [.. Enumerable.Range(1, 20).Select(i => Path.Combine(root, $"gone{i}.sid")), tunes[1]];
            foreach (MediaCommand command in new[] { MediaCommand.Pause, MediaCommand.Toggle, MediaCommand.Stop })
            foreach (string initial in new[] { "empty", "paused", "pcm" })
            {
                using var session = new PlayerSession(new SidPlayer(env.Roms), new AppConfiguration { HvscRootFolder = root, Volume = 0 }, env.Roms);
                FakeMedia? fake = null;
                using var driver = new SessionDriver(session, new StatusLine());
                driver.UseMediaKeys(press => fake = new FakeMedia(press));
                if (initial != "empty")
                    session.Reopen(tunes[0], 1);
                if (initial == "pcm")
                {
                    if (!Fixtures.WaitWhileRendering(session.Player, TimeSpan.FromSeconds(30)).Complete)
                        return false;
                    session.Seek(TimeSpan.FromMilliseconds(250));
                }
                session.PlayDropped(drop);
                if (!session.HasPendingFiles)
                    return false;
                fake!.Press(command);
                driver.WatchPlayback();
                driver.WatchPlayback();
                bool keepPosition = initial == "pcm" && command != MediaCommand.Stop;
                if (driver.Status.Error is not null || session.HasPendingFiles || session.Player.IsPlaying ||
                    session.CurrentFile != (initial == "empty" ? null : tunes[0]) ||
                    session.Player.CurrentTime != TimeSpan.FromMilliseconds(keepPosition ? 250 : 0))
                    return false;
            }
            return true;
        }, "no delayed start with or without a tune, Pause retains a PCM cursor and Stop rewinds it");

        r.Check("a media Pause can still cancel the advance after the last PCM block", () =>
        {
            var (root, tunes) = Fixtures.ShortTuneCollection(env.Scratch, "media-end", ["A.sid", "B.sid"], 1, "0:01");
            string[] delayed = [tunes[0], .. Enumerable.Range(1, 20).Select(i => Path.Combine(root, $"gone{i}.sid")), tunes[1]];
            foreach (string timing in new[] { "before", "after", "pending", "pending-play", "off-on", "control" })
            {
                using var session = new PlayerSession(new SidPlayer(env.Roms),
                    new AppConfiguration { HvscRootFolder = root, AutoAdvance = true, Volume = 0 }, env.Roms);
                FakeMedia? fake = null;
                using var driver = new SessionDriver(session, new StatusLine());
                driver.UseMediaKeys(press => fake = new FakeMedia(press));
                bool pending = timing is "pending" or "pending-play" or "off-on";
                session.PlayFromList(pending ? delayed : tunes, tunes[0]);
                session.Stop();
                if (!Fixtures.WaitWhileRendering(session.Player, TimeSpan.FromSeconds(30)).Complete)
                    return false;
                session.Seek(TimeSpan.FromMilliseconds(timing == "before" ? 500 : 975));
                session.TogglePlay();
                if (timing != "before" && !SpinWait.SpinUntil(() => !session.Player.IsPlaying, TimeSpan.FromSeconds(5)))
                    return false;
                if (pending)
                {
                    driver.WatchPlayback();
                    if (!session.HasPendingFiles || session.CurrentFile != tunes[0])
                        return false;
                    if (timing == "off-on")
                        session.ToggleAutoAdvance();
                }
                if (timing != "control")
                    fake!.Press(timing == "pending-play" ? MediaCommand.Play : MediaCommand.Pause);
                driver.WatchPlayback();
                if (timing is "control" or "pending-play")
                {
                    if (session.CurrentFile != tunes[1] || !session.Player.IsPlaying)
                        return false;
                    continue;
                }
                if (timing == "off-on")
                    session.ToggleAutoAdvance();
                driver.WatchPlayback();
                if (driver.Status.Error is not null || session.HasPendingFiles || session.Player.IsPlaying ||
                    session.CurrentFile != tunes[0] || session.Player.CurrentTime < TimeSpan.FromMilliseconds(500) ||
                    (timing != "before" && session.Player.CurrentTime != TimeSpan.FromSeconds(1)))
                    return false;
                if (timing == "after")
                {
                    // Once the advance was explicitly cancelled, the next
                    // Play really is a request to restart the finished tune.
                    fake!.Press(MediaCommand.Play);
                    driver.WatchPlayback();
                    if (session.CurrentFile != tunes[0] || !session.Player.IsPlaying)
                        return false;
                }
            }
            return true;
        }, "Pause retains A before or after its end, during a draw and across auto off/on. Play during the draw still reaches B.");

        r.Check("Windows' media controls accept the player", () =>
        {
            if (!OperatingSystem.IsWindowsVersionAtLeast(10, 0, 10240))
                return true;
            using var media = new WindowsMedia(_ => { });
            media.Show(new NowPlaying(false, false, "Check", "SidMe", TimeSpan.Zero));
            for (int i = 0; i < 60 && !media.IsReady && media.Failure is null; i++)
                Thread.Sleep(50);
            Console.WriteLine($"          ready {media.IsReady}, {media.Failure ?? "no failure"}");
            // A Windows Server may lack the media feature.
            return media.IsReady && media.Failure is null || Environment.GetEnvironmentVariable("CI") is not null;
        }, "the hidden window gets its controls and takes a title");
    }
}
