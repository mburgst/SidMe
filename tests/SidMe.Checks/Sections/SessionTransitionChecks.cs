using SidMe.App;
using SidMe.Checks.Harness;
using SidMe.Config;
using SidMe.Media;
using SidMe.Model;
using SidMe.Tui;

namespace SidMe.Checks.Sections;

/// <summary>Transitions between pending operations and a new song, source or collection.</summary>
internal static class SessionTransitionChecks
{
    // Visit the catalogue in reverse order, with the playable files last.
    private sealed class LastIndex : Random
    {
        public int Draws { get; private set; }
        public override int Next(int maxValue)
        {
            Draws++;
            return maxValue - 1;
        }
    }

    private sealed class CountedFiles(string[] files) : IReadOnlyList<string>
    {
        public int Count => files.Length;
        public int Reads { get; set; }
        public string this[int index] { get { Reads++; return files[index]; } }
        public IEnumerator<string> GetEnumerator() => ((IEnumerable<string>)files).GetEnumerator();
        System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => GetEnumerator();
    }

    public static void Run(CheckRunner r, TestEnv env)
    {
        PlayerSession Open(string root, bool advance = false, string order = PlayOrders.Folder) =>
            new(new SidPlayer(env.Roms), new AppConfiguration { HvscRootFolder = root, AutoAdvance = advance, PlayOrder = order, Volume = 0 }, env.Roms)
            { Dice = new Random(13) };

        r.Check("a playlist shares directory scans only within the current enumeration", () =>
        {
            string dir = Directory.CreateDirectory(Path.Combine(env.Scratch, "drop-spelling")).FullName;
            string[] names = [.. Enumerable.Range(1, 128).Select(i => Path.Combine(dir, $"Tune{i}.sid"))];
            string[] variants = [.. names.Select(file => Path.ChangeExtension(file, ".SID"))];
            foreach (string file in names)
                File.WriteAllBytes(file, []);
            bool separate = !File.Exists(variants[0]);
            if (separate)
                foreach (string file in variants)
                    File.WriteAllBytes(file, []);
            string later = Path.Combine(dir, "Added.sid"), other = Path.Combine(dir, "Added.SID");
            string[] expected = separate ? [.. names, .. variants] : names;
            IEnumerable<string> files = Paths.UniqueFiles([.. names, .. variants, .. names, later, other]);
            if (!files.SequenceEqual([.. expected, later, other]) || FileBrowser.IsPlaying(names[0], variants[0]) == separate)
                return false;
            File.WriteAllBytes(later, []);
            if (separate)
                File.WriteAllBytes(other, []);
            long start = GC.GetAllocatedBytesForCurrentThread();
            string[] result = [.. files];
            long bytes = GC.GetAllocatedBytesForCurrentThread() - start;
            Console.WriteLine($"          {result.Length} distinct paths, {bytes:N0} bytes");
            string[] revised = separate ? [.. expected, later, other] : [.. expected, later];
            return bytes < 1_000_000 && result.SequenceEqual(revised);
        }, "keep distinct names on sensitive volumes and detect new files without rescanning a folder for every alias");

        r.Check("a playlist rechecks alternate spellings when a drive returns", () =>
        {
            var (root, tunes) = Fixtures.ShortTuneCollection(env.Scratch, "playlist-return", ["A.sid", "C.sid"], 1, "0:05");
            string b = Path.Combine(root, "B.sid"), alias = Path.Combine(root, "b.sid");
            string[] drop = [tunes[0], b, alias, tunes[1]];
            using var session = Open(root);
            session.PlayDropped(drop);
            if (!session.Playlist.SequenceEqual(drop))
                return false;
            var shuffle = new PlayQueue(new AppConfiguration { PlayOrder = PlayOrders.ShuffleFolder }) { Dice = new LastIndex() };
            shuffle.SetPlaylist(drop);
            shuffle.Loaded(tunes[0]);
            string second = shuffle.After(tunes[0]).First();
            if (second != tunes[1])
                return false;
            shuffle.Loaded(second);

            File.WriteAllBytes(b, Fixtures.SilentPsid());
            bool separate = !File.Exists(alias);
            if (separate)
                File.WriteAllBytes(alias, Fixtures.SilentPsid());
            string[] expected = separate ? drop : [tunes[0], b, tunes[1]];
            foreach (string next in expected.Skip(1))
            {
                session.StepFile(1);
                if (session.CurrentFile != next)
                    return false;
            }
            session.StepFile(-1);
            if (session.CurrentFile != expected[^2] || !session.Playlist.SequenceEqual(expected))
                return false;
            var loop = new PlayQueue(new AppConfiguration { PlayOrder = PlayOrders.FolderLoop });
            loop.SetPlaylist(drop);
            return loop.After(tunes[1]).SequenceEqual(expected) &&
                shuffle.After(second).First() == expected[^2] && shuffle.Playlist.SequenceEqual(expected);
        }, "one entry per reconnected file in either direction, the loop and the existing shuffle round");

        r.Check("a third spelling of the reconnected tune keeps the dropped order", () =>
        {
            var (root, tunes) = Fixtures.ShortTuneCollection(env.Scratch, "playlist-pick", ["A.sid", "C.sid", "D.sid"], 1, "0:05");
            string b = Path.Combine(root, "Song.sid"), alias = Path.Combine(root, "song.sid"), third = Path.Combine(root, "SONG.SID");
            using var session = Open(root);
            session.PlayDropped([tunes[0], b, alias, tunes[1]]);
            string[] spaced = [tunes[0], b, tunes[2], alias, tunes[1]];
            var queue = new PlayQueue(new AppConfiguration { PlayOrder = PlayOrders.FolderLoop });
            queue.SetPlaylist(spaced);
            File.WriteAllBytes(b, Fixtures.SilentPsid());
            bool separate = !File.Exists(alias);
            if (separate)
            {
                File.WriteAllBytes(alias, Fixtures.SilentPsid());
                File.WriteAllBytes(third, Fixtures.SilentPsid());
            }
            session.LoadTune(third);
            if (session.CurrentFile != third || (separate ? session.Playlist.Count != 0
                : !session.Playlist.SequenceEqual([tunes[0], b, tunes[1]])))
                return false;
            session.StepFile(1);
            if (!separate && session.CurrentFile != tunes[1])
                return false;
            string[] expected = separate ? spaced : [tunes[0], b, tunes[2], tunes[1]];
            return queue.Beside(tunes[1], -1) == expected[^2] && queue.After(tunes[1]).SequenceEqual(expected);
        }, "keep the first alias at its original position, but an independent third file ends the playlist");

        r.Check("steps skip unrelated alternate spellings in an offline playlist", () =>
        {
            string root = Directory.CreateDirectory(Path.Combine(env.Scratch, "many-spellings")).FullName;
            string a = Path.Combine(root, "A.sid"), b = Path.Combine(root, "B.sid");
            var files = new CountedFiles([a, b, .. Enumerable.Range(1, 1000).SelectMany(i =>
                new[] { Path.Combine(root, $"Gone{i}.sid"), Path.Combine(root, $"gone{i}.sid") })]);
            var queue = new PlayQueue(new AppConfiguration { PlayOrder = PlayOrders.Folder });
            queue.SetPlaylist(files);
            queue.Loaded(a);
            files.Reads = 0;
            bool order = queue.Beside(a, 1) == b && queue.Beside(b, -1) == a && queue.After(a).First() == b;
            Console.WriteLine($"          {files.Reads} indexed reads with 1,000 unrelated pairs");
            return order && files.Reads < 20;
        }, "stepping between A and B reads only their entries, regardless of unrelated missing pairs");

        r.Check("one reconnected alias avoids buffering all neighbouring names", () =>
        {
            string dir = Directory.CreateDirectory(Path.Combine(env.Scratch, "one-alias")).FullName;
            string a = Path.Combine(dir, "A.sid"), b = Path.Combine(dir, "B.sid"), alias = Path.Combine(dir, "b.sid");
            var queue = new PlayQueue(new AppConfiguration());
            queue.SetPlaylist([a, b, alias]);
            for (int i = 0; i < 300; i++)
                File.WriteAllBytes(Path.Combine(dir, $"Neighbour{i}.sid"), []);
            File.WriteAllBytes(b, []);
            bool separate = !File.Exists(alias);
            if (separate)
                File.WriteAllBytes(alias, []);
            long start = GC.GetAllocatedBytesForCurrentThread();
            string? next = queue.Beside(a, 1);
            long bytes = GC.GetAllocatedBytesForCurrentThread() - start;
            Console.WriteLine($"          one pair among 300 neighbours: {bytes:N0} bytes");
            return next == b && queue.Playlist.Count == (separate ? 3 : 2) && bytes < 64 * 1024;
        }, "less than 64 KiB for one pair in a large directory");

        r.Check("the first shuffle shares name scans across manual selections", () =>
        {
            string folder = Directory.CreateDirectory(Path.Combine(env.Scratch, "shuffle-alias")).FullName;
            string[] files = [.. Enumerable.Range(1, 200).Select(i => Path.Combine(folder, $"Tune{i}.sid"))];
            foreach (string file in files)
                File.WriteAllBytes(file, []);
            string[] heard = [.. files.Take(100).Select(file => Path.ChangeExtension(file, ".SID"))];
            bool separate = !File.Exists(heard[0]);
            if (separate)
                foreach (string file in heard)
                    File.WriteAllBytes(file, []);
            var queue = new PlayQueue(new AppConfiguration { PlayOrder = PlayOrders.ShuffleFolder }) { Dice = new Random(13) };
            foreach (string file in heard)
                queue.Loaded(file);
            long start = GC.GetAllocatedBytesForCurrentThread();
            string next = queue.After(heard[^1]).First();
            long bytes = GC.GetAllocatedBytesForCurrentThread() - start;
            Console.WriteLine($"          first shuffle after 100 manual selections: {bytes:N0} bytes");
            return bytes < 1_000_000 && files.Skip(separate ? 0 : heard.Length).Contains(next);
        }, "less than one MB allocated for a round with 100 manual selections in another spelling");

        r.Check("only an accepted seek supersedes a pending drop or media Next", () =>
        {
            var (root, tunes) = Fixtures.ShortTuneCollection(env.Scratch, "pending-seek", ["A.sid", "B.sid"], 1, "0:10",
                i => i == 0 ? Fixtures.JamPsid() : null);
            string[] drop = [.. Enumerable.Range(1, 20).Select(i => Path.Combine(root, $"gone{i}.sid")), tunes[1]];
            foreach (bool media in new[] { false, true })
            foreach (bool accepted in new[] { false, true })
            {
                using var session = Open(root);
                var app = new PlayerApp(session, null, null);
                Action<MediaCommand>? send = null;
                app.UseMediaKeys(press => { send = press; return null; });
                session.Reopen(tunes[0], 1);
                if (!SpinWait.SpinUntil(() => !session.Player.CacheInfo.Rendering, TimeSpan.FromSeconds(20)))
                    return false;
                if (media)
                    send!(MediaCommand.Next);
                else
                    session.PlayDropped(drop);
                if (!media && !session.HasPendingFiles)
                    return false;
                if (accepted)
                    ((IDialogHost)app).Run(() => session.Seek(TimeSpan.FromMilliseconds(250)));
                else
                    app.Dispatch(ConsoleKey.RightArrow);
                if ((session.Player.CurrentTime > TimeSpan.Zero) != accepted)
                    return false;
                app.InputReady(() => false);
                app.InputReady(() => false);
                if (session.HasPendingFiles || session.CurrentFile != tunes[accepted ? 0 : 1] || session.Player.IsPlaying == accepted)
                    return false;
            }
            return true;
        }, "a rejected forward jump leaves B queued, a valid jump into the rendered section keeps A paused");

        r.Check("Space cancels a delayed drop without starting the old tune", () =>
        {
            var (root, tunes) = Fixtures.ShortTuneCollection(env.Scratch, "drop-toggle", ["A.sid", "B.sid"], 1, "0:05");
            string[] missing = [.. Enumerable.Range(1, 21).Select(i => Path.Combine(root, $"gone{i}.sid"))];
            foreach (bool empty in new[] { true, false })
            foreach (int count in new[] { 19, 20, 21 })
            {
                using var session = Open(root);
                if (!empty)
                    session.Reopen(tunes[0], 1);
                session.PlayDropped([.. missing.Take(count), tunes[1]]);
                var app = new PlayerApp(session, null, null);
                app.Dispatch(ConsoleKey.Spacebar);
                app.InputReady(() => false);
                string? expected = count == 19 ? tunes[1] : empty ? null : tunes[0];
                if (session.CurrentFile != expected || session.HasPendingFiles || session.Player.IsPlaying)
                    return false;
            }
            return true;
        }, "pause a started drop or cancel a pending one before the first tune or after a passive reopen");

        r.Check("a live failure retries a locked shuffle even before the expected song end", () =>
        {
            foreach (string action in new[] { "resume", "pause", "cancel" })
            {
                var (root, tunes) = Fixtures.ShortTuneCollection(env.Scratch, $"shuffle-live-{action}", ["A.sid", "B.sid"], 1, "0:10",
                    i => i == 0 ? Fixtures.JamPsid() : null);
                using var session = Open(root, advance: true, order: PlayOrders.ShuffleHvsc);
                session.LoadTune(tunes[0]);
                if (!SpinWait.SpinUntil(() => !session.Player.IsPlaying, TimeSpan.FromSeconds(10)) ||
                    session.Player.CurrentTime >= TimeSpan.FromSeconds(10))
                    return false;
                string database = Path.Combine(root, "DOCUMENTS", "Songlengths.md5");
                using (File.Open(database, FileMode.Open, FileAccess.Read, FileShare.None))
                {
                    if (session.Poll()?.Contains("Retrying shuffle", StringComparison.Ordinal) != true || !session.HasPendingFiles)
                        return false;
                    if (action == "pause") session.Pause();
                    if (action == "cancel") session.CancelRender();
                }
                Thread.Sleep(125);
                string? message = session.Poll();
                if (session.HasPendingFiles || session.Player.IsPlaying != (action == "resume") ||
                    session.CurrentFile != tunes[action == "resume" ? 1 : 0] ||
                    (action == "resume" && message?.Contains("Illegal instruction", StringComparison.Ordinal) != true))
                    return false;
            }
            return true;
        }, "report the failed emulation and continue to B after release unless Pause or X cancels");

        r.Check("terminal browser facts follow media Next while the dialog stays open", () =>
        {
            var (root, tunes) = Fixtures.ShortTuneCollection(env.Scratch, "tui-identity", ["Alpha.sid", "Beta.sid"], 2, "0:11");
            string docs = Path.Combine(root, "DOCUMENTS");
            string database = Path.Combine(docs, "Songlengths.md5");
            string text = File.ReadAllText(database);
            int last = text.LastIndexOf("0:11 0:11", StringComparison.Ordinal);
            File.WriteAllText(database, text[..last] + "0:22 0:33\n");
            File.WriteAllText(Path.Combine(docs, "STIL.txt"), "/MUSICIANS/T/Beta.sid\nCOMMENT: Only Beta has this entry.\n\n");
            byte[] alpha = File.ReadAllBytes(tunes[0]);
            File.WriteAllBytes(tunes[0], File.ReadAllBytes(tunes[1]));
            File.WriteAllBytes(tunes[1], alpha);
            using var session = Open(root);
            session.Reopen(tunes[1], 1);
            using var reader = new FileBrowser.DetailsReader(session);
            reader.Start(tunes);
            if (!SpinWait.SpinUntil(() => reader.For(tunes[1]) is not null, TimeSpan.FromSeconds(10)) ||
                reader.For(tunes[1])?.Facts != "0:11  2 songs")
                return false;
            var app = new PlayerApp(session, null, null);
            app.UseMediaKeys(press => { press(MediaCommand.Next); return null; });
            app.IdleForChecks();
            session.SelectSubtune(2);
            return !reader.CollectionChanged && session.CurrentFile == tunes[0] &&
                session.CurrentSongLength == TimeSpan.FromSeconds(33) &&
                reader.For(tunes[0])?.Facts == "0:22  2 songs  STIL" && reader.For(tunes[1])?.Facts == "0:11  2 songs";
        }, "verified length and STIL follow the file's contents and show the start song even after a subtune change");

        r.Check("terminal browser resolves the playing spelling once per list and tune", () =>
        {
            var (root, tunes) = Fixtures.ShortTuneCollection(env.Scratch, "tui-playing", ["Alpha.sid", "Beta.sid"], 1, "0:05");
            string alias = Path.ChangeExtension(tunes[0], ".SID");
            bool separate = !File.Exists(alias);
            if (separate)
                File.Copy(tunes[0], alias);
            using var session = Open(root);
            session.Reopen(alias, 1);
            using var reader = new FileBrowser.DetailsReader(session);
            reader.Start(tunes);
            if (reader.PlayingPath != (separate ? null : tunes[0]))
                return false;
            reader.Start(separate ? [.. tunes, alias] : tunes);
            string expected = separate ? alias : tunes[0];
            if (reader.PlayingPath != expected)
                return false;
            long start = GC.GetAllocatedBytesForCurrentThread();
            for (int i = 0; i < 100; i++)
                if (reader.PlayingPath != expected)
                    return false;
            long bytes = GC.GetAllocatedBytesForCurrentThread() - start;
            reader.Start([tunes[1]]);
            if (reader.PlayingPath is not null)
                return false;
            session.Reopen(tunes[1], 1);
            return bytes < 4096 && reader.PlayingPath == tunes[1];
        }, "repaints reuse the exact row, distinct files stay distinct, changing lists or tunes refreshes the match");

        r.Check("unsuccessful file steps do not discard a pending drop", () =>
        {
            var (root, tunes) = Fixtures.ShortTuneCollection(env.Scratch, "pending-step", ["A.sid", "B.sid", "C.sid", "D.sid"], 1, "0:05");
            string[] gaps = [.. Enumerable.Range(1, 21).Select(i => Path.Combine(root, $"gone{i}.sid"))];
            string[] drop = [.. gaps.Take(20), tunes[2], tunes[3]];
            foreach (string action in new[] { "empty", "previous", "PgUp", "missing", "only", "long", "order", "success", "cancel" })
            {
                bool shuffle = action is "previous" or "PgUp" or "long" or "order";
                using var session = Open(root, order: shuffle ? PlayOrders.ShuffleFolder : PlayOrders.Folder);
                if (action is "long" or "order")
                    session.PlayFromList([tunes[0], .. gaps], tunes[0]);
                else if (action == "missing")
                    session.PlayFromList([tunes[0], gaps[0]], tunes[0]);
                else if (action == "only")
                    session.PlayFromList([tunes[0]], tunes[0]);
                else if (action != "empty")
                    session.Reopen(tunes[0], 1);
                session.PlayDropped(drop);
                if (!session.HasPendingFiles)
                    return false;
                var app = new PlayerApp(session, null, null);
                if (action is "PgUp" or "success" or "cancel")
                    app.Dispatch(action == "PgUp" ? ConsoleKey.PageUp : action == "success" ? ConsoleKey.PageDown : ConsoleKey.X);
                else
                {
                    app.UseMediaKeys(press => { press(action == "previous" ? MediaCommand.Previous : MediaCommand.Next); return null; });
                    app.IdleForChecks();
                }
                if (action == "order")
                    session.SetPlayOrder(PlayOrders.Folder);
                for (int i = 0; i < 3; i++)
                    session.Poll();
                if (session.HasPendingFiles || session.CurrentFile != tunes[action == "cancel" ? 0 : action == "success" ? 1 : 2] ||
                    (action != "cancel" && action != "success" && !session.Playlist.SequenceEqual(drop)))
                    return false;
            }
            return true;
        }, "missing targets, empty history and exhausted draws preserve C,D while a real step or X supersedes them");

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

        r.Check("a rejected replacement preserves a pending drop even before the first tune", () =>
        {
            var (root, tunes) = Fixtures.ShortTuneCollection(env.Scratch, "pending-rejected", ["A.sid", "B.sid"], 1, "0:02");
            string[] drop = [.. Enumerable.Range(1, 20).Select(i => Path.Combine(root, $"gone{i}.sid")), tunes[1]];
            string broken = Path.Combine(root, "broken.sid");
            File.WriteAllBytes(broken, [0]);
            foreach (bool loaded in new[] { false, true })
            {
                using var session = Open(root);
                if (loaded)
                    session.Reopen(tunes[0], 1);
                session.PlayDropped(drop);
                foreach (Func<string> replace in new Func<string>[]
                {
                    () => session.LoadTune(drop[0]), () => session.LoadTune(broken),
                    () => session.PlayDropped([drop[1]]), () => session.PlayDropped([drop[1], broken])
                })
                {
                    try { replace(); return false; }
                    catch (Exception ex) when (ex is IOException or InvalidOperationException or InvalidDataException) { }
                    if (!session.HasPendingFiles || session.CurrentFile != (loaded ? tunes[0] : null))
                        return false;
                }
                session.PlayDropped([.. drop.Take(20), broken]);
                try { session.Poll(); return false; }
                catch (InvalidOperationException) { }
                if (!session.HasPendingFiles || session.Poll()?.Contains("Skipped 20 files") != true || session.CurrentFile != tunes[1] ||
                    !session.Playlist.SequenceEqual(drop) || session.DropGeneration != 1)
                    return false;
            }
            return true;
        }, "missing and broken picks leave the original list, skip count and continuation intact");

        r.Check("terminal Stop cancels the very first drop without a loaded tune", () =>
        {
            var (root, tunes) = Fixtures.ShortTuneCollection(env.Scratch, "terminal-stop-empty", ["A.sid"], 1, "0:02");
            string[] drop = [.. Enumerable.Range(1, 20).Select(i => Path.Combine(root, $"gone{i}.sid")), tunes[0]];
            using var session = Open(root);
            var app = new PlayerApp(session, null, null);
            app.Dispatch(ConsoleKey.S);
            if (app.StatusMessage != "Load a SID first.")
                return false;
            app.Drop(string.Join(" ", drop.Select(path => $"\"{path}\"")));
            if (!session.HasPendingFiles || !app.InputReady(() => true))
                return false;
            app.Dispatch(ConsoleKey.S);
            app.InputReady(() => false);
            return !session.HasPendingFiles && !session.HasTune && !session.Player.IsPlaying && session.DropGeneration == 0;
        }, "no delayed start after S while the first batch of missing files is on screen");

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

        r.Check("PgUp walks damaged shuffle history in cancellable batches", () =>
        {
            foreach (int failures in new[] { 19, 20, 21, 40 })
            {
                string[] names = ["A.sid", "B.sid", .. Enumerable.Range(1, failures).Select(i => $"Gone{i}.sid"), "Z.sid", "Fresh.sid"];
                var (root, tunes) = Fixtures.ShortTuneCollection(env.Scratch, $"shuffle-back-{failures}", names, 1, "0:00.050");
                using var session = Open(root, order: PlayOrders.ShuffleFolder);
                foreach (string file in tunes.SkipLast(1))
                    session.Reopen(file, 1);
                foreach (string file in tunes.Skip(2).Take(failures))
                    File.Delete(file);

                string first = session.StepFile(-1);
                if (!first.Contains($"Skipped {Math.Min(failures, 20)} files") || session.HasPendingFiles != (failures >= 20))
                    return false;
                if (failures >= 20 && session.CurrentFile != tunes[^2])
                    return false;
                if (failures == 40)
                {
                    session.CancelRender();
                    session.Poll();
                    if (session.HasPendingFiles || session.CurrentFile != tunes[^2])
                        return false;
                    if (!session.StepFile(-1).Contains("Skipped 20 files") || !session.HasPendingFiles)
                        return false;
                    session.StepFile(1); // The only unheard tune is Fresh.
                    session.Poll();
                    if (session.HasPendingFiles || session.CurrentFile != tunes[^1])
                        return false;
                    session.StepFile(-1);
                    if (session.CurrentFile != tunes[^2])
                        return false;
                    session.StepFile(-1);
                }
                else if (failures == 20)
                    session.StepFile(-1);
                else if (failures == 21)
                {
                    try { session.LoadTune(tunes[2]); return false; }
                    catch (IOException) { }
                    if (!session.HasPendingFiles || session.Poll()?.Contains("Skipped 21 files") != true)
                        return false;
                }
                if (session.HasPendingFiles || session.CurrentFile != tunes[1])
                    return false;
                session.StepFile(-1);
                if (session.CurrentFile != tunes[0] || !session.StepFile(-1).Contains("no earlier tune"))
                    return false;
            }
            return true;
        }, "19, 20, 21 and 40 failures, X and a reversal leave B and A in order and do not replay Z");

        r.Check("a sparse HVSC yields after twenty lookups and exhausts unheard tunes before history", () =>
        {
            var (root, tunes) = Fixtures.ShortTuneCollection(env.Scratch, "sparse-draw", ["A.sid", "B.sid", "C.sid"], 1, "0:01");
            string database = Path.Combine(root, "DOCUMENTS", "Songlengths.md5");
            File.AppendAllLines(database, Enumerable.Range(1, 1001).Select(i => $"; /MUSICIANS/T/Gone{i}.sid\n{i:x32}=0:01"));
            var dice = new LastIndex();
            using var session = new PlayerSession(new SidPlayer(env.Roms),
                new AppConfiguration { HvscRootFolder = root, AutoAdvance = false, PlayOrder = PlayOrders.ShuffleHvsc, Volume = 0 }, env.Roms)
                { Dice = dice };
            session.Reopen(tunes[2], 1);  // C was heard, B is still new.
            session.Reopen(tunes[0], 1);
            session.StepFile(1);
            if (dice.Draws != 20 || !session.HasPendingFiles)
                return false;
            session.CancelRender();
            session.Poll();
            if (dice.Draws != 20 || session.HasPendingFiles || session.CurrentFile != tunes[0])
                return false;
            session.StepFile(1);
            for (int i = 0; session.HasPendingFiles && i < 55; i++)
            {
                int before = dice.Draws;
                session.Poll();
                if (dice.Draws - before > 20)
                    return false;
            }
            if (session.HasPendingFiles || session.CurrentFile != tunes[1])
                return false;
            session.StepFile(-1);
            return session.CurrentFile == tunes[0];
        }, "cancel stops the scan, a fresh draw reaches B past 1001 missing entries and the more recent C");

        r.Check("a rejected choice or an order change cannot swallow an auto-advance between batches", () =>
        {
            var (root, tunes) = Fixtures.ShortTuneCollection(env.Scratch, "reroute", ["A.sid", "B.sid"], 1, "0:00.150");
            string[] bad = [.. Enumerable.Range(1, 40).Select(i => Path.Combine(root, $"bad{i}.sid"))];
            File.WriteAllBytes(bad[0], [0]);
            foreach ((int count, string action) in new (int, string)[]
                { (19, "baseline"), (20, "refuse"), (21, "rescan"), (40, "off-on"), (20, "loop"), (40, "exhaust") })
            {
                using var session = Open(root, advance: true);
                bool empty = action is "loop" or "exhaust";
                string[] list = [tunes[0], .. bad.Take(count)];
                session.PlayFromList(empty ? list : [.. list, tunes[1]], tunes[0]);
                long song = session.SongGeneration;
                if (!SpinWait.SpinUntil(() => session.Player.CurrentTime.TotalMilliseconds >= 150, TimeSpan.FromSeconds(5)))
                    return false;
                session.Poll();
                if (session.HasPendingFiles != (count >= 20))
                    return false;
                switch (action)
                {
                    case "refuse":
                        try { session.LoadTune(bad[0]); return false; }
                        catch (Exception ex) when (ex is IOException or InvalidOperationException or InvalidDataException) { }
                        if (!session.HasPendingFiles)
                            return false;
                        break;
                    case "rescan": session.SetHvscRoot(root); break;
                    case "off-on":
                        session.ToggleAutoAdvance();
                        session.Poll();
                        if (session.SongGeneration != song)
                            return false;
                        session.ToggleAutoAdvance();
                        break;
                    case "loop": session.SetPlayOrder(PlayOrders.FolderLoop); break;
                }
                for (int pass = 0; pass < 4 && session.SongGeneration == song; pass++)
                    session.Poll();
                if (session.HasPendingFiles || session.SongGeneration == song || session.Player.IsPlaying == (action == "exhaust")
                    || session.CurrentFile != (empty ? tunes[0] : tunes[1]))
                    return false;
            }
            return true;
        }, "19, 20, 21 or 40 failures lead to B, a new loop wraps to A and an exhausted non-loop stops");

        r.Check("auto-advance at the PCM end respects cancellation and uses the new order when requested", () =>
        {
            var (root, tunes) = Fixtures.ShortTuneCollection(env.Scratch, "advance-cancel", ["A.sid", "B.sid"], 1, "0:00.150");
            string[] list = [tunes[0], .. Enumerable.Range(1, 20).Select(i => Path.Combine(root, $"bad{i}.sid")), tunes[1]];
            foreach (string action in new[] { "cancel", "stop", "loop", "loop-cancel", "loop-pause" })
            {
                using var session = Open(root, advance: true);
                session.PlayFromList(list, tunes[0]);
                session.Stop();
                if (!Fixtures.WaitWhileRendering(session.Player, TimeSpan.FromSeconds(30)).Complete)
                    return false;
                session.Seek(TimeSpan.FromMilliseconds(125));
                session.TogglePlay();
                if (!SpinWait.SpinUntil(() => !session.Player.IsPlaying, TimeSpan.FromSeconds(5)))
                    return false;
                session.Poll();
                if (!session.HasPendingFiles)
                    return false;
                if (action == "cancel")
                    session.CancelRender();
                else if (action == "stop")
                    session.Stop();
                else
                {
                    session.SetPlayOrder(PlayOrders.FolderLoop);
                    if (action == "loop-cancel")
                        session.CancelRender();
                    if (action == "loop-pause")
                    {
                        using var driver = new SessionDriver(session, new StatusLine());
                        driver.UseMediaKeys(press => { press(MediaCommand.Pause); return null; });
                        driver.WatchPlayback();
                    }
                }
                session.Poll();
                session.Poll();
                bool advance = action == "loop";
                if (session.HasPendingFiles || session.CurrentFile != tunes[advance ? 1 : 0] || session.Player.IsPlaying != advance)
                    return false;
            }
            return true;
        }, "a new order resumes a finished PCM selection, but X, Stop and media Pause still prevent a new start");

        r.Check("a pending explicit playlist outlives order and catalogue changes", () =>
        {
            var (root, tunes) = Fixtures.ShortTuneCollection(env.Scratch, "manual-drop", ["A.sid", "B.sid", "C.sid"], 1, "0:01");
            var (other, _) = Fixtures.ShortTuneCollection(env.Scratch, "manual-drop-other", ["Other.sid"], 1, "0:01");
            string[] drop = [.. Enumerable.Range(1, 20).Select(i => Path.Combine(root, $"gone{i}.sid")), tunes[1]];
            foreach (string action in new[] { "loop", "rescan", "root", "cancel", "stop", "replace" })
            {
                using var session = Open(root);
                session.Reopen(tunes[0], 1);
                session.PlayDropped(drop);
                if (!session.HasPendingFiles)
                    return false;
                switch (action)
                {
                    case "loop": session.SetPlayOrder(PlayOrders.FolderLoop); break;
                    case "rescan": session.SetHvscRoot(root); break;
                    case "root": session.SetHvscRoot(other); break;
                    case "cancel": session.CancelRender(); break;
                    case "stop": session.Stop(); break;
                    case "replace": session.LoadTune(tunes[2]); break;
                }
                session.Poll();
                bool accepted = action is "loop" or "rescan" or "root";
                if (session.HasPendingFiles || session.CurrentFile != tunes[accepted ? 1 : action == "replace" ? 2 : 0] ||
                    session.DropGeneration != (accepted ? 1 : 0) || (accepted && !session.Playlist.SequenceEqual(drop)))
                    return false;
            }
            return true;
        }, "the explicit order survives loop, rescan or a new root. X, Stop and a new tune still win");

        r.Check("the terminal skips missing entries in a multi-file drop", () =>
        {
            var (root, tunes) = Fixtures.ShortTuneCollection(env.Scratch, "terminal-drop", ["Two words.sid", "Last.sid"], 1, "0:01");
            using var session = Open(root);
            var app = new PlayerApp(session, null, null);
            string missing = Path.Combine(root, "Gone.sid");
            app.Drop($"\"{missing}\"");
            if (session.HasTune || app.StatusMessage?.Contains($"There is no file {missing}.") != true)
                return false;
            app.Drop($"\"{missing}\" \"{tunes[0]}\" \"{tunes[1]}\"");
            return app.StatusMessage?.Contains("Skipped 1 file") == true && session.CurrentFile == tunes[0] &&
                session.Playlist.SequenceEqual([missing, .. tunes]);
        }, "a typo alone is identified. A mixed list starts its first valid tune and reports the skipped one");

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
            session.SetPlayOrder(PlayOrders.FolderLoop);
            session.SetHvscRoot(root);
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

        r.Check("a terminal drop discards an unfinished number and honours queued X before another batch", () =>
        {
            var (root, tunes) = Fixtures.ShortTuneCollection(env.Scratch, "terminal-drop", ["Many.sid"], 12, "0:01");
            string folder = Directory.CreateDirectory(Path.Combine(root, "drop")).FullName;
            string good = Path.Combine(folder, "Z.sid");
            File.WriteAllBytes(good, Fixtures.SilentPsid());
            for (int i = 0; i < 20; i++)
                File.WriteAllBytes(Path.Combine(folder, $"{i:D2}.sid"), []);
            using var session = Open(root);
            session.Reopen(tunes[0], 1);
            var app = new PlayerApp(session, null, null);
            app.Drop($"\"{folder}\"");
            if (!session.HasPendingFiles || !app.InputReady(() => true))
                return false;
            app.Dispatch(ConsoleKey.X);
            app.InputReady(() => false);
            if (session.CurrentFile != tunes[0] || session.HasPendingFiles)
                return false;
            for (int i = 20; i < 40; i++)
                File.WriteAllBytes(Path.Combine(folder, $"{i:D2}.sid"), []);
            app.Dispatch(new ConsoleKeyInfo('2', ConsoleKey.D2, false, false, false));
            app.Drop($"\"{folder}\"");
            app.InputReady(() => false);
            app.ApplyTypedSubtuneForChecks();
            if (!session.HasPendingFiles || session.Player.CurrentInfo.CurrentSong != 1)
                return false;
            app.InputReady(() => false);
            return session.CurrentFile == good && !session.HasPendingFiles;
        }, "X cancels the 21st file before it loads, and the old digit cannot interrupt the 41st");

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
