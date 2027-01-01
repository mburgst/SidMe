using SidMe.App;
using SidMe.Checks.Harness;
using SidMe.Config;
using SidMe.Media;
using SidMe.Tui;

namespace SidMe.Checks.Sections;

internal static partial class NavigationChecks
{
    private static void RejectedSelections(CheckRunner r, TestEnv env)
    {
        PlayerSession Open(string root)
        {
            var s = new PlayerSession(new SidPlayer(env.Roms), new AppConfiguration
                { Volume = 0, AutoAdvance = true, HvscRootFolder = root, PlayOrder = PlayOrders.ShuffleFolder }, env.Roms)
                { Dice = new LastIndex() };
            s.Player.ApplySettings(s.Player.Settings with { PowerOnDelay = 1000, DefaultC64Model = 0, ForceC64Model = true });
            return s;
        }

        static byte[] Rejected()
        {
            byte[] sid = Fixtures.SilentPsid(1);
            sid[0x78] = 0xff; // Parses but leaves no space to install the player's driver.
            return sid;
        }

        static void FinishFirst(PlayerSession s)
        {
            s.Stop();
            if (!Fixtures.WaitWhileRendering(s.Player, TimeSpan.FromSeconds(30)).Complete)
                throw new InvalidOperationException("The first cache did not complete.");
            s.Seek(TimeSpan.FromMilliseconds(960));
            s.TogglePlay();
            if (!SpinWait.SpinUntil(() => !s.Player.IsPlaying, TimeSpan.FromSeconds(15)) ||
                s.Player.CurrentTime != TimeSpan.FromSeconds(1))
                throw new InvalidOperationException("The first song did not reach its end.");
        }

        r.Check("Previous after a late SID rejection restores the last heard file", () =>
        {
            var (root, tunes) = Fixtures.ShortTuneCollection(env.Scratch, "rejected-back",
                ["A.sid", "B.sid", "C.sid", "Earlier.sid"], 1, "0:01", i => i == 1 ? Rejected() : null);
            string[] gaps = [.. Enumerable.Range(1, 19).Select(i => Path.Combine(root, $"gone{i}.sid"))];
            foreach (string action in new[] { "direct", "media", "drop", "pending", "cancel", "successor" })
            {
                using var s = Open(root);
                var app = new PlayerApp(s, null, null);
                Action<MediaCommand>? send = null;
                app.UseMediaKeys(receive => { send = receive; return null; });
                bool older = action is "direct" or "pending";
                if (older)
                    s.LoadTune(tunes[3]);
                s.PlayFromList([tunes[0], tunes[2], .. gaps, tunes[1]], tunes[0]);
                if (action is "direct" or "media" or "drop")
                {
                    try
                    {
                        if (action == "drop")
                            s.PlayDropped([tunes[1], gaps[0]]);
                        else
                            s.LoadTune(tunes[1]);
                        return false;
                    }
                    catch (InvalidOperationException) { }
                }
                else
                {
                    FinishFirst(s);
                    s.Poll();
                    if (!s.HasPendingFiles || s.HasTune)
                        return false;
                    if (action == "cancel")
                        s.CancelRender();
                    if (action == "successor")
                        s.Poll();
                }
                if (s.CurrentFile != (action == "successor" ? tunes[2] : null))
                    return false;
                if (action == "media")
                    send!(MediaCommand.Previous);
                else
                    app.Dispatch(ConsoleKey.PageUp);
                app.InputReady(() => false);
                if (s.CurrentFile != tunes[0] || !s.Player.IsPlaying || s.HasPendingFiles)
                    return false;
                if (older)
                {
                    s.StepFile(-1);
                    if (s.CurrentFile != tunes[3])
                        return false;
                }
                if (!s.StepFile(-1).Contains("no earlier tune", StringComparison.Ordinal))
                    return false;
            }
            return true;
        }, "PgUp and media Previous recover A, discard an outstanding forward draw and consume no extra history");

        r.Check("a rejection inside a history walk does not bring back its starting file", () =>
        {
            var (root, tunes) = Fixtures.ShortTuneCollection(env.Scratch, "rejected-walk", ["A.sid", "B.sid", "C.sid"], 1, "0:03");
            using var s = Open(root);
            foreach (string file in tunes)
                s.LoadTune(file);
            File.WriteAllBytes(tunes[1], Rejected());
            s.StepFile(-1);
            return s.CurrentFile == tunes[0] && s.StepFile(-1).Contains("no earlier tune", StringComparison.Ordinal);
        }, "C back through a now unplayable B reaches A once");

        r.Check("a rejected replacement keeps an earlier drop across both sides of the batch boundary", () =>
        {
            var (root, tunes) = Fixtures.ShortTuneCollection(env.Scratch, "rejected-drop",
                ["A.sid", "B.sid", "C.sid", "D.sid"], 1, "0:05", i => i == 1 ? Rejected() : null);
            string[] gaps = [.. Enumerable.Range(1, 20).Select(i => Path.Combine(root, $"gone{i}.sid"))];
            string[] drop = [.. gaps, tunes[2]];
            foreach (string action in new[] { "direct", "pair", "first", "last", "cancel", "stop", "success" })
            {
                using var s = Open(root);
                s.LoadTune(tunes[0]);
                s.PlayDropped(drop);
                if (!s.HasPendingFiles)
                    return false;
                try
                {
                    switch (action)
                    {
                        case "pair": s.PlayDropped([tunes[1], gaps[0]]); break;
                        case "first": s.PlayDropped([tunes[1], .. gaps]); break;
                        case "last": s.PlayDropped([.. gaps, tunes[1]]); break;
                        default: s.LoadTune(tunes[1]); break;
                    }
                    s.Poll();
                    return false;
                }
                catch (InvalidOperationException) { }
                if (s.HasTune || !s.HasPendingFiles)
                    return false;
                if (action == "cancel") s.CancelRender();
                if (action == "stop") s.Stop();
                if (action == "success") s.LoadTune(tunes[3]);
                s.Poll();
                if (s.HasPendingFiles || (action switch
                    {
                        "cancel" or "stop" => s.HasTune,
                        "success" => s.CurrentFile != tunes[3],
                        _ => s.CurrentFile != tunes[2] || !s.Player.IsPlaying || !s.Playlist.SequenceEqual(drop)
                    }))
                    return false;
            }
            return true;
        }, "C is still pending after the emulator lets A go, unless X, Stop or a real new choice supersedes it");

        foreach (string mode in new[] { "failed", "cancel", "stop", "disable", "quit", "pcm", "third", "manual" })
        r.Check($"resume follows a started or explicitly selected subtune ({mode})", () =>
        {
            int songs = mode == "third" ? 3 : 2;
            byte[] sid = Fixtures.SilentPsid(songs);
            // Store the zero-based song. Only song 2 jams on tick 8,
            // after 100 ms but within the live prefill.
            byte[] program =
            [
                0x85, 0xfb, 0x60, 0xa5, 0xfb, 0xc9, 0x01, 0xd0, 0x0b,
                0xee, 0x15, 0x10, 0xad, 0x15, 0x10, 0xc9, 0x08, 0xd0, 0x01, 0x02, 0x60, 0x00
            ];
            program.CopyTo(sid, 0x7c);
            var (root, tunes) = Fixtures.ShortTuneCollection(env.Scratch, "subtune-resume-" + mode, ["A.sid"], songs, "0:01", _ => sid);
            if (mode == "pcm")
            {
                string db = Path.Combine(root, "DOCUMENTS", "Songlengths.md5");
                File.WriteAllText(db, File.ReadAllText(db).Replace("=0:01 0:01", "=0:01 0:00.100"));
            }
            using (var s = Open(root))
            {
                s.LoadTune(tunes[0]);
                if (mode == "manual")
                {
                    s.Stop();
                    s.SelectSubtune(2);
                }
                else
                {
                    FinishFirst(s);
                    s.Poll();
                    if (s.Player.CurrentInfo.CurrentSong != 2 || !s.HasPendingFiles || s.Config.LastSubtune != 1)
                        return false;
                    if (Fixtures.WaitWhileRendering(s.Player, TimeSpan.FromSeconds(30)).Complete != (mode == "pcm"))
                        return false;
                    switch (mode)
                    {
                        case "cancel": s.CancelRender(); break;
                        case "stop": s.Stop(); break;
                        case "disable": s.ToggleAutoAdvance(); break;
                        case "quit": break;
                        default: s.Poll(); break;
                    }
                    if (mode == "pcm" && !s.Player.CacheInfo.PlayingFromCache || mode == "third" && !s.Player.IsPlaying)
                        return false;
                }
                if (s.SavePendingSettings() is not null)
                    return false;
            }
            var saved = AppConfigStore.Load().Config;
            int expected = mode switch { "third" => 3, "pcm" or "manual" => 2, _ => 1 };
            if (saved.LastSidFile != tunes[0] || saved.LastSubtune != expected)
                return false;
            using var reopened = Open(root);
            reopened.Reopen(tunes[0], saved.LastSubtune);
            if (expected != 2)
                reopened.TogglePlay();
            return reopened.Player.CurrentInfo.CurrentSong == expected && (expected == 2 || reopened.Player.IsPlaying);
        }, "a failed automatic start keeps song 1, a successful PCM fallback or manual selection records 2, and a live successor records 3");
    }
}
