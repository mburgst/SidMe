using Avalonia.Headless;
using SidMe.App;
using SidMe.Checks.Harness;
using SidMe.Config;
using SidMe.Gui;
using SidMe.Media;
using SidMe.Tui;

namespace SidMe.Checks.Sections;

internal static partial class NavigationChecks
{
    private sealed class LastIndex : Random
    {
        public override int Next(int maxValue) => maxValue - 1;
    }

    private sealed class FirstIndex : Random
    {
        public override int Next(int maxValue) => 0;
    }

    // Keep D and the second spelling in the draw. Try the first spelling
    // at a known step among missing files, then favour A on a fresh round.
    private sealed class ReconnectDraw(int attempt, int boundary) : Random
    {
        private int _step;
        public override int Next(int maxValue) =>
            ++_step > boundary ? 0 : _step == attempt ? 1 : maxValue - 1;
    }

    public static void Run(CheckRunner r, TestEnv env)
    {
        if (!r.Section("Playlist navigation", Needs.Player))
            return;

        RejectedSelections(r, env);

        r.Check("turning off automatic advance keeps a pending media Stop or Pause", () =>
        {
            var (root, tunes) = Fixtures.ShortTuneCollection(env.Scratch, "media-advance", ["A.sid", "B.sid"], 1, "0:00.150");
            string[] gaps = [.. Enumerable.Range(1, 30).Select(i => Path.Combine(root, $"gone{i}.sid"))];
            foreach (int count in new[] { 19, 20, 21, 30 })
            {
                using var session = new PlayerSession(new SidPlayer(env.Roms), new AppConfiguration
                    { Volume = 0, HvscRootFolder = root, AutoAdvance = true, PlayOrder = PlayOrders.Folder }, env.Roms);
                var app = new PlayerApp(session, null, null);
                Action<MediaCommand>? send = null;
                app.UseMediaKeys(press => { send = press; return null; });
                session.PlayFromList([tunes[0], .. gaps.Take(count), tunes[1]], tunes[0]);
                if (!SpinWait.SpinUntil(() => session.Player.CurrentTime >= TimeSpan.FromMilliseconds(160), TimeSpan.FromSeconds(10)))
                    return false;
                app.InputReady(() => false);
                if (session.HasPendingFiles != (count >= 20) || !session.Player.IsPlaying)
                    return false;
                bool stop = count is 19 or 20;
                send!(stop ? MediaCommand.Stop : MediaCommand.Pause);
                app.Dispatch(ConsoleKey.A);
                app.InputReady(() => false);
                app.InputReady(() => false);
                if (session.AutoAdvance || session.HasPendingFiles || session.Player.IsPlaying ||
                    session.CurrentFile != tunes[count < 20 ? 1 : 0] || (session.Player.CurrentTime == TimeSpan.Zero) != stop)
                    return false;
            }
            return true;
        }, "Stop rewinds, Pause stays put, with or without a search crossing the 20-file boundary");

        r.Check("Play and Toggle waiting on an automatic draw do not restart a finished cache after A", () =>
        {
            var (root, tunes) = Fixtures.ShortTuneCollection(env.Scratch, "media-ended", ["First.sid", "Last.sid"], 1, "0:01");
            string[] gaps = [.. Enumerable.Range(1, 30).Select(i => Path.Combine(root, $"gone{i}.sid"))];
            foreach (var (count, command) in new[] { (20, MediaCommand.Toggle), (21, MediaCommand.Play),
                (30, MediaCommand.Toggle), (30, MediaCommand.Play) })
            {
                using var session = new PlayerSession(new SidPlayer(env.Roms), new AppConfiguration
                    { Volume = 0, HvscRootFolder = root, AutoAdvance = true }, env.Roms);
                var app = new PlayerApp(session, null, null);
                Action<MediaCommand>? send = null;
                app.UseMediaKeys(press => { send = press; return null; });
                session.PlayFromList([tunes[0], .. gaps.Take(count), tunes[1]], tunes[0]);
                session.Stop();
                var player = session.Player;
                if (!Fixtures.WaitWhileRendering(player, TimeSpan.FromSeconds(15)).Complete)
                    return false;
                session.Seek(TimeSpan.FromMilliseconds(975));
                session.TogglePlay();
                if (!SpinWait.SpinUntil(() => !player.IsPlaying, TimeSpan.FromSeconds(10)))
                    return false;
                app.InputReady(() => false);
                if (!session.HasPendingFiles || player.CurrentTime != TimeSpan.FromSeconds(1))
                    return false;
                send!(command);
                app.Dispatch(ConsoleKey.A);
                app.InputReady(() => false);
                if (session.HasPendingFiles || player.IsPlaying || player.CurrentTime != TimeSpan.FromSeconds(1))
                    return false;
                send(command);
                app.InputReady(() => false);
                if (!player.IsPlaying || session.CurrentFile != tunes[0])
                    return false;
            }
            return true;
        }, "withdraw only keys waiting on the old auto-advance, keep a later explicit restart");

        r.Check("withdrawing a manual shuffle keeps the intent of queued Play and Toggle", () =>
        {
            var (root, tunes) = Fixtures.ShortTuneCollection(env.Scratch, "manual-media", ["A.sid", "C.sid"], 1, "0:05");
            string[] gaps = [.. Enumerable.Range(1, 20).Select(i => Path.Combine(root, $"gone{i}.sid"))];
            foreach (bool refresh in new[] { false, true })
            foreach (var command in new[] { MediaCommand.Play, MediaCommand.Toggle })
            {
                using var session = new PlayerSession(new SidPlayer(env.Roms), new AppConfiguration
                    { Volume = 0, HvscRootFolder = root, AutoAdvance = refresh, PlayOrder = PlayOrders.ShuffleFolder }, env.Roms)
                    { Dice = new LastIndex() };
                using var driver = new SessionDriver(session, new StatusLine());
                Action<MediaCommand>? send = null;
                driver.UseMediaKeys(press => { send = press; return null; });
                session.PlayFromList([.. tunes, .. gaps], tunes[0]);
                session.Pause();
                session.StepFile(1);
                if (!session.HasPendingFiles)
                    return false;
                send!(command);
                driver.Run(() => refresh ? session.SetHvscRoot(root) : session.CyclePlayOrder());
                driver.WatchPlayback();
                if (driver.Status.Error is not null || session.HasPendingFiles || session.Player.IsPlaying || session.CurrentFile != tunes[0])
                    return false;
                send(command);
                driver.WatchPlayback();
                if (!session.Player.IsPlaying || session.CurrentFile != tunes[0])
                    return false;
            }
            return true;
        }, "Z and a collection refresh leave A paused, a new Play or Toggle may start it");

        r.Check("an unplayed spelling survives a failed draw and reconnect", () =>
        {
            string dir = Directory.CreateDirectory(Path.Combine(env.Scratch, "missed-spelling")).FullName;
            string a = Path.Combine(dir, "A.sid"), b = Path.Combine(dir, "Song.sid"), other = Path.ChangeExtension(b, ".SID");
            string c = Path.Combine(dir, "C.sid"), d = Path.Combine(dir, "D.sid");
            foreach (bool manual in new[] { false, true })
            {
                File.Delete(b);
                File.Delete(other);
                var q = new PlayQueue(new AppConfiguration { PlayOrder = PlayOrders.ShuffleFolder }) { Dice = new FirstIndex() };
                q.SetPlaylist(manual ? [a, b, other, d, c] : [a, b, other, c]);
                q.Loaded(a);
                if (!q.After(a).Take(2).SequenceEqual([b, c]))
                    return false;
                q.Loaded(c);
                File.WriteAllBytes(b, []);
                bool separate = !File.Exists(other);
                if (separate)
                    File.WriteAllBytes(other, []);
                if (manual)
                {
                    q.SetPlaylist(separate ? [a, b, other, d, c] : [a, b, d, c]);
                    q.Loaded(d);
                }
                if (q.After(manual ? d : c).First() != (separate ? other : b))
                    return false;
            }
            return true;
        }, "try the retained path before repeating A, or keep the distinct second file on a sensitive volume");

        r.Check("reconnect at the final attempt of a batch preserves the unplayed spelling", () =>
        {
            var (root, tunes) = Fixtures.ShortTuneCollection(env.Scratch, "batch-shuffle", ["A.sid", "D.sid"], 1, "0:05");
            foreach (int attempt in new[] { 19, 20, 21, 39, 40, 41 })
            {
                int boundary = attempt >= 39 ? 40 : 20;
                string b = Path.Combine(root, $"Song{attempt}.sid"), other = Path.ChangeExtension(b, ".SID");
                string[] files = [.. tunes, b, other, .. Enumerable.Range(1, boundary + 1).Select(i => Path.Combine(root, $"gone{i}.sid"))];
                using var s = new PlayerSession(new SidPlayer(env.Roms), new AppConfiguration
                    { Volume = 0, HvscRootFolder = root, AutoAdvance = false, PlayOrder = PlayOrders.ShuffleFolder }, env.Roms)
                    { Dice = new ReconnectDraw(attempt, boundary) };
                s.PlayFromList(files, tunes[0]);
                s.StepFile(1);
                if (boundary == 40)
                    s.Poll();
                if (!s.HasPendingFiles || s.CurrentFile != tunes[0])
                    return false;
                File.WriteAllBytes(b, Fixtures.SilentPsid(1));
                bool separate = !File.Exists(other);
                if (separate)
                    File.WriteAllBytes(other, Fixtures.SilentPsid(1));
                s.PlayFromList(files, tunes[1]);
                if (s.HasPendingFiles || s.CurrentFile != tunes[1] || s.Playlist.Contains(other) != separate)
                    return false;
                s.StepFile(1);
                if (s.CurrentFile != (separate && attempt <= boundary ? other : b))
                    return false;
            }
            return true;
        }, "picking D at the break must not cause a repeat of A before Song");

        r.Check("a verified playlist position survives a second disconnect", () =>
        {
            string dir = Directory.CreateDirectory(Path.Combine(env.Scratch, "anchor")).FullName;
            string a = Path.Combine(env.Scratch, "A.sid"), c = Path.Combine(env.Scratch, "C.sid");
            string b = Path.Combine(dir, "Song.sid"), other = Path.Combine(dir, "song.sid"), third = Path.Combine(dir, "SONG.SID");
            File.WriteAllBytes(Path.Combine(dir, "NotInList.sid"), []);
            foreach (string chosen in new[] { other, third })
            {
                var config = new AppConfiguration { PlayOrder = PlayOrders.FolderLoop };
                var queue = new PlayQueue(config) { Dice = new LastIndex() };
                queue.SetPlaylist([a, b, other, c]);
                queue.Loaded(a);
                File.WriteAllBytes(b, []);
                bool separate = !File.Exists(chosen);
                if (separate)
                    File.WriteAllBytes(chosen, []);
                queue.Loaded(chosen);
                File.Delete(chosen);
                if (separate)
                    File.Delete(b);
                if (separate && chosen == third)
                {
                    if (queue.Playlist.Count != 0)
                        return false;
                    continue;
                }
                if (queue.Beside(chosen, 1) != c || queue.Beside(chosen, -1) != (separate ? b : a) ||
                    !queue.After(chosen).SequenceEqual(separate ? [c, a, b, other] : [c, a, b]))
                    return false;
                config.PlayOrder = PlayOrders.ShuffleFolder;
                if (queue.After(chosen).First() != c)
                    return false;
                queue.SetPlaylist([c, a]);
                queue.Loaded(chosen);
                if (queue.Playlist.Count != 0)
                    return false;
            }
            return true;
        }, "forward, back, loop and shuffle use the confirmed row, never an unrelated neighbour or a stale list");

        r.Check("a batch of reconnected names rebuilds a large playlist only once", () =>
        {
            string dir = Directory.CreateDirectory(Path.Combine(env.Scratch, "playlist-batch")).FullName;
            string a = Path.Combine(dir, "A.sid");
            string[] names = [.. Enumerable.Range(1, 20).Select(i => Path.Combine(dir, $"Tune{i}.sid"))];
            foreach (string file in names)
                File.WriteAllBytes(file, []);
            // Exercise the same compacting path on case-sensitive volumes.
            string[] variants = [.. names.Select(file => File.Exists(Path.ChangeExtension(file, ".SID"))
                ? Path.ChangeExtension(file, ".SID") : Path.Combine(dir, ".", Path.GetFileName(file)))];
            string[] tail = [.. Enumerable.Range(1, PlayQueue.PlaylistLimit - 41).Select(i => Path.Combine(dir, $"gone{i}.sid"))];
            var queue = new PlayQueue(new AppConfiguration { PlayOrder = PlayOrders.Folder });
            queue.SetPlaylist([a, .. names, .. variants, .. tail]);
            queue.Loaded(a);
            long start = GC.GetAllocatedBytesForCurrentThread();
            using var draw = queue.After(a).GetEnumerator();
            foreach (string name in names)
                if (!draw.MoveNext() || draw.Current != name)
                    return false;
            var snapshot = queue.Playlist;
            long bytes = GC.GetAllocatedBytesForCurrentThread() - start;
            Console.WriteLine($"          20 merged pairs in {PlayQueue.PlaylistLimit:N0} rows: {bytes:N0} bytes");
            return bytes < 1_000_000 && snapshot.SequenceEqual([a, .. names, .. tail]) &&
                draw.MoveNext() && draw.Current == tail[0] && ReferenceEquals(snapshot, queue.Playlist);
        }, "under 1 MB for the whole batch and snapshot, with no repeat on resuming the earlier traversal");
    }

    public static void Window(CheckRunner r, TestEnv env, HeadlessUnitTestSession headless)
    {
        r.Check("a filtered pick after reconnect preserves the rest of the shuffle", () => headless.Dispatch(() =>
        {
            var (root, tunes) = Fixtures.ShortTuneCollection(env.Scratch, "filtered-shuffle", ["A.sid", "C.sid", "D.sid"], 1, "0:05");
            foreach (bool early in new[] { true, false })
            {
                string b = Path.Combine(root, $"Song{early}.sid"), other = Path.ChangeExtension(b, ".SID");
                using var session = new PlayerSession(new SidPlayer(env.Roms), new AppConfiguration
                    { Volume = 0, HvscRootFolder = root, AutoAdvance = false, PlayOrder = PlayOrders.ShuffleFolder }, env.Roms)
                    { Dice = new LastIndex() };
                var player = new PlayerViewModel(session, "Hello.", null);
                var window = new MainWindow(player, new StartRequest.Nothing());
                window.Show();
                try
                {
                    window.OpenDropped([tunes[0], b, other, tunes[2], tunes[1]]);
                    if (early)
                        File.WriteAllBytes(b, Fixtures.SilentPsid(1));
                    player.NextFile();
                    if (session.CurrentFile != tunes[1])
                        return false;
                    if (!early)
                        File.WriteAllBytes(b, Fixtures.SilentPsid(1));
                    bool separate = !File.Exists(other);
                    if (separate)
                        File.WriteAllBytes(other, Fixtures.SilentPsid(1));
                    player.Library.Filter = "song";
                    var choice = player.Library.Entries.Single(entry => entry.Path == b);
                    player.Library.Selected = choice;
                    player.Library.Activate(choice);
                    player.Tick();
                    if (session.CurrentFile != b || player.Library.Entries.Count != (separate ? 2 : 1) ||
                        player.Library.Entries.Single(entry => entry.IsCurrent).Path != b)
                        return false;
                    player.NextFile();
                    if (session.CurrentFile != tunes[2])
                        return false;
                    // A true reordering must still reset the round.
                    session.PlayFromList([tunes[2], tunes[0], b, tunes[1]], b);
                    player.NextFile();
                    if (session.CurrentFile != tunes[1])
                        return false;
                }
                finally { window.Close(); }
            }
            return true;
        }, CancellationToken.None).GetAwaiter().GetResult(), "after A, C and a manual Song, play the unheard D before repeating C");
    }
}
