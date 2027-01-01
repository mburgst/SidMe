using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using SidMe.App;
using SidMe.Checks.Harness;
using SidMe.Config;
using SidMe.Hvsc;
using SidMe.Interop;
using SidMe.Model;
using SidMe.Players;
using SidMe.Text;
using SidMe.Tui;

namespace SidMe.Checks.Sections;

/// <summary>The app logic that needs no console: naming, messages, pickers, the session.</summary>
internal static class AppChecks
{
    private sealed class SettingsClock : TimeProvider
    {
        private long _ticks;
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => _ticks;
        public void Advance(TimeSpan by) => _ticks += by.Ticks;
    }

    public static void RunAppLogic(CheckRunner r, TestEnv env)
    {
        if (!r.Section("App logic", Needs.None))
            return;

        LibraryChecks.Lists(r, env);

        r.Check("a WAV export is named after the tune, with part of its MD5 when it has one", () =>
        {
            // Exports were named by MD5 alone, so a folder of them said nothing about
            // which was which. The interop layer turns an empty native string into
            // "-", so the MD5 is validated rather than tested for emptiness.
            string folder = Path.Combine(Path.GetTempPath(), "wav");
            SidTuneInfo noMd5 = SidTuneInfo.Empty with { CurrentSong = 2 };
            SidTuneInfo withMd5 = SidTuneInfo.Empty with { Md5 = "0123456789ABCDEF0123456789abcdef", CurrentSong = 0 };
            // A long name is clipped, or the WAV and its .part file went past the
            // path and name limits and K failed; a surrogate pair is not cut in half.
            string clipped = Path.GetFileName(CacheFiles.WavPathFor($"/music/{new string('z', 300)}.sid", withMd5, folder));
            string beforePair = Path.GetFileName(CacheFiles.WavPathFor($"/music/{new string('x', 63)}\U0001F3B5{new string('y', 200)}.sid", withMd5, folder));
            return CacheFiles.WavPathFor("/music/Some Tune.sid", noMd5, folder) == Path.Combine(folder, "Some Tune_song2.wav")
                && CacheFiles.WavPathFor("/music/Some Tune.sid", withMd5, folder) == Path.Combine(folder, "Some Tune_song1_01234567.wav")
                && clipped == new string('z', CacheFiles.MaxStemLength) + "_song1_01234567.wav"
                && beforePair == new string('x', 63) + "_song1_01234567.wav"
                && !SongLengthDatabase.IsMd5("-") && !SongLengthDatabase.IsMd5("");
        }, "\"Some Tune_song2.wav\" without an MD5, \"Some Tune_song1_01234567.wav\" with one, subtune 0 counting as 1; a long name clipped to 64 units, short of a split surrogate pair");

        r.Check("a three-SID excerpt keeps its full suffix within the UTF-8 filename limit", () =>
        {
            SidTuneInfo info = SidTuneInfo.Empty with { Md5 = "0123456789ABCDEF0123456789abcdef", CurrentSong = 256 };
            const string suffix = "_song256_01234567_voices-1.2-1.3-1.s-2.1-2.2-2.3-2.s-3.1-3.2-3.3-3.s.wav";
            string Name(string stem) => Path.GetFileName(CacheFiles.WavPathFor(stem + ".sid", info, env.Scratch, new VoiceSet(3, 1)));
            string longest = Name(new string('界', 64));
            string pair = Name(new string('界', 60) + "\U0001F3B5");
            string fits = new string('界', 59) + "\U0001F3B5xx";
            return Encoding.UTF8.GetByteCount(longest) == 255 && longest == new string('界', 61) + suffix
                && pair == new string('界', 60) + suffix && Name(fits) == fits + suffix;
        }, "keep song, hash and all eleven voice labels, and include a four-byte character only if it fits");

        r.Check("playlist aliases, mixed drops and case-sensitive files keep their identity", () =>
        {
            string root = Directory.CreateDirectory(Path.Combine(env.Scratch, "playlist-paths")).FullName;
            string a = Path.Combine(root, "A.sid"), b = Path.Combine(root, "B.sid"), lower = Path.Combine(root, "a.sid");
            File.WriteAllBytes(a, []);
            File.WriteAllBytes(b, []);
            bool separate = !File.Exists(lower);
            if (separate)
                File.WriteAllBytes(lower, []);
            List<string> files = PlayQueue.Collect([a, Path.Combine(root, ".", "A.sid"), b, lower, Path.Combine(root, "notes.txt")]);
            var queue = new PlayQueue(new AppConfiguration());
            queue.SetPlaylist(files);
            var library = new UserLibrary(Path.Combine(root, "library.json"));
            LibraryTune tune = new(a, "Upper", ""), other = new(lower, "Lower", "");
            library.Played(tune);
            library.Played(other);
            return files.Count == (separate ? 3 : 2) && queue.Beside(a, 1) == b
                && queue.Beside(lower, 1) == (separate ? a : b)
                && library.ToggleFavourite(tune) && library.ToggleFavourite(other) == separate
                && library.Favourites.Count == (separate ? 2 : 0) && library.Recent.Count == (separate ? 2 : 1)
                && Paths.IndexOf([a, lower], Path.Combine(root, "a.SID")) == -1;
        }, "A, ./A and B advance to B, with a second casing kept only when it is a separate file");

        r.Check("drop and shuffle comparisons ignore unrelated directory entries", () =>
        {
            string dir = Directory.CreateDirectory(Path.Combine(env.Scratch, "sparse-drop")).FullName;
            string[] names = [.. Enumerable.Range(1, 8).Select(i => Path.Combine(dir, $"A{i}.sid"))];
            string[] variants = [.. names.Select(n => Path.ChangeExtension(n, ".SID"))];
            foreach (string file in names) File.WriteAllBytes(file, []);
            bool separate = !File.Exists(variants[0]);
            if (separate)
                foreach (string file in variants) File.WriteAllBytes(file, []);
            for (int i = 0; i < 1024; i++)
                File.WriteAllBytes(Path.Combine(dir, $"neighbour-{i}.txt"), []);

            foreach (int pairs in new[] { 1, 8 })
            {
                string[] files = [.. names, .. variants.Take(pairs)];
                string[] wanted = separate ? files : names;
                var queue = new PlayQueue(new AppConfiguration { PlayOrder = PlayOrders.ShuffleFolder });
                queue.SetPlaylist(files);
                _ = PlayQueue.Collect(files);
                long before = GC.GetAllocatedBytesForCurrentThread();
                var collected = PlayQueue.Collect(files);
                queue.SetPlaylist(collected);
                long bytes = GC.GetAllocatedBytesForCurrentThread() - before;
                Console.WriteLine($"          {pairs} aliases and 1024 neighbours, drop and selection: {bytes:N0} bytes");
                if (bytes >= 128 * 1024 || !collected.SequenceEqual(wanted) || !queue.Playlist.SequenceEqual(wanted))
                    return false;
            }
            return true;
        });

        r.Check("a bounded drop stops at its last distinct path even across duplicate batches", () =>
        {
            string dir = Directory.CreateDirectory(Path.Combine(env.Scratch, "bounded-drop")).FullName;
            // Both spellings are offline, so neither can be discarded.
            // The first comparison switches to batched reads with one
            // playlist slot left. Repeating b must not consume that slot.
            string a = Path.Combine(dir, "A.sid"), b = Path.Combine(dir, "A.SID"), c = Path.Combine(dir, "C.sid");
            IEnumerable<string> Stream()
            {
                yield return a;
                yield return Path.Combine(dir, ".", "A.sid");
                yield return a;
                yield return b;
                yield return b;
                yield return c;
                throw new InvalidOperationException("Read beyond the third distinct path.");
            }
            return Paths.UniqueFiles(Stream(), 3).SequenceEqual([a, b, c]);
        });

        r.Check("a folder drop avoids directory links and still finds ordinary subfolders", () =>
        {
            string root = Directory.CreateDirectory(Path.Combine(env.Scratch, "playlist-tree")).FullName;
            string nested = Directory.CreateDirectory(Path.Combine(root, "sub")).FullName;
            string outside = Directory.CreateDirectory(Path.Combine(env.Scratch, "playlist-outside")).FullName;
            string file = Path.Combine(nested, "part.SID");
            File.WriteAllBytes(file, []);
            File.WriteAllBytes(Path.Combine(outside, "unrelated.sid"), []);
            try { Directory.CreateSymbolicLink(Path.Combine(root, "linked"), outside); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or PlatformNotSupportedException)
            {
                // Some Windows installations require elevated rights to create links.
                Console.WriteLine("          directory link unavailable, checking ordinary recursion and duplicates");
            }
            return PlayQueue.Collect([root, nested]).SequenceEqual([file]);
        }, "the nested SID once, no tunes from a linked folder");

        r.Check("an unchanged playlist preserves the current shuffled round", () =>
        {
            string[] tunes = [.. new[] { "A.sid", "B.sid", "C.sid", "D.sid" }.Select(name => Path.Combine(env.Scratch, name))];
            for (int seed = 0; seed < 100; seed++)
            {
                var queue = new PlayQueue(new AppConfiguration { PlayOrder = PlayOrders.ShuffleFolder }) { Dice = new Random(seed) };
                queue.SetPlaylist(tunes);
                queue.Loaded(tunes[0]);
                string second = queue.After(tunes[0]).First();
                queue.Loaded(second);
                string[] left = [.. tunes.Skip(1).Where(t => t != second)];
                queue.SetPlaylist([.. tunes]);
                queue.Loaded(left[0]);
                if (queue.After(left[0]).First() != left[1])
                    return false;
            }
            return true;
        }, "for 100 seeds, picking the third favourite by hand leaves the fourth one to play");

        r.Check("manual picks before the first shuffle count and each failed neighbour is offered only once", () =>
        {
            (_, string[] tunes) = Fixtures.ShortTuneCollection(env.Scratch, "early-picks", ["A.sid", "B.sid", "C.sid", "D.sid"], 1, "0:01");
            foreach (bool playlist in new[] { false, true })
            for (int seed = 0; seed < 16; seed++)
            {
                var q = new PlayQueue(new AppConfiguration { PlayOrder = PlayOrders.ShuffleFolder }) { Dice = new Random(seed) };
                if (playlist)
                    q.SetPlaylist(tunes);
                q.Loaded(tunes[0]);
                q.Loaded(tunes[1]);
                string third = q.After(tunes[1]).First();
                q.Loaded(third);
                string fourth = q.After(third).First();
                if (!new HashSet<string>(tunes[2..]).SetEquals([third, fourth]))
                    return false;
                q.SetPlaylist(tunes[..2]);
                q.Loaded(tunes[0]);
                if (!q.After(tunes[0]).Take(20).SequenceEqual([tunes[1]]))
                    return false;
            }
            return true;
        }, "A and B are followed by C and D in either order; a failing neighbour is tried just once");

        r.Check("alternate spellings preserve a playlist round and the HVSC shuffle history", () =>
        {
            (string root, string[] tunes) = Fixtures.ShortTuneCollection(env.Scratch, "shuffle-alias", ["A.sid", "B.sid", "C.sid", "D.sid"], 1, "0:01");
            string dir = Path.GetDirectoryName(tunes[0])!;
            string lower = Path.Combine(dir, "a.sid");
            string alias = File.Exists(lower) ? lower : Path.Combine(dir, ".", "A.sid");
            for (int seed = 0; seed < 16; seed++)
            {
                var q = new PlayQueue(new AppConfiguration { PlayOrder = PlayOrders.ShuffleFolder }) { Dice = new Random(seed) };
                q.SetPlaylist(tunes);
                q.Loaded(tunes[0]);
                string second = q.After(tunes[0]).First();
                q.Loaded(second);
                string[] left = [.. tunes.Skip(1).Where(t => t != second)];
                q.SetPlaylist([alias, .. tunes[1..]]);
                q.Loaded(left[0]);
                if (q.After(left[0]).First() != left[1])
                    return false;
                var whole = new PlayQueue(new AppConfiguration { PlayOrder = PlayOrders.ShuffleHvsc, HvscRootFolder = root })
                    { Dice = new Random(seed) };
                whole.Loaded(alias);
                if (!tunes.Skip(1).Contains(whole.After(alias).First()))
                    return false;
                foreach (string file in tunes.Skip(1))
                    whole.Loaded(file);
                if (whole.After(tunes[^1]).First() != tunes[0])
                    return false;
            }
            return true;
        }, "same playlist despite another spelling; a small collection resumes with the least recently heard tune");

        r.Check("favourites and history repair duplicate and invalid paths without discarding offline tunes", () =>
        {
            string dir = Directory.CreateDirectory(Path.Combine(env.Scratch, "library-paths")).FullName;
            string file = Path.Combine(dir, "library.json"), sid = Path.Combine(dir, "A.sid");
            File.WriteAllBytes(sid, Fixtures.SilentPsid());
            string alias = Path.Combine(dir, "a.sid");
            if (!File.Exists(alias))
                alias = Path.Combine(dir, ".", "A.sid");
            LibraryTune first = new(sid, "First", "T"), missing = new(Path.Combine(dir, "missing.sid"), "Offline", "");
            LibraryTune[] entries = [first, first with { Path = alias }, first with { Path = "invalid\0.sid" }, missing];
            File.WriteAllText(file, JsonSerializer.Serialize(new { Favourites = entries, Recent = entries }));
            var library = new UserLibrary(file);
            if (!library.Favourites.SequenceEqual([first, missing]) || !library.Recent.SequenceEqual([first, missing])
                || !Paths.UniqueFiles(entries.Select(entry => entry.Path)).SequenceEqual([sid, missing.Path]))
                return false;
            library.Played(first);
            return !library.ToggleFavourite(first) && !library.IsFavourite(sid)
                && new UserLibrary(file).Favourites.SequenceEqual([missing]) && library.Recent.SequenceEqual([first, missing]);
        }, "one click removes the star and the other items can still be opened");

        r.Check("filtering favourites formats only hits and keeps the displayed search semantics", () =>
        {
            string file = Path.Combine(env.Scratch, "listed.json");
            LibraryTune[] favourites = [.. Enumerable.Range(0, 1000)
                .Select(i => new LibraryTune($"Group {i % 5}/Track_{i:D4}.sid", $"Track {i:D4}", $"Müller {i % 50}"))];
            File.WriteAllText(file, JsonSerializer.Serialize(new { Favourites = favourites, Recent = favourites[..100] }));
            var library = new UserLibrary(file);
            string[] rows = [.. favourites.Select(t => $"* {t.Title} - {t.Author}  {t.Path}"),
                .. favourites.Take(100).Select(t => $"  {t.Title} - {t.Author}  {t.Path}")];
            foreach (string query in new[] { "", "* 0030", "-", "track_0002 MÜLLER", "4 0099", "track 0483" })
            {
                var filter = new WordFilter(query);
                if (!SearchScreen.Search(library, query).Entries.Select(entry => entry.Text).SequenceEqual(rows.Where(row => filter.Matches(row))))
                    return false;
            }
            if (SearchScreen.Search(library, "absent").Entries.Single().Kind != FileBrowser.EntryKind.Notice)
                return false;
            long start = GC.GetAllocatedBytesForCurrentThread();
            var result = SearchScreen.Search(library, "track 0483");
            long allocated = GC.GetAllocatedBytesForCurrentThread() - start;
            return result.Entries.Count == 1 && allocated < 16 * 1024;
        }, "same order, accents, separator, star and multi-field matches; a selective search allocates under 16 KB");

        r.Check("terminal filters edit whole Unicode characters", () =>
        {
            var input = new SearchScreen.TextInput();
            const string text = "abc";
            return input.Append(text, '\ud83c') == text && input.Append(text, '\udfb5') == "abc\U0001F3B5"
                && input.Backspace("abc\U0001F3B5") == text && input.Backspace("abce\u0301") == text
                && input.Append(text, '\udfb5') == text && input.Append(text, '\ud83c') == text
                && input.Backspace(text) == text && input.Append(text, 'x') == "abcx";
        }, "input waits for the second code unit and Backspace removes the whole text element");

        r.Check("two open libraries refresh external edits and keep the intent of the displayed star", () =>
        {
            string file = Path.Combine(env.Scratch, "refresh-library", "library.json");
            var first = new UserLibrary(file);
            var second = new UserLibrary(file);
            LibraryTune tune = new("A.sid", "A", "B");
            int initial = first.Version;
            if (!second.ToggleFavourite(tune) || first.Version == initial || !first.IsFavourite(tune.Path))
                return false;
            second.Played(tune);
            if (!first.Recent.SequenceEqual([tune]) || second.ToggleFavourite(tune))
                return false;
            // Another player already removed the star that is still shown here.
            if (first.ToggleFavourite(tune) || second.Favourites.Count != 0)
                return false;
            if (!second.ToggleFavourite(tune) || !first.ToggleFavourite(tune) || first.Favourites.Count != 1)
                return false;
            File.WriteAllText(file, "{\"Favourites\":[{\"Path\":\"A.sid\"},null,{\"Path\":\" \"}],\"Recent\":[{\"Path\":\"B.sid\",\"Title\":null}]}");
            return first.Favourites.Single() == new LibraryTune("A.sid", "", "")
                && first.Recent.Single() == new LibraryTune("B.sid", "", "");
        }, "external changes are visible, clicks made on stale views agree and missing title or author is safe");

        r.Check("terminal hits retain the selected path when indexing changes the order", () =>
        {
            var a = new FileBrowser.Entry(FileBrowser.EntryKind.Sid, "First", "/A.sid");
            var b = new FileBrowser.Entry(FileBrowser.EntryKind.Sid, "Second", "/B.sid");
            var missing = SearchScreen.Search((HvscSearch?)null, "b");
            return SearchScreen.KeepSelection(b, [b with { Text = "With title" }, a]) == 0
                && SearchScreen.KeepSelection(a, [b]) == -1
                && SearchScreen.KeepSelection(null, [a]) == -1
                && SearchScreen.KeepSelection(a, missing.Entries) == -1 && !missing.Refresh;
        }, "retain B by path and require a new selection if the hit or collection disappears");

        r.Check("narrow terminal rows always fit even with long timing and song count fields", () =>
        {
            foreach (int width in new[] { 59, 60, 61, 62, 80 })
            foreach (int songs in new[] { 1, 256, 65535 })
            foreach (int minutes in new[] { 12, 1000, 100000 })
            {
                var details = new TuneDetails("Title", "Author", "1985", songs, TimeSpan.FromMinutes(minutes), true);
                string row = FileBrowser.TuneLine("[SID] T.sid", details, width);
                if (TextColumns.Width(row) > width || !row.StartsWith("[SID] T.sid", StringComparison.Ordinal))
                    return false;
            }
            return true;
        }, "a 60-column listing can omit credits and shorten the facts without a negative padding count");

        r.Check("manually selecting a tune takes it out of the shuffled round", () =>
        {
            foreach (int count in new[] { 3, 4 })
            {
                string[] files = ["A.sid", "B.sid", "C.sid", "D.sid"];
                (_, string[] tunes) = Fixtures.ShortTuneCollection(env.Scratch, $"shuffle-pick-{count}", files[..count], 1, "0:01");
                foreach (bool playlist in new[] { false, true })
                for (int seed = 0; seed < 16; seed++)
                {
                    var queue = new PlayQueue(new AppConfiguration { PlayOrder = PlayOrders.ShuffleFolder }) { Dice = new Random(seed) };
                    if (playlist)
                        queue.SetPlaylist(tunes);
                    queue.Loaded(tunes[0]);
                    string drawn = queue.After(tunes[0]).First();
                    queue.Loaded(drawn);
                    string[] rest = [.. tunes.Where(file => file != tunes[0] && file != drawn)];
                    queue.Loaded(rest[0]);
                    string next = queue.After(rest[0]).First();
                    if (rest.Length == 1 ? next == rest[0] : next != rest[1])
                        return false;
                }
            }
            return true;
        }, "in a folder or playlist, play the remaining tune or start a new round excluding the current one");

        r.Check("changing chip count keeps deliberate mutes and releases a vanished solo", () =>
        {
            var two = new VoiceSet(2, 0);
            return new VoiceSet(2, 0x11).WithChips(1) == new VoiceSet(1, 1)
                && new VoiceSet(2, 0xff).WithChips(1) == new VoiceSet(1, 0xf)
                && new VoiceSet(1, 3).WithChips(2) == new VoiceSet(2, 3)
                && two.Solo(new Voice(0, 1)).WithChips(1).IsSolo(new Voice(0, 1))
                && two.Solo(new Voice(1, 3)).WithChips(1) == new VoiceSet(1, 0);
        }, "mute bits stay on their chip, all-muted stays muted and only a removed solo restores the other voices");

        r.Check("a render that ends on its own is reported once, naming the WAV when there is one", () =>
        {
            AudioCacheInfo rendering = AudioCacheInfo.Empty with { Enabled = true, Rendering = true };
            var watcher = new CacheRenderWatcher();

            // Every ending is seen twice. The main loop observes on every refresh,
            // so a watcher that reported the same ending again would put "WAV
            // written" back over whatever the status said next, every half second.
            (string? First, Exception? FirstFailure, bool Quiet) Twice(AudioCacheInfo before, AudioCacheInfo after)
            {
                watcher.Reset(before);
                string? first = watcher.Observe(after, out Exception? firstFailure);
                string? second = watcher.Observe(after, out Exception? secondFailure);
                return (first, firstFailure, second is null && secondFailure is null);
            }

            var memory = Twice(rendering, rendering with { Rendering = false, Complete = true });
            var wav = Twice(rendering with { WavPath = "/tmp/x.wav" }, rendering with { Rendering = false, Complete = true, WavPath = "/tmp/x.wav" });
            var failed = Twice(rendering, rendering with { Rendering = false, LastResult = -96, LastError = "disk full" });
            var cancelled = Twice(rendering, rendering with { Rendering = false, LastResult = 1 });

            // Exporting a cache that is already complete keeps it complete whatever
            // happens to the file, so a failed or cancelled export must not read as
            // written. A render whose WAV write fails or is cancelled ends the same way.
            var exportFailed = Twice(rendering with { Complete = true }, rendering with { Rendering = false, Complete = true, LastResult = -96, LastError = "disk full" });
            var exportCancelled = Twice(rendering, rendering with { Rendering = false, Complete = true, LastResult = 1 });

            // A prerender finishing in the background is not news: its message
            // replaced why the tune had changed, half a minute after the change.
            return new[] { memory, wav, failed, cancelled, exportFailed, exportCancelled }.All(ending => ending.Quiet)
                && memory.First is null && memory.FirstFailure is null
                && wav.First is not null && wav.First.StartsWith("WAV written: /tmp/x.wav", StringComparison.Ordinal)
                && failed.First is null && failed.FirstFailure?.Message == "disk full"
                && cancelled.First == "PCM/WAV render cancelled."
                && exportFailed.First is null && exportFailed.FirstFailure?.Message == "disk full"
                && exportCancelled.First == "PCM/WAV render cancelled.";
        }, "a WAV written, a failure and a cancel each reported once and never again, a memory-only completion not at all, failed and cancelled exports not as written");

        r.Check("a settings save that cannot replace settings.json leaves no temporary file behind", () =>
        {
            // No later save reuses a temporary that a failed move left behind.
            string dir = Directory.CreateTempSubdirectory("sidfp-save-").FullName;
            string? previous = Environment.GetEnvironmentVariable(AppConfigStore.ConfigDirectoryVariable);
            Environment.SetEnvironmentVariable(AppConfigStore.ConfigDirectoryVariable, dir);
            try
            {
                // A folder in its place makes the replace fail everywhere; a
                // read-only file would only on Windows.
                Directory.CreateDirectory(AppConfigStore.ConfigPath);
                bool failed = false;
                try
                {
                    AppConfigStore.Save(new AppConfiguration());
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    failed = true;
                }
                return failed && !Directory.EnumerateFiles(dir, "*.tmp").Any();
            }
            finally
            {
                Environment.SetEnvironmentVariable(AppConfigStore.ConfigDirectoryVariable, previous);
                try { Directory.Delete(dir, recursive: true); } catch (IOException) { }
            }
        }, "the save throws, and the folder holds no *.tmp file");

        r.Check("overlapping saves in one process keep separate temporary files", () =>
        {
            string path = Path.Combine(env.Scratch, "overlap", "index.bin");
            AtomicFile.Write(path, stream =>
            {
                stream.WriteByte(1);
                AtomicFile.Write(path, other => other.WriteByte(2));
                stream.WriteByte(3);
            });
            return File.ReadAllBytes(path).AsSpan().SequenceEqual(new byte[] { 1, 3 })
                && !Directory.EnumerateFiles(Path.GetDirectoryName(path)!, "*.tmp").Any();
        }, "the last completed write is intact and no temporary file remains");

        r.Check("dialog text wraps at spaces, splits words longer than a line, and expands tabs", () =>
        {
            List<string> wrapped = SidMe.Tui.TextDialog.WrapLines(["alpha beta gamma", "", "x\tyyyyyyyyyyyy", "a\tb"], 11);
            return wrapped.SequenceEqual(["alpha beta", "gamma", "", "x", "yyyyyyyyyyy", "y", "a    b"]);
        }, "[alpha beta] [gamma] [] [x] [yyyyyyyyyyy] [y] [a    b]: a tab is four spaces");

        r.Check("the SID and folder pickers keep their different keys", () =>
        {
            var sid = FileBrowser.BrowseMode.Sid();
            var folder = FileBrowser.BrowseMode.Folder("t", allowClear: true);
            var noClear = FileBrowser.BrowseMode.Folder("t", allowClear: false);
            string here = Path.GetTempPath();
            var dir = new FileBrowser.Entry(FileBrowser.EntryKind.Directory, "d", Path.Combine(here, "d"));
            var notice = new FileBrowser.Entry(FileBrowser.EntryKind.Notice, "<cannot read>", here);
            var ok = new FileBrowser.Entry(FileBrowser.EntryKind.UseCurrent, "use", here);
            var clear = new FileBrowser.Entry(FileBrowser.EntryKind.Clear, "clear", string.Empty);

            static FileBrowser.BrowseAction A(ConsoleKey k, FileBrowser.Entry e, FileBrowser.BrowseMode m, string c) => FileBrowser.Activate(k, e, m, c);
            var stay = new FileBrowser.BrowseAction(FileBrowser.ActionKind.Stay);

            return A(ConsoleKey.Spacebar, dir, sid, here) == stay
                && A(ConsoleKey.S, dir, sid, here) == stay
                && A(ConsoleKey.C, dir, sid, here) == stay
                && A(ConsoleKey.C, dir, noClear, here) == stay
                && A(ConsoleKey.C, dir, folder, here) == new FileBrowser.BrowseAction(FileBrowser.ActionKind.Return, string.Empty)
                && A(ConsoleKey.Enter, dir, folder, here) == new FileBrowser.BrowseAction(FileBrowser.ActionKind.Navigate, dir.Path)
                && A(ConsoleKey.Spacebar, dir, folder, here) == new FileBrowser.BrowseAction(FileBrowser.ActionKind.Return, dir.Path)
                && A(ConsoleKey.Enter, ok, folder, here) == new FileBrowser.BrowseAction(FileBrowser.ActionKind.Return, here)
                && A(ConsoleKey.Enter, clear, folder, here) == new FileBrowser.BrowseAction(FileBrowser.ActionKind.Return, string.Empty)
                && A(ConsoleKey.Spacebar, notice, folder, here) == stay
                && A(ConsoleKey.Enter, notice, sid, here) == stay
                && A(ConsoleKey.Escape, dir, sid, here) == new FileBrowser.BrowseAction(FileBrowser.ActionKind.Return, null);
        }, "Space, S and C only in folder mode (C only when clearing is allowed); an unreadable-folder notice does nothing");

        r.Check("the SID browser lists .sid files in any letter case", () =>
        {
            // Two exact-case globs missed "Tune.Sid" on case-sensitive file systems.
            string dir = Directory.CreateTempSubdirectory("sidfp-browse-").FullName;
            try
            {
                foreach (string name in new[] { "a.sid", "b.SID", "c.Sid", "d.txt" })
                    File.WriteAllBytes(Path.Combine(dir, name), []);

                var listed = FileBrowser.BuildEntries(dir, FileBrowser.BrowseMode.Sid())
                    .Where(e => e.Kind == FileBrowser.EntryKind.Sid)
                    .Select(e => e.Text)
                    .ToList();
                return listed.SequenceEqual(["a.sid", "b.SID", "c.Sid"]);
            }
            finally
            {
                try { Directory.Delete(dir, recursive: true); } catch { /* best effort */ }
            }
        }, "a.sid, b.SID and c.Sid are listed once each, d.txt is not");

        r.Check("the browser filters a folder by every word typed, in any order and case, and starts on a given entry", () =>
        {
            // A folder of 1,298 tunes took about 60 PgDn presses to cross, and the
            // highlight always started at the top, never on the tune playing.
            string dir = Directory.CreateTempSubdirectory("sidfp-filter-").FullName;
            try
            {
                Directory.CreateDirectory(Path.Combine(dir, "Last_Ninja_Remix"));
                foreach (string name in new[] { "Last_Ninja_2.sid", "Commando.sid", "Ninja_Spirit.SID", "notes.txt" })
                    File.WriteAllBytes(Path.Combine(dir, name), []);

                List<FileBrowser.Entry> all = FileBrowser.BuildEntries(dir, FileBrowser.BrowseMode.Sid());
                static string[] Names(IEnumerable<FileBrowser.Entry> list) => list.Select(e => e.Text).ToArray();
                List<FileBrowser.Entry> lastNinja = FileBrowser.Filter(all, "ninja LAST");
                List<FileBrowser.Entry> everything = FileBrowser.Filter(all, "");
                List<FileBrowser.Entry> none = FileBrowser.Filter(all, "hubbard");
                List<FileBrowser.Entry> byAuthor = FileBrowser.Filter(all, "hubbard", file => Path.GetFileName(file) == "Commando.sid"
                    ? new SidMe.Hvsc.TuneDetails("Commando", "Rob Hubbard", "1985 Elite", 1, null, false) : null);
                string line = FileBrowser.FilterLine("ninja LAST", lastNinja, all);

                int onTune = FileBrowser.HighlightIndex(all, Path.Combine(dir, "Commando.sid"));
                int otherCase = FileBrowser.HighlightIndex(all, Path.Combine(dir, "COMMANDO.SID"));
                int onFolder = FileBrowser.HighlightIndex(all, Path.Combine(dir, "Last_Ninja_Remix"));
                int missing = FileBrowser.HighlightIndex(all, Path.Combine(dir, "gone.sid"));
                Console.WriteLine($"          {line}");
                return Names(lastNinja).SequenceEqual(["Last_Ninja_Remix", "Last_Ninja_2.sid"])
                    && Names(everything).SequenceEqual(["Last_Ninja_Remix", "Commando.sid", "Last_Ninja_2.sid", "Ninja_Spirit.SID"])
                    && Names(byAuthor).SequenceEqual(["Commando.sid"])
                    && none.Count == 1 && none[0].Kind == FileBrowser.EntryKind.Notice
                    && line.Contains("2 of 4", StringComparison.Ordinal)
                    && all[onTune].Text == "Commando.sid" && otherCase == onTune
                    && all[onFolder].Text == "Last_Ninja_Remix" && missing == 0;
            }
            finally
            {
                try { Directory.Delete(dir, recursive: true); } catch { /* best effort */ }
            }
        }, "\"ninja LAST\" finds the folder and Last_Ninja_2.sid, no fixed entries or drives while filtering, the highlight lands on the tune in any case");

        r.Check("the command line names a tune to play, a folder to browse, or nothing, and refuses what makes no sense", () =>
        {
            // Program.cs never read its arguments: "Open with", a file association and
            // a .sid dropped on the executable all opened an empty player.
            string dir = Path.Combine(env.Scratch, "args");
            Directory.CreateDirectory(dir);
            string tune = Path.Combine(dir, "Commando.sid");
            File.WriteAllBytes(tune, []);

            static string Show(StartRequest request) => request switch
            {
                StartRequest.PlayFile f => $"play {Path.GetFileName(f.Path)} {f.Subtune}",
                StartRequest.BrowseFolder b => $"browse {Path.GetFileName(b.Path)}",
                StartRequest.ShowUsage u => $"usage {u.Problem}",
                _ => request.GetType().Name,
            };
            string[] got =
            [
                Show(StartupArgs.Parse([], dir)),
                Show(StartupArgs.Parse(["--no-resume"], dir)),
                Show(StartupArgs.Parse([tune], dir)),
                Show(StartupArgs.Parse(["Commando.sid", "--subtune", "3"], dir)),
                Show(StartupArgs.Parse([dir], env.Scratch)),
                Show(StartupArgs.Parse(["--help"], dir)),
                Show(StartupArgs.Parse(["--subtune", "0", tune], dir)),
                Show(StartupArgs.Parse(["--subtune", "2"], dir)),
                Show(StartupArgs.Parse(["--subtune", "2", dir], dir)),
                Show(StartupArgs.Parse(["--bogus"], dir)),
                Show(StartupArgs.Parse([tune, tune], dir)),
                Show(StartupArgs.Parse(["missing.sid"], dir)),
            ];
            got.ToList().ForEach(g => Console.WriteLine($"          {g}"));
            return got.SequenceEqual(
            [
                "Resume", "Nothing", "play Commando.sid 0", "play Commando.sid 3", "browse args", "usage ",
                "usage --subtune takes a number from 1.", "usage --subtune needs a file.", "usage --subtune needs a file, not a folder.",
                "usage Unknown option --bogus.", "usage Give at most one file or folder.", "usage Not found: missing.sid",
            ]);
        }, "resume by default, --no-resume, a file (relative too) at a subtune, a folder, --help, and each mistake named");

        r.Check("the HVSC search finds any words in any order, file names first, and is rebuilt when the database changes", () =>
        {
            // 61,157 tunes, and reaching one meant knowing the composer's folder.
            string[] paths =
            [
                "/DEMOS/A-F/Commando_Tribute.sid",
                "/MUSICIANS/H/Hubbard_Rob/Commando.sid",
                "/MUSICIANS/H/Hubbard_Rob/Delta.sid",
                "/MUSICIANS/C/Commando_Fans/Hubbard_Rob_Medley.sid",
            ];
            var list = new HvscPathList(paths);
            (List<string> delta, int deltaTotal) = list.Find("DELTA hubbard", 10);
            (List<string> commando, int commandoTotal) = list.Find("commando", 10);
            (List<string> capped, int cappedTotal) = list.Find("", 2);
            (List<string> none, _) = list.Find("nothing here", 10);

            // Through the real index, from a Songlengths.md5 that then changes.
            (string root, string[] _) = Fixtures.ShortTuneCollection(env.Scratch, "search", ["A.sid", "B.sid"], songs: 1, length: "0:30");
            string database = Path.Combine(root, "DOCUMENTS", "Songlengths.md5");
            HvscPathList first = HvscDatabaseIndex.GetPathList(database);
            bool same = ReferenceEquals(first, HvscDatabaseIndex.GetPathList(database)) && HvscDatabaseIndex.PathListIsBuilt(database);
            string text = File.ReadAllText(database);
            File.WriteAllText(database, text + "; /MUSICIANS/T/C.sid\n0123456789abcdef0123456789abcdef=0:30\n");
            File.SetLastWriteTimeUtc(database, DateTime.UtcNow.AddSeconds(5));
            HvscPathList second = HvscDatabaseIndex.GetPathList(database);
            (List<string> c, _) = second.Find("/C.sid", 10);
            using var search = new HvscSearch(root, database, stilPath: null);
            var (entries, count, refresh) = SearchScreen.Search(search, "T/B");
            var (noEntries, noCount, noRefresh) = SearchScreen.Search(search, "zzz");

            Console.WriteLine($"          {string.Join(", ", commando)}");
            Console.WriteLine($"          {count} / {noCount}");
            return delta.SequenceEqual(["/MUSICIANS/H/Hubbard_Rob/Delta.sid"]) && deltaTotal == 1
                && commando.SequenceEqual([paths[0], paths[1], paths[3]]) && commandoTotal == 3
                && capped.Count == 2 && cappedTotal == 4 && none.Count == 0
                && same && first.Count == 2 && second.Count == 3 && c.SequenceEqual(["/MUSICIANS/T/C.sid"])
                && refresh && noRefresh && entries.Count == 1 && entries[0].Path == "/MUSICIANS/T/B.sid" && count == "1 tune matches (names only so far, reading titles: " + 0.0.ToString("P0") + ")"
                && noEntries.Count == 1 && noEntries[0].Kind == FileBrowser.EntryKind.Notice && noCount.StartsWith("0 tunes match (");
        }, "\"DELTA hubbard\" finds Delta.sid; name matches come before folder matches; the count is capped; a changed database is read again");

        r.Check("a path-only answer still requests a refresh if indexing finishes before display", () =>
        {
            (string root, _) = Fixtures.ShortTuneCollection(env.Scratch, "search-refresh", ["One.sid"], 1, "0:10");
            using var search = new HvscSearch(root, Path.Combine(root, "DOCUMENTS", "Songlengths.md5"), null);
            var first = search.Find("load:$1000", 10);
            search.Prepare().GetAwaiter().GetResult();
            var final = search.Find("load:$1000", 10);
            return first.Refresh && first.Total == 0 && first.Note.Contains("reading titles", StringComparison.Ordinal)
                && !final.Refresh && final.Total == 1 && final.Note.Length == 0;
        }, "the first result still carries its own progress, and the second uses the technical index");

        r.Check("the full search finds title, author, year and STIL text, Roman numbers and a typing error, and comes back from its cache", () =>
        {
            static byte[] Tune(string title, string author, string released)
            {
                byte[] tune = Fixtures.SilentPsid(1);
                System.Text.Encoding.Latin1.GetBytes(title).CopyTo(tune, 0x16);
                System.Text.Encoding.Latin1.GetBytes(author).CopyTo(tune, 0x36);
                System.Text.Encoding.Latin1.GetBytes(released).CopyTo(tune, 0x56);
                return tune;
            }
            (string root, string[] tunes) = Fixtures.ShortTuneCollection(env.Scratch, "index", ["Aa.sid", "Bb.sid", "Cc.sid"], songs: 1, length: "0:30", i => i switch
            {
                0 => Tune("Turrican II", "Markus Siebold", "1991 Rainbow Arts"),
                1 => Tune("Commando", "Rob Hubbard", "1985 Elite"),
                _ => Tune("F\u00FCr Elise", "Someone", "198? Nobody"),
            });
            string database = Path.Combine(root, "DOCUMENTS", "Songlengths.md5"), stil = Path.Combine(root, "DOCUMENTS", "STIL.txt"), cache = Path.Combine(root, "index.bin");
            File.WriteAllText(stil, "### /MUSICIANS ###\n\n/MUSICIANS/T/Cc.sid\n ARTIST: Ludwig van Beethoven\n\n/MUSICIANS/T/\nCOMMENT: folderword\n");
            TuneIndex Load() => TuneIndex.Load(root, database, stil, null, CancellationToken.None, cache);

            string Found(TuneIndex index, string query) => string.Concat(index.Find(query, 10).Shown.Select(tune => tune.Path[^5]));
            (string Query, string Expected)[] cases =
            [
                ("turrican 2", "a"), ("turrican ii", "a"), ("hubbard commando", "b"), ("author:hubbard", "b"), ("title:hubbard", ""),
                ("year:1985", "b"), ("1984-1989", "b"), ("1985", "b"), ("1985-1995", "ab"), ("stil:beethoven", "c"), ("beethoven", "c"), ("fur elise", "c"), ("F\u00DCR", "c"),
                ("comando", "b"), ("hubbrad", "b"), ("folderword", ""), ("zzzz", ""), ("musicians", "abc"),
            ];
            bool ok = true;
            for (int round = 0; round < 2; round++)
            {
                TuneIndex index = Load();
                foreach ((string query, string expected) in cases)
                {
                    string found = Found(index, query);
                    if (found == expected)
                        continue;
                    ok = false;
                    Console.WriteLine($"          round {round}, \"{query}\": found \"{found}\", not \"{expected}\"");
                }
                if (round == 0)
                    File.Delete(tunes[1]);   // the second round knows its title from the cache alone
            }

            // What a download saves is read back, and what it did not know is read from the files.
            string saved = Path.Combine(root, "saved.bin");
            var archived = TuneIndex.ParseTune("/MUSICIANS/T/Aa.sid", File.ReadAllBytes(tunes[0])) with { Title = "Fromthearchive" };
            TuneIndex.Save(root, database, new Dictionary<string, FoundTune> { [archived.Path] = archived }, saved);
            TuneIndex after = TuneIndex.Load(root, database, stil, null, CancellationToken.None, saved);
            bool kept = Found(after, "fromthearchive") == "a" && Found(after, "beethoven") == "c" && Found(after, "title:elise") == "c";
            Console.WriteLine($"          saved by a download: {kept}");
            return ok && kept && File.Exists(cache);
        }, "every query finds its tunes, read from the files and again from the cache");

        r.Check("a limited search keeps the full count and the best matches in order, even after a spelling correction", () =>
        {
            string root = Directory.CreateDirectory(Path.Combine(env.Scratch, "ranked-search")).FullName;
            string database = Path.Combine(root, "Songlengths.md5"), stil = Path.Combine(root, "STIL.txt"), cache = Path.Combine(root, "index.bin");
            TuneFacts facts = TuneFacts.Parse(Fixtures.SilentPsid(2))!;
            // The strongest matches come last. F and E tie on title length,
            // and H has searchable text but no technical information.
            FoundTune[] tunes =
            [
                new("/A.sid", "Ambient", "", "1985", facts),
                new("/B.sid", "Theme", "", "1986 Delta", facts),
                new("/C.sid", "Score", "Delta", "1987", facts),
                new("/D.sid", "Delta Adventure", "", "1988", facts),
                new("/F.sid", "Delta Z", "", "1985", facts),
                new("/E.sid", "Delta A", "", "1989", facts),
                new("/G.sid", "Delta", "", "1990", facts),
                new("/H.sid", "Delta", "", "1987"),
                new("/I.sid", "Delta", "", "1987", facts with { Load = 0x2000 }),
                new("/J.sid", "Delta", "", "1987", facts with { Songs = 1 }),
            ];
            File.WriteAllLines(database, tunes.Select(tune => $"; {tune.Path}"));
            File.WriteAllText(stil, "/A.sid\nCOMMENT: Delta\n/D.sid\nCOMMENT: Remix\n/E.sid\nCOMMENT: Remix\n");
            TuneIndex.Save(root, database, tunes.ToDictionary(tune => tune.Path), cache);
            TuneIndex index = TuneIndex.Load(root, database, stil, null, CancellationToken.None, cache);

            const string filters = "load:$1000 songs:2 1985-1989";
            (string Query, string Expected)[] cases =
            [
                ("", "ABCDFEGHIJ"), ("year:1987 size:", "CHIJ"), (filters, "ABCDFE"),
                ("delta", "GHIJFEDCBA"), ($"delta {filters}", "FEDCBA"),
                ($"delat {filters}", "FEDC"), ($"title:delat stil:remix {filters}", "DE"),
            ];
            foreach ((string query, string expected) in cases)
            {
                foreach (int max in new[] { 0, 1, 2, 4, tunes.Length })
                {
                    var (shown, total) = index.Find(query, max);
                    if (total == expected.Length && shown.Select(tune => tune.Path[1]).SequenceEqual(expected.Take(max)))
                        continue;
                    Console.WriteLine($"          \"{query}\", limit {max}, got {string.Concat(shown.Select(tune => tune.Path[1]))} of {total}, expected a prefix of {expected}");
                    return false;
                }
            }
            return true;
        }, "catalogue order for filters alone, shortest titles first with stable ties, then author, release and STIL");

        r.Check("a second damaged library never replaces an existing backup", () =>
        {
            string dir = Directory.CreateDirectory(Path.Combine(env.Scratch, "library-recovery")).FullName;
            string file = Path.Combine(dir, "library.json");
            File.WriteAllText(file + ".bad", "first");
            File.WriteAllText(file, "second");
            var library = new UserLibrary(file);
            if (library.Favourites.Count != 0 || File.Exists(file) || File.ReadAllText(file + ".bad") != "first")
                return false;
            // On Windows a wildcard ending in ".*" also matches the unsuffixed backup.
            string second = Directory.EnumerateFiles(dir).Single(f => f.StartsWith(file + ".bad.", StringComparison.Ordinal));
            return File.ReadAllText(second) == "second";
        }, "both originals are available for recovery");

        r.Check("favourites and recent tunes are kept, shared between two players, and a damaged file is set aside", () =>
        {
            string file = Path.Combine(env.Scratch, "library", "library.json");
            var one = new UserLibrary(file);
            var two = new UserLibrary(file);
            LibraryTune a = new(Path.Combine(env.Scratch, "a.sid"), "A", "X"), b = new(Path.Combine(env.Scratch, "b.sid"), "B", "Y");
            bool added = one.ToggleFavourite(a) && two.ToggleFavourite(b);
            one.Played(a);
            two.Played(b);
            two.Played(a);
            var three = new UserLibrary(file);
            bool shared = three.Favourites.SequenceEqual([a, b]) && three.Recent.SequenceEqual([a, b]) && three.IsFavourite(a.Path);
            bool removed = !three.ToggleFavourite(a) && three.Favourites.SequenceEqual([b]);
            File.WriteAllText(file, "{ broken");
            var four = new UserLibrary(file);
            bool aside = four.Favourites.Count == 0 && File.Exists(file + ".bad") && four.ToggleFavourite(a);
            return added && shared && removed && aside;
        }, "both marked and both heard, the latest first; one unmarked; the damaged file renamed to .bad");

        r.Check("two players can change their shared library at once without losing entries", () =>
        {
            string path = Path.Combine(env.Scratch, "shared", "library.json");
            using var start = new Barrier(2);
            void Add(string prefix)
            {
                var library = new UserLibrary(path);
                if (!start.SignalAndWait(TimeSpan.FromSeconds(10)))
                    throw new TimeoutException("The other library writer did not start.");
                for (int i = 0; i < 5; i++)
                {
                    var item = new LibraryTune($"{prefix}-{i}.sid", prefix, "");
                    library.ToggleFavourite(item);
                    library.Played(item);
                }
            }
            Task.WaitAll(Task.Factory.StartNew(() => Add("GUI"), TaskCreationOptions.LongRunning),
                Task.Factory.StartNew(() => Add("TUI"), TaskCreationOptions.LongRunning));
            var saved = new UserLibrary(path);
            return saved.Favourites.Distinct().Count() == 10 && saved.Recent.Distinct().Count() == 10
                && saved.Favourites.All(saved.Recent.Contains);
        }, "all ten favourites and all ten recent tunes are present");

        r.Check("the music routine is recognised by signature, in the list's order, and the built-in list is there", () =>
        {
            var routines = new MusicRoutines("First_One 01 ?? 03 AND 05 06 END\n 77 88 END\nSecond 01 02 END\nCut 0A 0B\nBroken zz END",
                "First_One\n     NAME: Number One\n   AUTHOR: Someone\n  COMMENT: goes on\n           below\n\nSecond\n RELEASED: 1987\n");
            string? Id(params byte[] file) => routines.Identify(file)?.Id;
            MusicRoutine? one = routines.Identify([0, 0x77, 0x88]);
            return Id(1, 9, 3, 5, 5, 6) == "First_One" && Id(1, 2, 3, 5, 6) == "First_One" && Id(5, 6, 1, 2, 3) == "Second"
                && Id(1, 2) == "Second" && Id(0x0A, 0x0B) is null && Id() is null
                && one?.Describe() == "Number One - Someone" && one.About == "goes on below"
                && routines.Identify([1, 2])!.Describe() == "Second - 1987"
                && MusicRoutines.Default.Count > 700;
        }, "wildcard, gap, order, end of file; name, author and comment from the notes; over 700 routines built in");

        r.Check("the State row shows the subtune, once a tune has more than one", () =>
        {
            // N, P and auto-advance changed it, and no row an 80x24 window reaches said so.
            SidTuneInfo multi = SidTuneInfo.Empty with { Songs = 5, CurrentSong = 2 };
            SidTuneInfo single = SidTuneInfo.Empty with { Songs = 1, CurrentSong = 1 };
            return PlayerText.State(hasTune: true, playing: true, single, autoAdvance: true, hasLength: true, PlayOrders.ShuffleHvsc) == "Playing, auto-advance on, shuffle HVSC"
                && PlayerText.State(hasTune: true, playing: true, multi, autoAdvance: true, hasLength: true) == "Playing song 2/5, auto-advance on"
                && PlayerText.State(hasTune: true, playing: false, multi, autoAdvance: false, hasLength: false) == "Stopped/Paused song 2/5, auto-advance off"
                && PlayerText.State(hasTune: true, playing: true, single, autoAdvance: true, hasLength: true) == "Playing, auto-advance on"
                && PlayerText.State(hasTune: false, playing: false, SidTuneInfo.Empty, autoAdvance: true, hasLength: false) == "No tune, auto-advance on";
        }, "\"Playing song 2/5\" with five subtunes, nothing extra with one or none");

        r.Check("a path is found in a listing exactly before it is found in another letter case", () =>
        {
            string root = Path.GetFullPath(Path.Combine(env.Scratch, "index-of"));
            string[] listing = [Path.Combine(root, "A.sid"), Path.Combine(root, "a.sid"), Path.Combine(root, "b.sid")];
            return Paths.IndexOf(listing, Path.Combine(root, "a.sid")) == 1
                && Paths.IndexOf(listing, Path.Combine(root, "B.SID")) == 2
                && Paths.IndexOf(listing, Path.Combine(root, "c.sid")) == -1
                && Paths.IndexOf([null, "", Path.Combine(root, "b.sid")], Path.Combine(root, "b.sid")) == 2;
        }, "a.sid matches a.sid, not A.sid; B.SID falls back to b.sid; blank entries are skipped");

        r.Check("the message log keeps the last 200 messages, errors marked, a repeat as one entry", () =>
        {
            // The status had a single slot: a WAV path or an error from a minute ago
            // was gone with the next auto-advance.
            var status = new StatusLine();
            for (int i = 0; i < StatusLine.HistoryLimit + 50; i++)
                status.Set($"message {i}");
            status.Set($"message {StatusLine.HistoryLimit + 49}");
            status.Fail(new InvalidOperationException("boom"));
            status.Set(null);
            IReadOnlyList<StatusLine.Entry> log = status.History;
            return log.Count == StatusLine.HistoryLimit
                && log[0].Text == "message 51" && log[^2].Text == $"message {StatusLine.HistoryLimit + 49}"
                && log[^1] is { Text: "boom", IsError: true };
        }, "200 entries from message 51, the repeated last message once, the error last");

        r.Check("ROMs are found in any letter case, in priority order, and only at their exact size", () =>
        {
            // The old list probed exact spellings, so "Kernal.bin" was missed on Linux.
            string dir = Path.Combine(env.Scratch, "roms");
            Directory.CreateDirectory(dir);
            File.WriteAllBytes(Path.Combine(dir, "Kernal.bin"), new byte[8192]);
            File.WriteAllBytes(Path.Combine(dir, "KERNAL-901227-03.BIN"), Enumerable.Repeat((byte)1, 8192).ToArray());
            File.WriteAllBytes(Path.Combine(dir, "basic.ROM"), new byte[8191]);
            File.WriteAllBytes(Path.Combine(dir, "Chargen"), new byte[4096]);

            RomSet set = RomLocator.Locate(dir);
            bool ok = set.Kernal is { Length: 8192 } kernal && kernal[0] == 1   // the higher-priority name wins
                && set.Basic is null                                            // one byte short is not a ROM
                && set.Chargen is { Length: 4096 }
                && set.SourceDirectory == dir;

            // Where names differ only by case they are two files. A bad copy must not
            // hide the good one, whichever the directory lists first.
            if (ok && !OperatingSystem.IsWindows() && !OperatingSystem.IsMacOS())
            {
                string dupes = Path.Combine(env.Scratch, "roms-case");
                Directory.CreateDirectory(dupes);
                File.WriteAllBytes(Path.Combine(dupes, "kernal.bin"), new byte[8191]);
                File.WriteAllBytes(Path.Combine(dupes, "KERNAL.BIN"), Enumerable.Repeat((byte)2, 8192).ToArray());
                ok = RomLocator.Locate(dupes).Kernal is { Length: 8192 } good && good[0] == 2;
            }
            return ok;
        }, "KERNAL-901227-03.BIN beats Kernal.bin, an 8191-byte basic is ignored, Chargen is found");

        r.Check("the browser starts in the first folder that exists", () =>
        {
            string temp = Path.GetTempPath();
            return Paths.FirstExistingDirectory(null, "  ", Path.Combine(temp, "no-such-dir-" + Environment.ProcessId), temp) == temp
                && Paths.FirstExistingDirectory() == Environment.CurrentDirectory;
        }, "blank and missing candidates are skipped, and the current directory is the last resort");

        r.Check("every key hint and config note fits its width, and every hint still ends with Q quit", () =>
        {
            // The old short hint was 84 characters, so at 80 columns it ended in a
            // bare "Q"; the config notes ran to 118 and lost their endings.
            string[] hints = MainScreen.KeyHints;
            string[] notes = [ConfigScreen.HelpLine, ConfigScreen.ReloadNote, ConfigScreen.SidLiteNote, ConfigScreen.ReSidFpNote, ConfigScreen.DefaultsNote];
            foreach (string text in hints.Concat(notes))
                Console.WriteLine($"          {text.Length,3}  {text}");

            return hints.Zip(hints.Skip(1)).All(pair => pair.First.Length > pair.Second.Length)
                && hints.All(hint => hint.EndsWith("Q quit", StringComparison.Ordinal))
                && hints[^1].Length <= 79
                && hints.First(hint => hint.Length < 120) is string at120
                && at120.Contains("+/- vol", StringComparison.Ordinal) && at120.Contains("K WAV", StringComparison.Ordinal) && at120.Contains("H root", StringComparison.Ordinal)
                && notes.All(note => note.Length <= 79);
        }, "hints widest first, each ending in \"Q quit\", the narrowest and every note at most 79 characters, volume, K and H shown at 120 columns");

        r.Check("a status longer than one row continues on the second, and only what does not fit there is cut", () =>
        {
            // One 80-column row left about 70 columns for a message, and the save
            // warning or skipped-files note after its first sentence fell off it.
            string twoRows = string.Join(' ', Enumerable.Repeat("word", 25));
            string tooLong = string.Join(' ', Enumerable.Repeat("word", 60));
            var two = MainScreen.StatusLines(twoRows, width: 79, upperRow: 21, lowerRow: 22);
            var one = MainScreen.StatusLines("Playing.", width: 79, upperRow: 21, lowerRow: 22);
            var cut = MainScreen.StatusLines(tooLong, width: 79, upperRow: 21, lowerRow: 22);

            // A path longer than a row, as most WAV paths are, used to start the
            // second row on its own: the first held "WAV written:" and the end of
            // the path was cut, in a message that fitted the two rows easily.
            string written = @"WAV written: C:\Users\someone.with.names\AppData\Local\SidMe\WAV\Commando_song1_0123abcd.wav (03:00.0).";
            var path = MainScreen.StatusLines(written, width: 79, upperRow: 21, lowerRow: 22);
            return two.Count == 2 && two[0].Row == 21 && two[1].Row == 22
                && two[0].Line.StartsWith("Status  word", StringComparison.Ordinal) && two[1].Line.StartsWith("        word", StringComparison.Ordinal)
                && two.Concat(cut).Concat(path).All(line => TextColumns.Width(line.Line) <= 79)
                && one[0] == (21, string.Empty) && one[1] == (22, "Status  Playing.")
                && cut[1].Line.EndsWith('…')
                && path[0].Line["Status  ".Length..] + path[1].Line.TrimStart() == written;
        }, "two rows with the label and an aligned continuation, one message on the lower row, an overlong one ending in \"…\", a long path continued from the first row whole");

        r.Check("the File row puts the file name first, and the cache row shows a position only in cache mode", () =>
        {
            // The full path was clipped at the window edge, cutting off the name that
            // PgDn and auto-advance change; and in live mode the cache row showed the
            // cache cursor, a second playing position next to the Time row.
            AudioCacheInfo cache = AudioCacheInfo.Empty with
            {
                Enabled = true, Complete = true, Rendered = TimeSpan.FromSeconds(120), Total = TimeSpan.FromSeconds(120), Position = TimeSpan.FromSeconds(70),
            };
            return PlayerText.File(Path.Combine("music", "deep", "Tune.sid")) == $"Tune.sid  in {Path.Combine("music", "deep")}"
                && PlayerText.File(null) == "<none loaded>"
                && cache.ToShortString() == "complete, live, rendered 02:00/02:00"
                && (cache with { PlayingFromCache = true }).ToShortString() == "complete, cache-play at 01:10, rendered 02:00/02:00";
        }, "\"Tune.sid  in music/deep\", and \"cache-play at 01:10\" only while the cache plays");

        r.Check("the Audio row says playback is silent in the room it has, 80 columns included", () =>
        {
            // At 80 columns the null backend's note was cut to "playing silentl".
            int room80 = 80 - 1 - Screen.KeyWidth;
            string narrow = MainScreen.AudioText(48000, stereo: true, volume: 1.5f, "Null", room80);
            string middle = MainScreen.AudioText(48000, stereo: true, volume: 1.0f, "Null", 104 - 1 - Screen.KeyWidth);
            string wide = MainScreen.AudioText(48000, stereo: true, volume: 1.0f, "Null", 200 - 1 - Screen.KeyWidth);
            string device = MainScreen.AudioText(44100, stereo: false, volume: 0.05f, "WASAPI", room80);
            Console.WriteLine($"          {narrow}");
            return narrow == "48000 Hz, stereo, volume 150%, no audio device, silent" && narrow.Length <= room80
                && middle.EndsWith("(Space twice or a load retries)", StringComparison.Ordinal)
                && wide.EndsWith("(Space twice or the next load tries again)", StringComparison.Ordinal)
                && device == "44100 Hz, mono, volume 5%, WASAPI";
        }, "\"no audio device, silent\" at 80 columns, the hint to retry where it fits, a real backend by name");

        r.Check("the bottom row is blanked only below every row a paint writes", () =>
            // At 14 rows the tune information's Title is there, and was blanked over it.
            !MainScreen.BottomRowFree(12) && !MainScreen.BottomRowFree(13) && !MainScreen.BottomRowFree(14)
            && MainScreen.BottomRowFree(15) && MainScreen.BottomRowFree(25) && MainScreen.BottomRowFree(50),
            "not at 12 to 14 rows, where the keys or the Title are; from 15 rows on");

        r.Check("the HVSC row looks for the root again after a dialog, so re-selecting it once it exists drops \"[not found]\"", () =>
        {
            // The row is worked out only when the root or the tune changes, and H
            // returning the same folder changed neither: a collection extracted to the
            // suggested default stayed "[not found]" until another file was loaded.
            string root = Path.Combine(env.Scratch, "hvsc-later");
            if (Directory.Exists(root))
                Directory.Delete(root, recursive: true);
            using var session = new PlayerSession(new SidPlayer(env.Roms), new AppConfiguration { HvscRootFolder = root }, env.Roms);
            var screen = new MainScreen();
            string before = screen.HvscRootText(session);
            Directory.CreateDirectory(root);
            string beforeDialog = screen.HvscRootText(session);
            screen.Invalidate(clear: true);   // how every dialog, H's selector included, comes back
            string after = screen.HvscRootText(session);
            Console.WriteLine($"          {before}  ->  {after}");
            return before.EndsWith("[not found]", StringComparison.Ordinal) && beforeDialog == before
                && !after.Contains("[not found]", StringComparison.Ordinal);
        }, "\"[not found]\" while the folder is missing, kept until a dialog, then the folder alone");

        r.Check("text is measured in terminal columns, so a row of wide characters cannot wrap", () =>
            TextColumns.Width("abc") == 3 && TextColumns.Width("日本語") == 6
            && TextColumns.Width("e\u0301") == 1 && TextColumns.Width("\U0001F3B5") == 2
            && TextColumns.Clip("日本語abc", 5) == "日本"
            && TextColumns.Clip("ab\U0001F3B5cd", 3) == "ab"
            && TextColumns.Clip("abc", 10) == "abc"
            && TextColumns.Width("a­b") == 3
            && TextDialog.WrapLines(["日本語 日本語 日本語 日本語"], 10).All(line => TextColumns.Width(line) <= 10),
            "wide characters count two, combining marks none, and neither clipping nor wrapping exceeds the width or splits a pair");

        r.Check("dim text stays visible on 8-colour terminals", () =>
            // .NET maps DarkGray to colour 8 modulo the terminal's colour count, so
            // where that is 8 it came out black on black.
            ConsoleTheme.Plain(ConsoleTheme.Dim) == ConsoleColor.DarkYellow
            && Enum.GetValues<ConsoleColor>().All(colour => ConsoleTheme.Plain(colour) is ConsoleColor.Black == (colour == ConsoleColor.Black)
                && ConsoleTheme.Plain(colour) != ConsoleColor.DarkGray)
            && !ConsoleTheme.HasShades("xterm", null) && !ConsoleTheme.HasShades("screen", null) && !ConsoleTheme.HasShades(null, null)
            && ConsoleTheme.HasShades("xterm-256color", null) && ConsoleTheme.HasShades("tmux-256color", null) && ConsoleTheme.HasShades("xterm", "truecolor"),
            "plain amber for xterm, screen and an unset TERM; shades of it where there are 256 colours");

        r.Check("a path pasted with shell quoting can be unquoted", () =>
            PathPrompt.ShellUnquote("'/home/u/My Music/x.sid'", isWindows: false) == "/home/u/My Music/x.sid"
            && PathPrompt.ShellUnquote("'/home/u/it'\\''s.sid'", isWindows: false) == "/home/u/it's.sid"
            && PathPrompt.ShellUnquote("/home/u/My\\ Music/x.sid", isWindows: false) == "/home/u/My Music/x.sid"
            && PathPrompt.ShellUnquote("\"C:\\Music\\x.sid\"", isWindows: true) == "C:\\Music\\x.sid"
            && PathPrompt.ShellUnquote("C:\\Music\\x.sid", isWindows: true) is null
            && PathPrompt.ShellUnquote("/plain/path.sid", isWindows: false) is null,
            "single quotes (with '\\'' inside), double quotes and backslash escapes, but no unescaping of Windows paths");

        r.Check("the Time row shows the HVSC length after the clock when there is one", () =>
            PlayerText.Time(TimeSpan.FromSeconds(83.45), TimeSpan.FromSeconds(225.594)) == "01:23.4 / 03:45.5"
            && PlayerText.Time(TimeSpan.FromSeconds(5), null) == "00:05.0",
            "\"01:23.4 / 03:45.5\" with a length, \"00:05.0\" without");

        r.Check("a typed path opens a folder in the SID picker, and one that is not accepted is named", () =>
        {
            // Both used to fall back to the listing without a word.
            string dir = Directory.CreateTempSubdirectory("sidfp-typed-").FullName;
            try
            {
                string tune = Path.Combine(dir, "a.sid");
                File.WriteAllBytes(tune, []);
                string missing = Path.Combine(dir, "nope.sid");
                var sid = FileBrowser.BrowseMode.Sid();
                var folder = FileBrowser.BrowseMode.Folder("t", allowClear: false);

                var fileInSid = PathPrompt.Typed(tune, sid);
                var dirInSid = PathPrompt.Typed(dir, sid);
                var dirInFolder = PathPrompt.Typed(dir, folder);
                var missingInSid = PathPrompt.Typed(missing, sid);
                var fileInFolder = PathPrompt.Typed(tune, folder);

                return fileInSid == (new FileBrowser.BrowseAction(FileBrowser.ActionKind.Return, tune), null)
                    && dirInSid == (new FileBrowser.BrowseAction(FileBrowser.ActionKind.Navigate, dir), null)
                    && dirInFolder == (new FileBrowser.BrowseAction(FileBrowser.ActionKind.Return, dir), null)
                    && missingInSid == (new FileBrowser.BrowseAction(FileBrowser.ActionKind.Stay), $"Not found: {missing}")
                    && fileInFolder == (new FileBrowser.BrowseAction(FileBrowser.ActionKind.Stay), $"That is a file, not a folder: {tune}");
            }
            finally
            {
                try { Directory.Delete(dir, recursive: true); } catch { /* best effort */ }
            }
        }, "a file loads, a folder opens in the SID picker and is picked in folder mode, the rest say why");
    }

    public static void RunPlayerSession(CheckRunner r, TestEnv env)
    {
        if (!r.Section("Player session", Needs.Player))
            return;

        LibraryChecks.Navigation(r, env);
        SessionTransitionChecks.Run(r, env);

        r.Check("a passive start or fallback never takes back a newer selection", () =>
        {
            var (root, tunes) = Fixtures.ShortTuneCollection(env.Scratch, "passive-start", ["First.sid", "New.sid"], 2, "0:30");
            foreach (int previous in new[] { 0, 1, 9 })
            {
                AppConfigStore.Save(new() { LastSidFile = tunes[0], LastSubtune = previous, HvscRootFolder = root, Volume = 0 });
                using var session = new PlayerSession(new SidPlayer(env.Roms), AppConfigStore.Load().Config, env.Roms);
                var newer = AppConfigStore.Load().Config;
                newer.LastSidFile = tunes[1];
                newer.LastSubtune = 2;
                AppConfigStore.Save(newer);
                session.Reopen(session.ResumeFile!, previous);
                if (session.Player.IsPlaying || session.Player.CurrentInfo.CurrentSong != 1
                    || AppConfigStore.Load().Config.LastSidFile != tunes[1])
                    return false;
                session.AdjustVolume(1);
                session.SavePendingSettings();
                if (AppConfigStore.Load().Config is not { LastSubtune: 2 } saved || saved.LastSidFile != tunes[1])
                    return false;
                session.TogglePlay();
                var played = AppConfigStore.Load().Config;
                if (played.LastSidFile != tunes[0] || played.LastSubtune != 1 || session.Library.Recent[0].Path != tunes[0])
                    return false;
                session.Stop();
            }
            return true;
        }, "subtunes 0, 1 and 9 stay passive through a volume save until the first Play");

        r.Check("Play after Stop records the restarted tune, resuming after Pause does not", () =>
        {
            var (root, tunes) = Fixtures.ShortTuneCollection(env.Scratch, "restart-intent", ["One.sid", "Two.sid"], 2, "0:30");
            AppConfigStore.Save(new() { HvscRootFolder = root, Volume = 0, AutoAdvance = false });
            using var a = new PlayerSession(new SidPlayer(env.Roms), AppConfigStore.Load().Config, env.Roms);
            using var b = new PlayerSession(new SidPlayer(env.Roms), AppConfigStore.Load().Config, env.Roms);
            a.LoadTune(tunes[0], 2);
            a.Stop();
            b.LoadTune(tunes[1]);
            b.Stop();
            a.TogglePlay();
            var saved = AppConfigStore.Load().Config;
            if (saved.LastSidFile != tunes[0] || saved.LastSubtune != 2 || a.Library.Recent[0].Path != tunes[0])
                return false;
            a.TogglePlay();
            b.TogglePlay();
            b.Stop();
            a.TogglePlay();
            a.SavePendingSettings();
            return AppConfigStore.Load().Config.LastSidFile == tunes[1] && a.Library.Recent[0].Path == tunes[1];
        });

        r.Check("explicit replay at the PCM end restores the selection both before and after Poll", () =>
        {
            var (root, tunes) = Fixtures.ShortTuneCollection(env.Scratch, "replay-intent", ["One.sid", "Two.sid"], 2, "0:01");
            AppConfigStore.Save(new() { HvscRootFolder = root, Volume = 0, AutoAdvance = false });
            using var a = new PlayerSession(new SidPlayer(env.Roms), AppConfigStore.Load().Config, env.Roms);
            foreach (string mode in new[] { "before poll", "after poll", "paused end", "seek back" })
            {
                a.Reopen(tunes[0], 2);
                if (!SpinWait.SpinUntil(() => a.Player.CacheInfo.Complete, TimeSpan.FromSeconds(20)))
                    return false;
                a.Player.SetCachePlayback(true);
                a.TogglePlay();
                if (mode == "paused end")
                {
                    a.Pause();
                    a.Seek(TimeSpan.FromSeconds(2));
                }
                else if (!SpinWait.SpinUntil(() => !a.Player.IsPlaying, TimeSpan.FromSeconds(10)))
                    return false;
                if (a.Player.CurrentTime != TimeSpan.FromSeconds(1))
                    return false;
                if (mode != "before poll")
                    a.Poll();
                if (mode == "seek back")
                    a.Seek(TimeSpan.FromSeconds(-2));
                var newer = AppConfigStore.Load().Config;
                newer.LastSidFile = tunes[1];
                newer.LastSubtune = 1;
                AppConfigStore.Save(newer);
                new UserLibrary().Played(new LibraryTune(tunes[1], "Two", ""));
                a.TogglePlay();
                a.SavePendingSettings();
                var saved = AppConfigStore.Load().Config;
                bool restart = mode != "seek back";
                string expected = tunes[restart ? 0 : 1];
                if (saved.LastSidFile != expected || saved.LastSubtune != (restart ? 2 : 1) || a.Library.Recent[0].Path != expected)
                    return false;
                a.Stop();
            }
            return true;
        });

        r.Check("an automatic fallback cannot reset another collection's usable play order", () =>
        {
            var (root, _) = Fixtures.ShortTuneCollection(env.Scratch, "fallback-first", ["A.sid"], 1, "0:02");
            var (other, _) = Fixtures.ShortTuneCollection(env.Scratch, "fallback-second", ["B.sid"], 1, "0:02");
            string catalogue = Path.Combine(root, "DOCUMENTS", "Songlengths.md5");
            foreach (bool startup in new[] { false, true })
            foreach (string order in new[] { PlayOrders.ShuffleHvsc, PlayOrders.ShuffleFolder, PlayOrders.FolderLoop })
            {
                AppConfigStore.Save(new() { HvscRootFolder = root, PlayOrder = PlayOrders.ShuffleHvsc, Volume = 0 });
                using var a = new PlayerSession(new SidPlayer(env.Roms), AppConfigStore.Load().Config, env.Roms);
                using var b = new PlayerSession(new SidPlayer(env.Roms), AppConfigStore.Load().Config, env.Roms);
                File.Move(catalogue, catalogue + ".offline");
                try
                {
                    if (startup && !a.FallBackToFolderOrder())
                        return false;
                    b.SetHvscRoot(other);
                    b.SetPlayOrder(order);
                    if (startup)
                    {
                        // A failed save must retain the reason for the local fallback.
                        string path = AppConfigStore.ConfigPath;
                        byte[] valid = File.ReadAllBytes(path);
                        File.WriteAllText(path, "{");
                        try
                        {
                            a.AdjustVolume(1);
                            if (a.TrySaveConfig() is null)
                                return false;
                        }
                        finally { File.WriteAllBytes(path, valid); }
                        if (a.TrySaveConfig() is not null)
                            return false;
                    }
                    else
                        a.SetHvscRoot(root);
                    var saved = AppConfigStore.Load().Config;
                    if (a.Config.PlayOrder != PlayOrders.Folder || saved.HvscRootFolder != other
                        || saved.PlayOrder != order || !a.Config.PlayOrderDiffersOnDisk || saved.Volume != a.Volume)
                        return false;
                    a.SetPlayOrder(PlayOrders.Folder);
                    if (AppConfigStore.Load().Config.PlayOrder != PlayOrders.Folder)
                        return false;
                }
                finally { File.Move(catalogue + ".offline", catalogue); }
            }
            return true;
        }, "refresh and startup fallback stay local, a later explicit Folder choice is saved");

        r.Check("a stale browser cannot replace a different collection's last folder", () =>
        {
            var (root, files) = Fixtures.ShortTuneCollection(env.Scratch, "browse-old", ["A.sid"], 1, "0:02");
            var (other, next) = Fixtures.ShortTuneCollection(env.Scratch, "browse-new", ["B.sid"], 1, "0:02");
            foreach (bool switchRoot in new[] { true, false })
            {
                AppConfigStore.Save(new() { HvscRootFolder = root, Volume = 0 });
                using var a = new PlayerSession(new SidPlayer(env.Roms), AppConfigStore.Load().Config, env.Roms);
                using var b = new PlayerSession(new SidPlayer(env.Roms), AppConfigStore.Load().Config, env.Roms);
                if (switchRoot)
                    b.SetHvscRoot(other);
                string fromA = Path.GetDirectoryName(files[0])!;
                string fromB = switchRoot ? Path.GetDirectoryName(next[0])! : root;
                b.Views.Switch(true);
                b.Views.Opened(fromB);
                b.TrySaveConfig();
                a.Views.Switch(true);
                a.Views.Opened(fromA);
                a.Views.Switch(false);
                a.Views.Opened(env.Scratch);
                if (a.TrySaveConfig() is not null)
                    return false;
                using var reopened = new PlayerSession(new SidPlayer(env.Roms), AppConfigStore.Load().Config, env.Roms);
                if (reopened.Config.FilesFolder != env.Scratch || reopened.Views.Switch(true) != (switchRoot ? fromB : fromA))
                    return false;
            }
            return true;
        });

        r.Check("refreshing a different spelling of the same collection preserves a newer choice", () =>
        {
            var (root, _) = Fixtures.ShortTuneCollection(env.Scratch, "RootSpelling", ["A.sid"], 1, "0:01");
            var (other, _) = Fixtures.ShortTuneCollection(env.Scratch, "DifferentRoot", ["B.sid"], 1, "0:01");
            AppConfigStore.Save(new() { HvscRootFolder = root, Volume = 0 });
            using var a = new PlayerSession(new SidPlayer(env.Roms), AppConfigStore.Load().Config, env.Roms);
            using var b = new PlayerSession(new SidPlayer(env.Roms), AppConfigStore.Load().Config, env.Roms);
            b.SetHvscRoot(other);
            string alias = Path.Combine(env.Scratch, "rootspelling");
            foreach (string spelling in new[] { Path.Combine(root, "."), Path.GetRelativePath(Environment.CurrentDirectory, root),
                root + Path.DirectorySeparatorChar, Directory.Exists(alias) ? alias : root })
            {
                if (!a.SetHvscRoot(spelling).Contains("this session", StringComparison.Ordinal)
                    || a.Config.HvscRootFolder != root || AppConfigStore.Load().Config.HvscRootFolder != other)
                    return false;
            }
            if (!Directory.Exists(alias))
            {
                Directory.CreateDirectory(alias);
                a.SetHvscRoot(alias);
                if (AppConfigStore.Load().Config.HvscRootFolder != alias)
                    return false;
            }
            string missing = Path.Combine(env.Scratch, "unplugged-root");
            string status = a.SetHvscRoot(missing);
            return status.Contains("unavailable", StringComparison.Ordinal) && !status.Contains("cleared", StringComparison.Ordinal)
                && AppConfigStore.Load().Config.HvscRootFolder == missing;
        });

        r.Check("shuffle can be explicitly saved again after another player cleared the collection", () =>
        {
            var (root, _) = Fixtures.ShortTuneCollection(env.Scratch, "initial-order", ["A.sid"], 1, "0:02");
            var (other, _) = Fixtures.ShortTuneCollection(env.Scratch, "restored-order", ["B.sid"], 1, "0:03");
            AppConfigStore.Save(new() { HvscRootFolder = root, Volume = 0 });
            using var a = new PlayerSession(new SidPlayer(env.Roms), AppConfigStore.Load().Config, env.Roms);
            using var b = new PlayerSession(new SidPlayer(env.Roms), AppConfigStore.Load().Config, env.Roms);
            b.SetHvscRoot("");
            a.SetPlayOrder(PlayOrders.ShuffleHvsc);
            if (!a.SetHvscRoot(other).Contains("saved play order differs", StringComparison.Ordinal)
                || AppConfigStore.Load().Config.PlayOrder != PlayOrders.Folder)
                return false;
            a.SetPlayOrder(PlayOrders.ShuffleHvsc);
            var saved = AppConfigStore.Load().Config;
            return saved.HvscRootFolder == other && saved.PlayOrder == PlayOrders.ShuffleHvsc
                && !a.Config.PlayOrderDiffersOnDisk;
        });

        r.Check("automatic HVSC shuffle retries a temporarily locked catalogue and honours cancellation", () =>
        {
            foreach (string action in new[] { "resume", "pause", "stop", "cancel", "timeout" })
            {
                var (root, tunes) = Fixtures.ShortTuneCollection(env.Scratch, $"shuffle-lock-{action}", ["A.sid", "B.sid"], 1, "0:01");
                using var session = new PlayerSession(new SidPlayer(env.Roms),
                    new AppConfiguration { HvscRootFolder = root, AutoAdvance = true, Volume = 0, PlayOrder = PlayOrders.ShuffleHvsc }, env.Roms);
                session.Reopen(tunes[0], 1);
                if (!Fixtures.WaitWhileRendering(session.Player, TimeSpan.FromSeconds(15)).Complete)
                    return false;
                session.Seek(TimeSpan.FromMilliseconds(975));
                session.TogglePlay();
                if (!SpinWait.SpinUntil(() => !session.Player.IsPlaying, TimeSpan.FromSeconds(5)))
                    return false;
                string database = Path.Combine(root, "DOCUMENTS", "Songlengths.md5");
                _ = HvscDatabaseIndex.GetPathList(database);
                using (File.Open(database, FileMode.Open, FileAccess.Read, FileShare.None))
                {
                    if (session.Poll()?.Contains("Retrying shuffle", StringComparison.Ordinal) != true
                        || !session.HasPendingFiles || session.CurrentFile != tunes[0])
                        return false;
                    if (action == "pause") session.Pause();
                    if (action == "stop") session.Stop();
                    if (action == "cancel") session.CancelRender();
                    if (action == "timeout")
                    {
                        try
                        {
                            SpinWait.SpinUntil(() => { session.Poll(); return !session.HasPendingFiles; }, TimeSpan.FromSeconds(5));
                            return false;
                        }
                        catch (PlayQueue.CatalogueReadException) { }
                    }
                }
                if (action == "resume")
                {
                    if (!SpinWait.SpinUntil(() => { session.Poll(); return session.CurrentFile == tunes[1]; }, TimeSpan.FromSeconds(5)))
                        return false;
                }
                else
                {
                    Thread.Sleep(125);
                    session.Poll();
                    if (session.HasPendingFiles || session.CurrentFile != tunes[0] || session.Player.IsPlaying)
                        return false;
                }
            }
            return true;
        });

        r.Check("refreshing an open collection keeps another choice and distinguishes local shuffle from saved settings", () =>
        {
            var (root, _) = Fixtures.ShortTuneCollection(env.Scratch, "root-selection", ["One.sid"], 1, "0:02");
            var (other, _) = Fixtures.ShortTuneCollection(env.Scratch, "root-other", ["Two.sid"], 1, "0:02");
            AppConfigStore.Save(new() { HvscRootFolder = root, Volume = 0 });
            using var a = new PlayerSession(new SidPlayer(env.Roms), AppConfigStore.Load().Config, env.Roms);
            using var b = new PlayerSession(new SidPlayer(env.Roms), AppConfigStore.Load().Config, env.Roms);
            b.SetHvscRoot(other);
            if (!a.SetHvscRoot(root).Contains("this session", StringComparison.Ordinal)
                || AppConfigStore.Load().Config.HvscRootFolder != other || a.Config.HvscRootFolder != root)
                return false;
            b.SetHvscRoot("");
            a.SetHvscRoot(root);
            if (!a.SetPlayOrder(PlayOrders.ShuffleHvsc).Contains("saved collection differs", StringComparison.Ordinal)
                || AppConfigStore.Load().Config is not { HvscRootFolder: null, PlayOrder: PlayOrders.Folder })
                return false;
            // An explicit clear is meaningful even if B's own view is empty.
            a.SetHvscRoot(other);
            b.AdjustVolume(1);
            b.SavePendingSettings();
            if (AppConfigStore.Load().Config.HvscRootFolder != other)
                return false;
            b.SetHvscRoot("");
            return AppConfigStore.Load().Config is { HvscRootFolder: null, PlayOrder: PlayOrders.Folder };
        });

        r.Check("a delayed explicit subtune change wins when it is the last save", () =>
        {
            var (root, tunes) = Fixtures.ShortTuneCollection(env.Scratch, "delayed-subtune", ["First.sid", "Next.sid"], 2, "0:30");
            AppConfigStore.Save(new() { LastSidFile = tunes[0], LastSubtune = 1, HvscRootFolder = root, Volume = 0 });
            using var a = new PlayerSession(new SidPlayer(env.Roms), AppConfigStore.Load().Config, env.Roms);
            a.Reopen(tunes[0], 1);
            a.SelectSubtune(2);
            var other = AppConfigStore.Load().Config;
            other.LastSidFile = tunes[1];
            other.Volume = 0.25f;
            AppConfigStore.Save(other);
            if (a.SavePendingSettings() is not null)
                return false;
            var result = AppConfigStore.Load().Config;
            return result.LastSidFile == tunes[0] && result.LastSubtune == 2 && result.Volume == 0.25f;
        });

        r.Check("manual re-selection and the first play after reopening take over the resume point", () =>
        {
            var (root, tunes) = Fixtures.ShortTuneCollection(env.Scratch, "resume-intent", ["One.sid", "Two.sid"], 2, "0:04");
            foreach (bool manual in new[] { true, false })
            {
                AppConfigStore.Save(new() { LastSidFile = tunes[0], LastSubtune = 1, HvscRootFolder = root, Volume = 0 });
                using var a = new PlayerSession(new SidPlayer(env.Roms), AppConfigStore.Load().Config, env.Roms);
                using var b = new PlayerSession(new SidPlayer(env.Roms), AppConfigStore.Load().Config, env.Roms);
                a.Reopen(tunes[0], 1);
                b.LoadTune(tunes[1], 2);
                b.Stop();
                a.AdjustVolume(1);
                a.SavePendingSettings();
                if (AppConfigStore.Load().Config.LastSidFile != tunes[1] || a.Library.Recent[0].Path != tunes[1])
                    return false;
                if (manual) a.LoadTune(tunes[0], 1);
                else a.TogglePlay();
                a.SavePendingSettings();
                var saved = AppConfigStore.Load().Config;
                if (saved.LastSidFile != tunes[0] || saved.LastSubtune != 1 || a.Library.Recent[0].Path != tunes[0])
                    return false;
                a.TogglePlay();
                b.LoadTune(tunes[1], 2);
                b.Stop();
                a.TogglePlay();
                a.TrySaveConfig();
                if (AppConfigStore.Load().Config.LastSidFile != tunes[1] || a.Library.Recent[0].Path != tunes[1])
                    return false;
            }
            return true;
        }, "an explicit start wins, a volume edit or ordinary pause and resume preserves the other session's changes");

        r.Check("keeping B preserves a later address edit hidden by the tune's own chip", () =>
        {
            var (root, tunes) = Fixtures.ShortTuneCollection(env.Scratch, "keep-address", ["Dual.sid", "Single.sid"], 1, "0:02", i =>
            {
                byte[] sid = Fixtures.SilentPsid(1);
                if (i == 0) { sid[5] = 3; sid[0x7a] = 0x42; }
                return sid;
            });
            using var s = new PlayerSession(new SidPlayer(env.Roms), new() { HvscRootFolder = root, Volume = 0 }, env.Roms);
            s.Reopen(tunes[0], 1);
            s.CompareWith(s.PlaybackSettings with { FilterEnabled = false });
            s.ApplySettings(s.PlaybackSettings with { ThirdSidAddress = 0xd420 });
            s.KeepCompared();
            if (AppConfigStore.Load().Config.Playback is not { FilterEnabled: false, ThirdSidAddress: 0xd420 })
                return false;
            s.Reopen(tunes[1], 1);
            if (s.Player.CurrentInfo.InstalledSids != 2)
                return false;
            s.Reopen(tunes[0], 1);
            s.CompareWith(s.PlaybackSettings with { ThirdSidAddress = 0xd440 });
            s.ApplySettings(s.PlaybackSettings with { ThirdSidAddress = 0 });
            s.KeepCompared();
            return s.PlaybackSettings.ThirdSidAddress == 0xd440;
        }, "keep a later inactive edit, but honour a different actually audible B address");

        r.Check("a length change before the final poll does not report a false cache end", () =>
        {
            var (root, tunes) = Fixtures.ShortTuneCollection(env.Scratch, "before-end", ["A.sid"], 1, "0:01");
            var (longer, _) = Fixtures.ShortTuneCollection(env.Scratch, "after-end", ["A.sid"], 1, "0:03");
            string sid = Path.Combine(env.Scratch, "end-poll.sid");
            File.Copy(tunes[0], sid);
            var oldEnd = TimeSpan.FromSeconds(1);
            foreach (bool pause in new[] { false, true })
            {
                using var s = new PlayerSession(new SidPlayer(env.Roms),
                    new() { HvscRootFolder = root, Volume = 0, AutoAdvance = false }, env.Roms);
                s.Reopen(sid, 1);
                if (!Fixtures.WaitWhileRendering(s.Player, TimeSpan.FromSeconds(30)).Complete)
                    return false;
                s.Seek(TimeSpan.FromMilliseconds(975));
                s.TogglePlay();
                if (!SpinWait.SpinUntil(() => !s.Player.IsPlaying, TimeSpan.FromSeconds(5)) || s.Player.CurrentTime != oldEnd)
                    return false;
                // The device is idle in both cases. Only a deliberate pause
                // withdraws the request to play the rest of the same tune.
                if (pause) s.Pause();
                s.SetHvscRoot(longer);
                string? message = s.Poll();
                if (s.Player.CacheInfo.Total != TimeSpan.FromSeconds(3)
                    || message?.Contains("end of the PCM cache", StringComparison.OrdinalIgnoreCase) == true)
                    return false;
                if (pause)
                {
                    if (s.Player.IsPlaying || s.Player.CurrentTime != oldEnd) return false;
                }
                else if (!s.Player.IsPlaying || s.Player.CurrentTime < oldEnd
                    || !SpinWait.SpinUntil(() => s.Player.CurrentTime > oldEnd, TimeSpan.FromSeconds(30)))
                    return false;
            }
            return true;
        }, "continue past the natural end without a false end message, but keep an explicit pause at the old end");

        r.Check("rejected drops and favourites keep the original playlist and navigation", () =>
        {
            (string root, string[] tunes) = Fixtures.ShortTuneCollection(env.Scratch, "drop-kept", ["A.sid", "B.sid"], 1, "0:20");
            string other = Directory.CreateDirectory(Path.Combine(env.Scratch, "drop-refused")).FullName;
            string bad = Path.Combine(other, "D.sid"), alsoBad = Path.Combine(other, "E.sid");
            File.WriteAllBytes(bad, []);
            File.WriteAllBytes(alsoBad, []);
            File.WriteAllBytes(Path.Combine(other, "C.sid"), Fixtures.SilentPsid());
            using var session = new PlayerSession(new SidPlayer(env.Roms),
                new AppConfiguration { HvscRootFolder = root, AutoAdvance = false }, env.Roms);
            session.PlayDropped(tunes);
            foreach (Func<string> drop in new Func<string>[]
                { () => session.PlayDropped([bad, alsoBad]), () => session.PlayDropped([bad]), () => session.PlayFromList([bad], bad), () => session.LoadTune(bad) })
            {
                try { drop(); return false; }
                catch (Exception ex) when (ex is InvalidOperationException or InvalidDataException) { }
                if (!session.Playlist.SequenceEqual(tunes) || session.CurrentFile != tunes[0])
                    return false;
                session.StepFile(1);
                if (session.CurrentFile != tunes[1])
                    return false;
                session.StepFile(-1);
            }
            return session.CurrentFile == tunes[0];
        }, "after each rejected replacement PgDn still plays B, not C from the failed drop's folder");

        r.Check("reselecting a favourite after another list fails keeps the remaining shuffle choices", () =>
        {
            (string root, string[] tunes) = Fixtures.ShortTuneCollection(env.Scratch, "shuffle-list", ["A.sid", "B.sid", "C.sid", "D.sid"], 1, "0:20");
            using var session = new PlayerSession(new SidPlayer(env.Roms),
                new AppConfiguration { HvscRootFolder = root, AutoAdvance = false, PlayOrder = PlayOrders.ShuffleFolder }, env.Roms)
            { Dice = new Random(0) };
            session.PlayFromList(tunes, tunes[0]);
            session.StepFile(1);
            string[] rest = [.. tunes.Skip(1).Where(t => t != session.CurrentFile)];
            string missing = Path.Combine(root, "missing.sid");
            try { session.PlayFromList([missing], missing); return false; }
            catch (FileNotFoundException) { }
            session.PlayFromList(tunes, rest[0]);
            session.StepFile(1);
            return session.CurrentFile == rest[1];
        }, "A, a random second favourite, a manual third and then the unseen fourth");

        r.Check("an open terminal search follows the chosen collection and closes out old hits", () =>
        {
            var (first, _) = Fixtures.ShortTuneCollection(env.Scratch, "tui-first", ["First.sid"], 1, "0:03");
            var (next, _) = Fixtures.ShortTuneCollection(env.Scratch, "tui-next", ["Next.sid"], 1, "0:07");
            using var session = new PlayerSession(new SidPlayer(env.Roms), new AppConfiguration { HvscRootFolder = first }, env.Roms);
            SearchScreen.Source source = SearchScreen.ForCollection(session);
            FileBrowser.Entry hit = source("").Entries.Single();
            session.SetHvscRoot(next);
            var changed = source("");
            session.SetHvscRoot("");
            var gone = source("");
            return hit.Path == "/MUSICIANS/T/First.sid" && changed.Entries.Single().Path == "/MUSICIANS/T/Next.sid"
                && SearchScreen.KeepSelection(hit, changed.Entries) == -1
                && !gone.Refresh && gone.Entries.Single().Kind == FileBrowser.EntryKind.Notice;
        }, "the same dialog source follows a folder switch and clears when no collection remains");

        r.Check("a terminal folder notices collection changes even when its old list is empty", () =>
        {
            (string root, string[] tunes) = Fixtures.ShortTuneCollection(env.Scratch, "browser-generation", ["Added.sid"], 1, "0:13");
            using var session = new PlayerSession(new SidPlayer(env.Roms), new AppConfiguration { HvscRootFolder = null }, env.Roms);
            using var reader = new FileBrowser.DetailsReader(session);
            reader.Start([]);
            session.SetHvscRoot(root);
            if (!reader.CollectionChanged)
                return false;
            reader.Start(tunes);
            if (reader.CollectionChanged || !SpinWait.SpinUntil(() => reader.For(tunes[0])?.Length == TimeSpan.FromSeconds(13),
                    TimeSpan.FromSeconds(10)))
                return false;
            session.SetHvscRoot("");
            if (!reader.CollectionChanged)
                return false;
            reader.Start([]);
            return !reader.CollectionChanged && reader.For(tunes[0]) is null;
        }, "relist on a switch or clear, and remove details from the previous collection");

        r.Check("a terminal filter can refresh when title details arrive after typing", () =>
        {
            // Only the author should match. A match in the filename would
            // already be visible before the background reader publishes.
            string file = Path.Combine(env.Scratch, "filter-by-author.sid");
            byte[] sid = Fixtures.SilentPsid();
            "Delayed author"u8.CopyTo(sid.AsSpan(0x36));
            File.WriteAllBytes(file, sid);
            using var session = new PlayerSession(new SidPlayer(env.Roms), new AppConfiguration { HvscRootFolder = null }, env.Roms);
            using var reader = new FileBrowser.DetailsReader(session);
            FileBrowser.Entry entry = new(FileBrowser.EntryKind.Sid, Path.GetFileName(file), file);
            int before = reader.Version;
            if (FileBrowser.Filter([entry], "delayed", reader.For).Single().Kind != FileBrowser.EntryKind.Notice)
                return false;
            reader.Start([file]);
            return SpinWait.SpinUntil(() => reader.Version != before, TimeSpan.FromSeconds(10))
                && FileBrowser.Filter([entry], "delayed", reader.For).Single().Path == file;
        }, "a published batch changes the version and the same filter now matches the hidden author");

        r.Check("changing subtune or settings starts a fresh prerender, as loading does", () =>
        {
            // The bridge discards the cache on both. Only a load restarted it, so right
            // after N, P or C, cache mode and seeking failed on a cache that had been ready.
            // Two subtunes: N on a tune with one changes nothing, by design.
            string twoSongs = Path.Combine(env.Scratch, "two-songs.sid");
            File.WriteAllBytes(twoSongs, Fixtures.AudiblePsid());
            using var session = new PlayerSession(new SidPlayer(env.Roms), new AppConfiguration(), env.Roms);
            session.LoadTune(twoSongs);
            bool afterLoad = session.Player.CacheInfo.Enabled;

            session.StepSubtune(+1);
            bool afterSubtune = session.Player.CacheInfo.Enabled;

            session.ApplySettings(session.Player.Settings with { DigiBoost = !session.Player.Settings.DigiBoost });
            bool afterSettings = session.Player.CacheInfo.Enabled;

            session.Player.CancelCacheRender();
            return afterLoad && afterSubtune && afterSettings;
        }, "the cache reports enabled after a load, a subtune change and a settings change");

        r.Check("removing a second SID clears its mute bits and lets the first SID be heard after a solo", () =>
        {
            (string root, string[] tunes) = Fixtures.ShortTuneCollection(env.Scratch, "remove-chip", ["solo.sid"], 2, "0:02",
                content: _ => Fixtures.AudiblePsid());
            using var session = new PlayerSession(new SidPlayer(env.Roms), new AppConfiguration { HvscRootFolder = root }, env.Roms);
            session.Reopen(tunes[0], 1);
            SidPlayer player = session.Player;
            var second = new Voice(1, 0);
            SidPlaybackSettings single = player.Settings, dual = single with { SecondSidAddress = 0xd420 };
            session.ApplySettings(dual);
            if (session.Voices.Chips != 2)
                return false;
            session.ToggleVoice(second);
            session.ApplySettings(single);
            string wav = CacheFiles.WavPathFor(tunes[0], player.CurrentInfo, env.Scratch, session.Voices);
            if (session.Voices != new VoiceSet(1, 0) || Path.GetFileName(wav).Contains("_voices", StringComparison.Ordinal))
                return false;
            session.ApplySettings(dual);
            session.SoloVoice(second);
            session.ApplySettings(single);
            player.StartCacheRender(TimeSpan.FromSeconds(2), wav);
            AudioCacheInfo result = Fixtures.WaitWhileRendering(player, TimeSpan.FromSeconds(30));
            return session.Voices == new VoiceSet(1, 0) && result.Complete && result.LastResult == 0
                && Fixtures.WavSamples(wav).Skip(48_000).Any(sample => Math.Abs((int)sample) > 500);
        }, "the WAV name has no stale voice tag and the native render contains the synthetic tone");

        r.Check("only commands that start, replace or cancel a render move the render generation", () =>
        {
            // The loop re-baselines its render watcher when this moves. Moving it for
            // every command swallowed a render that finished while a dialog was open.
            string twoSongs = Path.Combine(env.Scratch, "two-songs-generation.sid");
            File.WriteAllBytes(twoSongs, Fixtures.AudiblePsid());
            using var session = new PlayerSession(new SidPlayer(env.Roms), new AppConfiguration(), env.Roms);
            long g0 = session.RenderGeneration;
            session.LoadTune(twoSongs);
            long g1 = session.RenderGeneration;
            session.TogglePlay();
            session.AdjustVolume(+1);
            session.ReprobeRoms();
            session.ApplySettings(null);
            long g2 = session.RenderGeneration;
            session.StepSubtune(+1);
            long g3 = session.RenderGeneration;
            bool running = session.Player.CacheInfo.Rendering;
            session.CancelRender();
            long g4 = session.RenderGeneration;
            string idle = session.CancelRender();
            long g5 = session.RenderGeneration;
            return g1 > g0 && g2 == g1 && g3 > g2
                && (running ? g4 > g3 : g4 == g3) && g5 == g4
                && idle == "No PCM cache render is running.";
        }, "load, subtune and a real cancel move it; play/pause, volume, ROM probe, an unchanged config and X with nothing running do not");

        r.Check("SIDLite ignores inactive differences but keeps them for the next ReSIDfp switch", () =>
        {
            (string root, string[] tunes) = Fixtures.ShortTuneCollection(env.Scratch, "inactive-settings", ["lite.sid"], 1, "0:02");
            using var session = new PlayerSession(new SidPlayer(env.Roms), new AppConfiguration { HvscRootFolder = root }, env.Roms);
            session.Reopen(tunes[0], 1);
            var lite = session.Player.Settings with { EmulationEngine = 1 };
            session.ApplySettings(lite);
            long generation = session.RenderGeneration;
            foreach (ConfigOption option in ConfigOptions.All.Where(o => o.Scope != OptionScope.Any))
            {
                var edit = option.Change(lite, -1);
                if (edit == lite)
                    edit = option.Change(lite, 1);
                if (edit == lite || ConfigOptions.Difference(lite, edit).Length != 0)
                    return false;
            }
            var draft = lite with { Filter6581Curve = 0.25, DigiBoost = true };
            string compare = session.CompareWith(draft);
            if (!compare.Contains("Nothing to compare") || session.Compared is not null || session.Config.Compared is not null)
                return false;
            session.ApplySettings(draft);
            if (session.RenderGeneration != generation || session.PlaybackSettings != draft
                || AppConfigStore.Load().Config.Playback != draft)
                return false;
            var active = session.PlaybackSettings with { EmulationEngine = 0 };
            session.ApplySettings(active);
            return session.Player.Settings == active && session.RenderGeneration > generation;
        }, "no comparison, cache replacement or rewind, both settings become active with ReSIDfp");

        r.Check("terminal quit reports unsaved changes and offers retry, cancellation and explicit discard", () =>
        {
            string? previous = Environment.GetEnvironmentVariable(AppConfigStore.ConfigDirectoryVariable);
            string dir = Directory.CreateDirectory(Path.Combine(env.Scratch, "terminal-quit")).FullName;
            Environment.SetEnvironmentVariable(AppConfigStore.ConfigDirectoryVariable, dir);
            try
            {
                using var session = new PlayerSession(new SidPlayer(env.Roms), new AppConfiguration(), env.Roms);
                var app = new PlayerApp(session, null, null);
                session.AdjustVolume(-1);
                File.WriteAllText(AppConfigStore.ConfigPath, "{broken");
                app.Dispatch(ConsoleKey.Q);
                if (app.Quitting || app.StatusMessage?.Contains("R retries") != true)
                    return false;
                app.Dispatch(ConsoleKey.Escape);
                if (app.Quitting || File.ReadAllText(AppConfigStore.ConfigPath) != "{broken")
                    return false;
                app.Dispatch(ConsoleKey.Q);
                File.WriteAllText(AppConfigStore.ConfigPath, "{}");
                app.Dispatch(ConsoleKey.R);
                if (!app.Quitting || AppConfigStore.Load().Config.Volume != session.Volume)
                    return false;
                var discard = new PlayerApp(session, null, null);
                session.AdjustVolume(-1);
                File.WriteAllText(AppConfigStore.ConfigPath, "{broken");
                discard.Dispatch(ConsoleKey.Q);
                discard.Dispatch(ConsoleKey.Y);
                return discard.Quitting && File.ReadAllText(AppConfigStore.ConfigPath) == "{broken";
            }
            finally { Environment.SetEnvironmentVariable(AppConfigStore.ConfigDirectoryVariable, previous); }
        }, "Escape stays, R writes the pending volume after repair and Y preserves the bad file");

        r.Check("a failed settings save is reported without claiming the settings were saved", () =>
        {
            // Pointing the config directory at a file makes every save fail.
            string blocker = Path.Combine(Path.GetTempPath(), "sidfp-not-a-dir-" + Environment.ProcessId);
            File.WriteAllText(blocker, "");
            string? previous = Environment.GetEnvironmentVariable(AppConfigStore.ConfigDirectoryVariable);
            Environment.SetEnvironmentVariable(AppConfigStore.ConfigDirectoryVariable, blocker);
            try
            {
                using var session = new PlayerSession(new SidPlayer(env.Roms), new AppConfiguration(), env.Roms);
                string applied = session.ApplySettings(new SidPlaybackSettings { DigiBoost = true });
                string root = session.SetHvscRoot(Path.GetTempPath());
                Console.WriteLine($"          {applied}");
                Console.WriteLine($"          {root}");
                return applied.StartsWith("Settings applied. Settings not saved: ", StringComparison.Ordinal)
                    && root.StartsWith("HVSC root set: ", StringComparison.Ordinal)
                    && root.Contains(". Settings not saved: ", StringComparison.Ordinal)
                    && !applied.Contains("and saved", StringComparison.Ordinal);
            }
            finally
            {
                Environment.SetEnvironmentVariable(AppConfigStore.ConfigDirectoryVariable, previous);
                File.Delete(blocker);
            }
        }, "\"Settings applied. Settings not saved: ...\" and \"HVSC root set: X. Settings not saved: ...\"");

        r.Check("a load that fails leaves the tune that was playing loaded, playing and cached", () =>
        {
            // The managed side refuses a missing file without calling the bridge. A
            // file libsidplayfp cannot parse used to unload the tune that was playing,
            // stop it and discard its cache, all to report an error about another file.
            using var session = new PlayerSession(new SidPlayer(env.Roms), new AppConfiguration(), env.Roms);
            session.LoadTune(env.TunePath);
            try
            {
                session.LoadTune(Path.Combine(Path.GetTempPath(), "missing-" + Environment.ProcessId + ".sid"));
                return false;
            }
            catch (FileNotFoundException) { }

            bool keptAfterMissing = session.HasTune && session.CurrentFile == env.TunePath;

            foreach (byte[] hostile in new[] { "PSID"u8.ToArray(), Array.Empty<byte>() })
            {
                string path = Path.Combine(env.Scratch, "hostile-" + hostile.Length + ".sid");
                File.WriteAllBytes(path, hostile);
                try
                {
                    session.LoadTune(path);
                    return false;
                }
                catch (InvalidOperationException) { }
            }

            return keptAfterMissing && session.HasTune && session.CurrentFile == env.TunePath
                && session.Player.IsPlaying && session.Player.CacheInfo.Enabled;
        }, "a missing, a truncated and an empty file all leave the current tune loaded, described, playing and cached");

        r.Check("a settings.json that cannot be read at startup is never overwritten", () =>
        {
            // Startup promised to leave it alone, and the first command that saved
            // then wrote this session's defaults over the user's real settings.
            string dir = Directory.CreateTempSubdirectory("sidfp-unreadable-").FullName;
            string path = Path.Combine(dir, "settings.json");
            const string original = """{ "HvscRootFolder": null, "Playback": { "DigiBoost": true, "DacLeakage": 0.25 } }""";
            File.WriteAllText(path, original);
            string? previous = Environment.GetEnvironmentVariable(AppConfigStore.ConfigDirectoryVariable);
            Environment.SetEnvironmentVariable(AppConfigStore.ConfigDirectoryVariable, dir);
            try
            {
                PlayerSession session;
                string? status;
                if (OperatingSystem.IsWindows())
                {
                    using var lockIt = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.None);
                    (session, status, _) = Startup.Open();
                }
                else
                {
                    UnixFileMode mode = File.GetUnixFileMode(path);
                    File.SetUnixFileMode(path, UnixFileMode.None);
                    try
                    {
                        try
                        {
                            File.ReadAllText(path);
                            CheckRunner.Skip("file permissions do not stop this user reading (running as root?)");
                        }
                        catch (UnauthorizedAccessException) { }
                        (session, status, _) = Startup.Open();
                    }
                    finally
                    {
                        File.SetUnixFileMode(path, mode);
                    }
                }

                // Whatever held the file has let go of it by now.
                using (session)
                {
                    string loaded = session.LoadTune(env.TunePath);
                    string toggled = session.ToggleAutoAdvance();
                    Console.WriteLine($"          {status}");
                    Console.WriteLine($"          {loaded}");
                    return status?.Contains("could not be read", StringComparison.Ordinal) == true
                        && loaded.Contains("Settings not saved", StringComparison.Ordinal)
                        && toggled.Contains("Settings not saved", StringComparison.Ordinal)
                        && File.ReadAllText(path) == original
                        && !Directory.EnumerateFiles(dir, "*.tmp").Any();
                }
            }
            finally
            {
                Environment.SetEnvironmentVariable(AppConfigStore.ConfigDirectoryVariable, previous);
                try { Directory.Delete(dir, recursive: true); } catch { /* best effort */ }
            }
        }, "startup says it could not be read, every save says it was not saved, and the file is byte for byte unchanged");

        r.Check("M continues from the position being heard, and X with nothing rendering leaves the source alone", () =>
        {
            (string root, string[] tunes) = Fixtures.ShortTuneCollection(env.Scratch, "cache-source", ["A.sid"], songs: 1, length: "0:20");
            using var session = new PlayerSession(new SidPlayer(env.Roms), new AppConfiguration { HvscRootFolder = root, AutoAdvance = false }, env.Roms);
            session.LoadTune(tunes[0]);

            // A second into the tune, with the prerender comfortably past that point.
            // Waiting for the whole render instead made this depend on the machine:
            // on a slow one more had been heard by then than had been rendered.
            DateTime deadline = DateTime.UtcNow.AddSeconds(30);
            while (DateTime.UtcNow < deadline
                && (session.Player.CurrentTime < TimeSpan.FromSeconds(1)
                    || session.Player.CacheInfo.Rendered < session.Player.CurrentTime + TimeSpan.FromSeconds(2)))
            {
                Thread.Sleep(20);
            }
            AudioCacheInfo progress = session.Player.CacheInfo;
            if (progress.Rendered < session.Player.CurrentTime + TimeSpan.FromSeconds(1))
            {
                CheckRunner.Skip($"the prerender could not get ahead of playback on this machine "
                    + $"(rendered {progress.Rendered.TotalSeconds:0.0} s of {progress.Total.TotalSeconds:0.0} s, heard {session.Player.CurrentTime.TotalSeconds:0.0} s, result {progress.LastResult} {progress.LastError})");
            }

            // M used to restart the tune from the stale cache cursor, 0:00 after every load.
            TimeSpan heard = session.Player.CurrentTime;
            var handoff = System.Diagnostics.Stopwatch.StartNew();
            session.ToggleCacheSource();
            AudioCacheInfo inCache = session.Player.CacheInfo;
            TimeSpan during = handoff.Elapsed;

            // A cache that started over at 0:00 has played at most this long by now,
            // so a switch that took about as long as what had been heard cannot tell
            // the two apart.
            if (during >= heard - TimeSpan.FromMilliseconds(50))
                CheckRunner.Skip($"the switch took {during.TotalMilliseconds:0} ms of the {heard.TotalSeconds:0.00} s heard, so a restart would look the same");

            // X used to switch back to live as well, and to claim a cancel. With the
            // render finished, nothing is running for it to cancel.
            if (!Fixtures.WaitWhileRendering(session.Player, TimeSpan.FromSeconds(60)).Complete)
                return false;
            long generation = session.RenderGeneration;
            string x = session.CancelRender();
            AudioCacheInfo afterX = session.Player.CacheInfo;

            string back = session.ToggleCacheSource();
            Console.WriteLine($"          heard {heard.TotalSeconds:0.00} s, the cache took over at {inCache.Position.TotalSeconds:0.00} s, read back {during.TotalMilliseconds:0} ms later");

            // The bridge switches between two device blocks at the very sample being
            // played, so only clock rounding and one device block separate the two.
            // The cache plays on while the switch is made and read back, so on a busy
            // machine it is that much further on.
            bool continued = inCache.Position >= heard - TimeSpan.FromMilliseconds(50)
                && inCache.Position <= heard + during + TimeSpan.FromMilliseconds(50);
            return inCache.PlayingFromCache && continued
                && x == "No PCM cache render is running." && afterX.PlayingFromCache && session.RenderGeneration == generation
                && !session.Player.CacheInfo.PlayingFromCache && back.StartsWith("Playback source: live", StringComparison.Ordinal);
        }, "the cache takes over within 50 ms of what was heard, plus however long the switch took; X then changes nothing; M returns to live");

        r.Check("M after live playback has passed the end of a finished cache says where the cache ends, not to try again", () =>
        {
            // A tune without a known length prerenders three minutes and plays on. At
            // 3:05, M said "Try again in a moment" for a cache that would never grow.
            // A one-second length with auto-advance off stands in for that.
            (string root, string[] tunes) = Fixtures.ShortTuneCollection(env.Scratch, "cache-short", ["A.sid"], songs: 1, length: "0:01");
            using var session = new PlayerSession(new SidPlayer(env.Roms), new AppConfiguration { HvscRootFolder = root, AutoAdvance = false }, env.Roms);
            session.LoadTune(tunes[0]);
            if (!Fixtures.WaitWhileRendering(session.Player, TimeSpan.FromSeconds(60)).Complete)
                return false;

            DateTime deadline = DateTime.UtcNow.AddSeconds(30);
            while (DateTime.UtcNow < deadline && session.Player.CurrentTime < TimeSpan.FromSeconds(1.5))
                Thread.Sleep(20);

            string message = session.ToggleCacheSource();
            Console.WriteLine($"          at {session.Player.CurrentTime.TotalSeconds:0.0} s: {message}");
            return message.Contains("ends at 00:01", StringComparison.Ordinal)
                && !message.Contains("Try again", StringComparison.Ordinal)
                && !session.Player.CacheInfo.PlayingFromCache && session.Player.IsPlaying;
        }, "\"The PCM cache ends at 00:01, before the position being played, and renders no further.\", with live playback going on");

        r.Check("quitting while a WAV export runs asks, and only Y confirms: never Esc, a repeated Q or Esc, or a key after the export ended", () =>
        {
            // Q and Esc share the command, and Esc also leaves every dialog. "Press Q
            // again" took a second Esc, meant as "no" or left over from closing the
            // info screen, and a held Q, as the answer, and the export was lost.
            (string root, string[] tunes) = Fixtures.ShortTuneCollection(env.Scratch, "quit-export", ["A.sid"], songs: 1, length: "0:01");
            using var session = new PlayerSession(new SidPlayer(env.Roms), new AppConfiguration { HvscRootFolder = root, AutoAdvance = false }, env.Roms);
            session.LoadTune(tunes[0]);

            // With no export, Q quits at once; the prerender of a load is no export.
            var idle = new PlayerApp(session, null, null);
            idle.Dispatch(ConsoleKey.Q);
            // One Esc too many after closing the browser must not end the music.
            var escaped = new PlayerApp(session, null, null);
            escaped.Dispatch(ConsoleKey.Escape);
            bool escapeAsks = !escaped.Quitting && escaped.StatusMessage == "Esc again quits, or Q.";
            escaped.Dispatch(ConsoleKey.Escape);
            bool quitAtOnce = idle.Quitting && escapeAsks && escaped.Quitting;

            // A long render to a file in the scratch folder stands in for K, which
            // writes to LocalAppData.
            session.Player.StartCacheRender(TimeSpan.FromMinutes(5), Path.Combine(env.Scratch, "quit.wav"));
            var app = new PlayerApp(session, null, null);
            ConsoleKey[] keys = [ConsoleKey.Q, ConsoleKey.Escape, ConsoleKey.Escape, ConsoleKey.Escape, ConsoleKey.Q, ConsoleKey.Q, ConsoleKey.Spacebar];
            var answers = new List<string?>();
            foreach (ConsoleKey key in keys)
            {
                app.Dispatch(key);
                answers.Add(app.StatusMessage);
            }
            bool keptOn = !app.Quitting && session.ExportInProgress is not null;

            const string NotQuitting = "Not quitting; the WAV export carries on.";
            bool Asked(string? s) => s is not null
                && s.StartsWith("Y quits and discards the WAV export; any other key carries on. ", StringComparison.Ordinal)
                && s.EndsWith(".wav is still being written.", StringComparison.Ordinal);
            bool pattern = Asked(answers[0]) && answers[1] == NotQuitting
                && Asked(answers[2]) && answers[3] == NotQuitting
                && Asked(answers[4]) && answers[5] == NotQuitting
                && answers[6] is "Paused." or "Playing.";

            app.Dispatch(ConsoleKey.Q);
            app.Dispatch(ConsoleKey.Y);
            bool quitOnY = app.Quitting;

            // Asked, then the export ends before the answer. Esc is still the answer
            // "no" to the question on screen and must not quit; any other key runs
            // as itself.
            var lateEsc = new PlayerApp(session, null, null);
            lateEsc.Dispatch(ConsoleKey.Q);
            bool askedLate = Asked(lateEsc.StatusMessage);
            session.Player.CancelCacheRender();
            Fixtures.WaitWhileRendering(session.Player, TimeSpan.FromSeconds(30));
            lateEsc.Dispatch(ConsoleKey.Escape);
            string? escAfterEnd = lateEsc.StatusMessage;

            session.Player.StartCacheRender(TimeSpan.FromMinutes(5), Path.Combine(env.Scratch, "quit-late.wav"));
            var late = new PlayerApp(session, null, null);
            late.Dispatch(ConsoleKey.Q);
            askedLate &= Asked(late.StatusMessage);
            session.Player.CancelCacheRender();
            Fixtures.WaitWhileRendering(session.Player, TimeSpan.FromSeconds(30));
            late.Dispatch(ConsoleKey.Spacebar);
            string? afterEnd = late.StatusMessage;

            answers.ForEach(a => Console.WriteLine($"          {a}"));
            Console.WriteLine($"          Esc after the export ended: {escAfterEnd}  Space: {afterEnd}");
            return quitAtOnce && keptOn && pattern && quitOnY && askedLate
                && !lateEsc.Quitting && escAfterEnd == "The WAV export has ended; not quitting."
                && afterEnd is "Paused." or "Playing." && !late.Quitting;
        }, "asked on Q and Esc, \"Not quitting\" for the next key unless it is Y, Space playing on; Y quits; once the export has ended Space just plays");

        r.Check("auto-advance moves on at the HVSC length: the next subtune, then the next file, then stops", () =>
        {
            (string root, string[] tunes) = Fixtures.ShortTuneCollection(env.Scratch, "advance", ["A.sid", "B.sid"], songs: 2, length: "0:01");
            using var session = new PlayerSession(new SidPlayer(env.Roms), new AppConfiguration { HvscRootFolder = root }, env.Roms);
            var clock = System.Diagnostics.Stopwatch.StartNew();   // before the load, which starts the first song
            session.LoadTune(tunes[0]);
            session.SyncPlaybackState();

            // Four one-second songs; the margin is for a slow runner, where every
            // load and prerender start takes a while. Timed too: an advance that came
            // early, on the rendered rather than the heard position say, would have
            // cut every song short and still produced these four events in order.
            // A song starts inside the poll that reports the end of the one before
            // and ends inside the poll that reports its own end, so it played at
            // most from the start of the one to the end of the other. Stamping a
            // report when its poll returned failed on a busy machine, where the poll
            // that loads the next song can take most of a second.
            List<(string Message, TimeSpan Start, TimeSpan End)> timed = PollTimed(session, clock, TimeSpan.FromSeconds(40), stopAfter: 4);
            timed.ForEach(e => Console.WriteLine($"          {e.Start.TotalSeconds,4:0.0}-{e.End.TotalSeconds:0.0} s  {e.Message}"));
            if (timed.Count < 4)
            {
                // Said rather than skipped: a device starved by a busy machine and a
                // render thread that stopped feeding it both look like a slow clock.
                // The song began inside the last reporting poll, so this errs high.
                TimeSpan songStart = timed.Count > 0 ? timed[^1].End : TimeSpan.Zero;
                double rate = session.Player.CurrentTime.TotalSeconds / Math.Max(0.001, (clock.Elapsed - songStart).TotalSeconds);
                Console.WriteLine($"          {timed.Count} of 4 events; the song being heard played at {rate:P0} of real time, playing {session.Player.IsPlaying}");
            }
            List<string> events = timed.Select(e => e.Message).ToList();
            bool paced = timed.Count == 4
                && timed[0].End >= TimeSpan.FromSeconds(0.8)
                && timed.Zip(timed.Skip(1)).All(pair => pair.Second.End - pair.First.Start >= TimeSpan.FromSeconds(0.8));
            return paced && events.Count == 4
                && events[0].Contains("Subtune 2 of 2", StringComparison.Ordinal)
                && events[1].Contains("B.sid", StringComparison.Ordinal)
                && events[2].Contains("Subtune 2 of 2", StringComparison.Ordinal)
                && events[3].Contains("last tune in the folder", StringComparison.Ordinal)
                && session.CurrentFile == tunes[1] && !session.Player.IsPlaying;
        }, "four events about a second apart: subtune 2, B.sid, its subtune 2, then a stop at the end of the folder");

        r.Check("with auto-advance off a song plays on past its HVSC length", () =>
        {
            (string root, string[] tunes) = Fixtures.ShortTuneCollection(env.Scratch, "no-advance", ["A.sid"], songs: 2, length: "0:01");
            using var session = new PlayerSession(new SidPlayer(env.Roms), new AppConfiguration { HvscRootFolder = root, AutoAdvance = false }, env.Roms);
            session.LoadTune(tunes[0]);
            session.SyncPlaybackState();

            List<string> events = PollFor(session, TimeSpan.FromSeconds(2), stopAfter: 1);
            return events.Count == 0 && session.Player.IsPlaying
                && session.Player.CurrentInfo.CurrentSong == 1
                && session.Player.CurrentTime > TimeSpan.FromSeconds(1.2);
        }, "no event, still playing subtune 1 well past its one-second length");

        r.Check("PgDn and PgUp step through the folder, wrap at the ends, and step over a file that will not load", () =>
        {
            (string root, string[] tunes) = Fixtures.ShortTuneCollection(env.Scratch, "stepping", ["A.sid", "B.sid", "C.sid"], songs: 1, length: "0:30");
            string folder = Path.GetDirectoryName(tunes[0])!;
            File.WriteAllBytes(Path.Combine(folder, "Bb.sid"), "PSID"u8.ToArray());   // sorts between B and C
            File.WriteAllBytes(Path.Combine(folder, "notes.txt"), []);

            using var session = new PlayerSession(new SidPlayer(env.Roms), new AppConfiguration { HvscRootFolder = root }, env.Roms);
            session.LoadTune(tunes[0]);
            session.StepFile(+1);
            bool b = session.CurrentFile == tunes[1];

            bool brokenRefused = false;
            try { session.StepFile(+1); }
            catch (InvalidOperationException) { brokenRefused = true; }
            bool stillB = session.CurrentFile == tunes[1] && session.Player.IsPlaying;

            session.StepFile(+1);
            bool c = session.CurrentFile == tunes[2];
            session.StepFile(+1);
            bool wrappedForward = session.CurrentFile == tunes[0];
            session.StepFile(-1);
            bool wrappedBack = session.CurrentFile == tunes[2];
            return b && brokenRefused && stillB && c && wrappedForward && wrappedBack;
        }, "A, B, the broken Bb refused with B still playing, C, then A and C again across the wrap");

        r.Check("a tune that crashes the emulated CPU while starting cannot be played on from the halted engine", () =>
        {
            // play() primed without marking the engine exhausted, so the next Space
            // primed again from a CPU that had halted, which "rendered" silence or a
            // stuck tone while the screen said Playing.
            string jam = Path.Combine(env.Scratch, "jam-at-init.sid");
            File.WriteAllBytes(jam, Fixtures.JamAtInitPsid());
            using var session = new PlayerSession(new SidPlayer(env.Roms), new AppConfiguration { HvscRootFolder = null }, env.Roms);
            string loaded = session.LoadTune(jam);
            string? retry = null;
            try
            {
                session.TogglePlay();
            }
            catch (InvalidOperationException ex)
            {
                retry = ex.Message;
            }

            Console.WriteLine($"          {loaded}");
            Console.WriteLine($"          {retry}");
            return loaded.Contains("could not start: Illegal instruction", StringComparison.Ordinal)
                && retry is not null && retry.Contains("Press S", StringComparison.Ordinal)
                && !session.Player.IsPlaying;
        }, "the load reports the illegal instruction, and Space then refuses with \"Press S\" instead of playing");

        r.Check("auto-advance steps over a tune that crashes partway through, as it does over one that will not load", () =>
        {
            (string root, string[] tunes) = Fixtures.ShortTuneCollection(env.Scratch, "crash-advance", ["A.sid", "B.sid"], songs: 1, length: "0:30",
                content: i => i == 0 ? Fixtures.JamPsid() : null);
            using var session = new PlayerSession(new SidPlayer(env.Roms), new AppConfiguration { HvscRootFolder = root }, env.Roms);
            session.LoadTune(tunes[0]);
            session.SyncPlaybackState();

            List<string> events = PollFor(session, TimeSpan.FromSeconds(20), stopAfter: 1);
            events.ForEach(e => Console.WriteLine($"          {e}"));
            return events.Count == 1
                && events[0].StartsWith("Playback stopped: Illegal instruction", StringComparison.Ordinal)
                && events[0].Contains("B.sid", StringComparison.Ordinal)
                && session.CurrentFile == tunes[1] && session.Player.IsPlaying;
        }, "the failure is named and B.sid plays next");

        r.Check("a volume change is written a second after the last +/- press, without quitting", () =>
        {
            // Only quitting wrote it, so Ctrl+C, a closed window or a crash lost it.
            var clock = new SettingsClock();
            using var session = new PlayerSession(new SidPlayer(env.Roms), new AppConfiguration { AutoAdvance = false }, env.Roms)
                { SettingsClock = clock };
            session.TrySaveConfig();
            session.AdjustVolume(+1);
            clock.Advance(TimeSpan.FromMilliseconds(999));
            session.AdjustVolume(+1);
            clock.Advance(TimeSpan.FromMilliseconds(999));
            string? early = session.SaveSettledSettings();
            float before = AppConfigStore.LoadFrom(AppConfigStore.ConfigPath).Item1.Volume;
            clock.Advance(TimeSpan.FromMilliseconds(1));
            string? settled = session.SaveSettledSettings();
            float after = AppConfigStore.LoadFrom(AppConfigStore.ConfigPath).Item1.Volume;
            Console.WriteLine($"          on disk {before} at 999 ms, {after} at 1000 ms after the last press");
            return early is null && settled is null && Math.Abs(before - 1.0f) < 1e-4 && Math.Abs(after - 1.1f) < 1e-4;
        }, "100% on disk right after two + presses, 110% a second later");

        r.Check("the help lists every command, and keys are found by character where the layout moves them", () =>
        {
            // '?' is Oem2 on a US layout, Shift+ß on a German one and no ConsoleKey
            // on a Unix terminal; R was in no key hint at all.
            using var session = new PlayerSession(new SidPlayer(env.Roms), new AppConfiguration(), env.Roms);
            var app = new PlayerApp(session, null, null);
            IReadOnlyList<string> help = app.HelpLines();
            string[] labels = app.CommandLabels.ToArray();
            string? usQuestion = app.LabelFor(new ConsoleKeyInfo('?', ConsoleKey.Oem2, shift: true, alt: false, control: false));
            string? germanQuestion = app.LabelFor(new ConsoleKeyInfo('?', ConsoleKey.Oem4, shift: true, alt: false, control: false));
            string? unixQuestion = app.LabelFor(new ConsoleKeyInfo('?', 0, shift: false, alt: false, control: false));
            string? f1 = app.LabelFor(new ConsoleKeyInfo('\0', ConsoleKey.F1, shift: false, alt: false, control: false));
            string? k = app.LabelFor(new ConsoleKeyInfo('k', ConsoleKey.K, shift: false, alt: false, control: false));
            string? slash = app.LabelFor(new ConsoleKeyInfo('/', ConsoleKey.Divide, shift: false, alt: false, control: false));
            string? germanSlash = app.LabelFor(new ConsoleKeyInfo('/', ConsoleKey.D7, shift: true, alt: false, control: false));
            string? seven = app.LabelFor(new ConsoleKeyInfo('7', ConsoleKey.D7, shift: false, alt: false, control: false));
            return labels.Length >= 20 && labels.All(label => help.Any(line => line.StartsWith($"  {label,-10} ", StringComparison.Ordinal)))
                && labels.Contains("R") && labels.Contains("L")
                && usQuestion == "F1 or ?" && germanQuestion == "F1 or ?" && unixQuestion == "F1 or ?" && f1 == "F1 or ?"
                && k == "K" && slash == "F or /" && germanSlash == "F or /" && seven == "0-9"
                && MainScreen.KeyHints.All(hint => hint.Contains("F1", StringComparison.Ordinal));
        }, "every command's label starts a help line, ? and F1 open the help on every layout, K is still K, every hint names F1");

        r.Check("a dialog's wait keeps auto-advance going, and keeps what happened for when the dialog closes", () =>
        {
            // Every dialog blocked in ReadKey: a song that reached its length while
            // the browser was open played on until it closed.
            (string root, string[] tunes) = Fixtures.ShortTuneCollection(env.Scratch, "dialog-idle", ["A.sid", "B.sid"], songs: 1, length: "0:01");
            using var session = new PlayerSession(new SidPlayer(env.Roms), new AppConfiguration { HvscRootFolder = root }, env.Roms);
            session.LoadTune(tunes[0]);
            session.SyncPlaybackState();
            var app = new PlayerApp(session, null, null);
            DateTime deadline = DateTime.UtcNow.AddSeconds(15);
            while (DateTime.UtcNow < deadline && session.CurrentFile == tunes[0])
            {
                app.IdleForChecks();
                Thread.Sleep(40);
            }
            string? meanwhile = app.MeanwhileForChecks;
            Console.WriteLine($"          {meanwhile}");
            return session.CurrentFile == tunes[1] && meanwhile is not null
                && meanwhile.Contains("End of song", StringComparison.Ordinal) && meanwhile.Contains("B.sid", StringComparison.Ordinal);
        }, "B.sid loads from the wait at A.sid's length, and \"End of song ... Now B.sid.\" is kept for the status");

        r.Check("the last tune and subtune are reopened at startup, paused, and a subtune it no longer has falls back", () =>
        {
            // Every load saved the tune, but the player opened on "No tune", and the
            // subtune was kept nowhere.
            (string root, string[] tunes) = Fixtures.ShortTuneCollection(env.Scratch, "resume", ["A.sid"], songs: 3, length: "0:30");
            using var session = new PlayerSession(new SidPlayer(env.Roms),
                new AppConfiguration { HvscRootFolder = root, LastSidFile = tunes[0], LastSubtune = 2 }, env.Roms);
            var app = new PlayerApp(session, Startup.LoadedMessage, null);
            app.RunStart(new StartRequest.Resume());
            string reopened = app.StatusMessage ?? "";
            bool atTwo = session.Player.CurrentInfo.CurrentSong == 2 && !session.Player.IsPlaying && session.CurrentFile == tunes[0];

            using var other = new PlayerSession(new SidPlayer(env.Roms),
                new AppConfiguration { HvscRootFolder = root, LastSidFile = tunes[0], LastSubtune = 9 }, env.Roms);
            var fallback = new PlayerApp(other, "settings.json could not be parsed.", null);
            fallback.RunStart(new StartRequest.Resume());
            string fellBack = fallback.StatusMessage ?? "";

            using var played = new PlayerSession(new SidPlayer(env.Roms), new AppConfiguration { HvscRootFolder = root }, env.Roms);
            new PlayerApp(played, null, null).RunStart(new StartRequest.PlayFile(tunes[0], 3));

            Console.WriteLine($"          {reopened}");
            Console.WriteLine($"          {fellBack}");
            return atTwo && reopened.StartsWith("Reopened A.sid, subtune 2 of 3. Space plays.", StringComparison.Ordinal)
                && !reopened.Contains("Config loaded", StringComparison.Ordinal)
                && other.Player.CurrentInfo.CurrentSong == 1 && fellBack.Contains("subtune 1 of 3", StringComparison.Ordinal)
                && fellBack.EndsWith("settings.json could not be parsed.", StringComparison.Ordinal)
                && played.Player.CurrentInfo.CurrentSong == 3 && played.Player.IsPlaying;
        }, "subtune 2 of 3, not playing, in place of \"Config loaded\"; subtune 9 of 3 opens song 1 and keeps a startup warning; a tune given on the command line plays from its subtune");

        r.Check("the subtune is written a second after N, P or auto-advance change it, for the next start", () =>
        {
            (string root, string[] tunes) = Fixtures.ShortTuneCollection(env.Scratch, "subtune-save", ["A.sid"], songs: 3, length: "0:30");
            var clock = new SettingsClock();
            using var session = new PlayerSession(new SidPlayer(env.Roms), new AppConfiguration { HvscRootFolder = root, AutoAdvance = false }, env.Roms)
                { SettingsClock = clock };
            session.LoadTune(tunes[0]);
            session.StepSubtune(+1);
            clock.Advance(TimeSpan.FromMilliseconds(999));
            session.StepSubtune(+1);
            clock.Advance(TimeSpan.FromMilliseconds(999));
            string? early = session.SaveSettledSettings();
            int before = AppConfigStore.LoadFrom(AppConfigStore.ConfigPath).Item1.LastSubtune;
            clock.Advance(TimeSpan.FromMilliseconds(1));
            string? settled = session.SaveSettledSettings();
            int after = AppConfigStore.LoadFrom(AppConfigStore.ConfigPath).Item1.LastSubtune;
            Console.WriteLine($"          on disk {before} at 999 ms, {after} at 1000 ms after the second N");
            return early is null && settled is null && before == 1 && after == 3;
        }, "subtune 1 on disk right after the load and two N presses, 3 a second later");

        r.Check("a subtune can be picked by number: at once below 10 subtunes, with a second digit from there", () =>
        {
            // Subtune 14 of a game file took 13 presses of N, each resetting the engine.
            (string root, string[] tunes) = Fixtures.ShortTuneCollection(env.Scratch, "digits", ["A.sid", "B.sid"], songs: 3, length: "0:30",
                content: i => i == 0 ? null : Fixtures.SilentPsid(songs: 12));
            using var session = new PlayerSession(new SidPlayer(env.Roms), new AppConfiguration { HvscRootFolder = root, AutoAdvance = false }, env.Roms);
            var app = new PlayerApp(session, null, null);
            static ConsoleKeyInfo Digit(char c) => new(c, ConsoleKey.D0 + (c - '0'), shift: false, alt: false, control: false);
            int Song() => session.Player.CurrentInfo.CurrentSong;

            session.LoadTune(tunes[0]);
            long generation = session.RenderGeneration;
            string outOfRange = session.SelectSubtune(4);
            string current = session.SelectSubtune(1);
            bool untouched = session.RenderGeneration == generation && Song() == 1;
            app.Dispatch(Digit('3'));
            bool atOnce = Song() == 3;

            session.LoadTune(tunes[1]);
            app.Dispatch(Digit('1'));
            string? waiting = app.StatusMessage;
            bool held = Song() == 1 && waiting == "Subtune 1_";
            app.Dispatch(Digit('2'));
            bool twelve = Song() == 12;
            app.Dispatch(Digit('5'));
            app.ApplyTypedSubtuneForChecks();
            bool five = Song() == 5;
            app.Dispatch(Digit('2'));
            app.Dispatch(ConsoleKey.A);          // any other command abandons the number
            app.ApplyTypedSubtuneForChecks();
            bool abandoned = Song() == 5;

            Console.WriteLine($"          {outOfRange} / {current}");
            return outOfRange.Contains("subtunes 1 to 3", StringComparison.Ordinal) && current.Contains("is the one loaded", StringComparison.Ordinal)
                && untouched && atOnce && held && twelve && five && abandoned;
        }, "4 of 3 refused, the current one left alone, 3 at once; on 12 subtunes 1 waits, 1 2 is 12, a lone 5 applies after the wait, another key drops it");

        r.Check("the terminal accepts three-digit songs without losing shorter selections", () =>
        {
            string file = Path.Combine(env.Scratch, "many-songs.sid");
            File.WriteAllBytes(file, Fixtures.SilentPsid(songs: 256));
            using var session = new PlayerSession(new SidPlayer(env.Roms),
                new AppConfiguration { HvscRootFolder = null, AutoAdvance = false }, env.Roms);
            session.Reopen(file, 1);
            var app = new PlayerApp(session, null, null);
            void Type(string digits)
            {
                foreach (char c in digits)
                    app.Dispatch(new ConsoleKeyInfo(c, ConsoleKey.D0 + (c - '0'), false, false, false));
            }
            Type("25");
            if (session.Player.CurrentInfo.CurrentSong != 1 || app.StatusMessage != "Subtune 25_")
                return false;
            Type("6");
            if (session.Player.CurrentInfo.CurrentSong != 256)
                return false;
            Type("12");
            app.ApplyTypedSubtuneForChecks();
            return session.Player.CurrentInfo.CurrentSong == 12;
        }, "256 selects the final song, 12 is applied after the digit timeout");

        r.Check("seeking restarts a prerender that is not there, and moves by the step asked for", () =>
        {
            // ←/→ answered "Start PCM cache rendering first with K", the WAV export,
            // after X or a render that never started.
            (string root, string[] tunes) = Fixtures.ShortTuneCollection(env.Scratch, "seek-restart", ["A.sid"], songs: 1, length: "0:20");
            using var session = new PlayerSession(new SidPlayer(env.Roms), new AppConfiguration { HvscRootFolder = root, AutoAdvance = false }, env.Roms);
            session.LoadTune(tunes[0]);
            string cancelled = session.CancelRender();
            Fixtures.WaitWhileRendering(session.Player, TimeSpan.FromSeconds(30));
            long generation = session.RenderGeneration;

            string restarted = session.Seek(TimeSpan.FromSeconds(30));
            bool again = session.RenderGeneration != generation && session.Player.CacheInfo.Enabled;
            if (!Fixtures.WaitWhileRendering(session.Player, TimeSpan.FromSeconds(60)).Complete)
                return false;

            string forward = session.Seek(TimeSpan.FromSeconds(15));
            TimeSpan at = session.Player.CacheInfo.Position;
            string back = session.Seek(TimeSpan.FromSeconds(-30));
            TimeSpan start = session.Player.CacheInfo.Position;
            Console.WriteLine($"          {restarted} | {forward} | {back}");
            return cancelled.Contains("render it again", StringComparison.Ordinal)
                && restarted.StartsWith("Rendering the PCM cache again.", StringComparison.Ordinal) && again
                && at >= TimeSpan.FromSeconds(14) && at <= TimeSpan.FromSeconds(20)
                && start < TimeSpan.FromSeconds(1) && !back.Contains("with K", StringComparison.Ordinal);
        }, "after X a seek renders again and says so; +15 s lands about there, -30 s clamps to the start");

        r.Check("N or P on a tune with one subtune keeps it playing, with its cache and position", () =>
        {
            // 92% of HVSC has one subtune. Stepping "to" it reloaded the engine: the
            // song started over, its finished prerender went, and an export with it.
            string one = Path.Combine(env.Scratch, "one-song.sid");
            File.WriteAllBytes(one, Fixtures.SilentPsid(songs: 1));
            using var session = new PlayerSession(new SidPlayer(env.Roms), new AppConfiguration { AutoAdvance = false }, env.Roms);
            session.LoadTune(one);
            long generation = session.RenderGeneration;
            Thread.Sleep(300);
            TimeSpan before = session.Player.CurrentTime;
            ulong rendered = session.Player.CacheInfo.RenderedSamples;
            string next = session.StepSubtune(+1);
            string previous = session.StepSubtune(-1);

            // A reload would have started the prerender, and the clock, from zero.
            Console.WriteLine($"          {next}");
            return next.Contains("only one subtune", StringComparison.Ordinal) && previous == next
                && session.RenderGeneration == generation && session.Player.CacheInfo.RenderedSamples >= rendered
                && session.Player.IsPlaying && session.Player.CurrentTime >= before;
        }, "a message that the tune has one subtune; the render generation, the prerender's progress and the clock carry on");

        r.Check("a PSID v5 tune's own song lengths stand in where HVSC has none", () =>
        {
            // libsidplayfp 3.2 reads them; the player knew only Songlengths.md5, so such a
            // tune outside HVSC played on past its end and prerendered three minutes.
            string v5 = Path.Combine(env.Scratch, "own-lengths.sid");
            File.WriteAllBytes(v5, Fixtures.PsidV5WithSongLengths());
            using var session = new PlayerSession(new SidPlayer(env.Roms), new AppConfiguration { HvscRootFolder = null, AutoAdvance = false }, env.Roms);
            session.LoadTune(v5);
            TimeSpan? first = session.CurrentSongLength;
            TimeSpan prerendered = session.Player.CacheInfo.Total;
            session.StepSubtune(+1);
            TimeSpan? second = session.CurrentSongLength;
            Console.WriteLine($"          subtune 1: {first}, prerendering {prerendered}; subtune 2: {second}");
            return first == TimeSpan.FromMilliseconds(7500) && second == TimeSpan.FromSeconds(62)
                && prerendered == TimeSpan.FromMilliseconds(7500);
        }, "0:07.5 for subtune 1, also the prerender's length, and 1:02 for subtune 2");

        r.Check("N takes the new subtune's STIL text from the entry already loaded", () =>
        {
            // Checked only on HvscTuneMetadata.WithSubtune before, which cannot reload,
            // so a session reading the databases again on every subtune change passed.
            // STIL.txt is gone after the load here, and a reload would find nothing.
            (string root, string[] tunes) = Fixtures.ShortTuneCollection(env.Scratch, "stil-subtune", ["A.sid"], songs: 2, length: "0:30");
            string stil = Path.Combine(root, "DOCUMENTS", "STIL.txt");
            File.WriteAllText(stil, "/MUSICIANS/T/A.sid\n(#1)\nCOMMENT: the first song\n(#2)\nCOMMENT: the second song\n", SidCharset.HvscDocuments);
            using var session = new PlayerSession(new SidPlayer(env.Roms), new AppConfiguration { HvscRootFolder = root, AutoAdvance = false }, env.Roms);
            session.LoadTune(tunes[0]);
            bool first = session.Hvsc.Stil?.CurrentSubtuneLines.Any(line => line.Contains("the first song", StringComparison.Ordinal)) == true;

            File.Move(stil, stil + ".gone");
            session.StepSubtune(+1);
            bool second = session.Hvsc.Stil?.CurrentSubtuneLines.Any(line => line.Contains("the second song", StringComparison.Ordinal)) == true;
            return first && second;
        }, "subtune 1 shows its (#1) block, and after N subtune 2 its (#2) block, with STIL.txt renamed in between");

        r.Check("auto-advance plays the subtunes below a tune's default song before it moves on", () =>
        {
            // It counted upward from the default song and then went to the next file,
            // so a tune whose default is 12 of 13 never had 1 to 11 played.
            (string root, string[] tunes) = Fixtures.ShortTuneCollection(env.Scratch, "wrap", ["A.sid", "B.sid"], songs: 3, length: "0:01",
                content: i => i == 0 ? Fixtures.SilentPsid(songs: 3, startSong: 2) : null);
            using var session = new PlayerSession(new SidPlayer(env.Roms), new AppConfiguration { HvscRootFolder = root }, env.Roms);
            session.LoadTune(tunes[0]);
            bool startedOnDefault = session.Player.CurrentInfo.CurrentSong == 2;
            session.SyncPlaybackState();

            List<string> events = PollFor(session, TimeSpan.FromSeconds(30), stopAfter: 3);
            events.ForEach(e => Console.WriteLine($"          {e}"));
            return startedOnDefault && events.Count == 3
                && events[0].Contains("Subtune 3 of 3", StringComparison.Ordinal)
                && events[1].Contains("Subtune 1 of 3", StringComparison.Ordinal)
                && events[2].Contains("B.sid", StringComparison.Ordinal);
        }, "from the default subtune 2: subtune 3, then 1, then the next file");

        r.Check("a subtune picked with N or P starts auto-advance's round of the file", () =>
        {
            // The round ended on getting back to the default song, so P from the
            // default 2 played subtune 1 and then left the file: 2 and 3 never played.
            (string root, string[] tunes) = Fixtures.ShortTuneCollection(env.Scratch, "picked", ["A.sid", "B.sid"], songs: 3, length: "0:01",
                content: i => i == 0 ? Fixtures.SilentPsid(songs: 3, startSong: 2) : null);
            using var session = new PlayerSession(new SidPlayer(env.Roms), new AppConfiguration { HvscRootFolder = root }, env.Roms);
            session.LoadTune(tunes[0]);
            session.StepSubtune(-1);
            bool picked = session.Player.CurrentInfo.CurrentSong == 1;
            session.SyncPlaybackState();

            List<string> events = PollFor(session, TimeSpan.FromSeconds(30), stopAfter: 3);
            events.ForEach(e => Console.WriteLine($"          {e}"));
            return picked && events.Count == 3
                && events[0].Contains("Subtune 2 of 3", StringComparison.Ordinal)
                && events[1].Contains("Subtune 3 of 3", StringComparison.Ordinal)
                && events[2].Contains("B.sid", StringComparison.Ordinal);
        }, "from subtune 1, picked with P below the default 2: subtune 2, then 3, then the next file");

        r.Check("PgDn and PgUp from a tune whose file has gone go to its old neighbours", () =>
        {
            // The loaded file was no longer in the listing, so PgDn went back to the
            // folder's first file and auto-advance took it for the end of the folder.
            (string root, string[] tunes) = Fixtures.ShortTuneCollection(env.Scratch, "gone", ["A.sid", "B.sid", "C.sid"], songs: 1, length: "0:30");
            byte[] middle = File.ReadAllBytes(tunes[1]);
            using var session = new PlayerSession(new SidPlayer(env.Roms), new AppConfiguration { HvscRootFolder = root }, env.Roms);

            session.LoadTune(tunes[1]);
            File.Delete(tunes[1]);
            session.StepFile(+1);
            bool forward = session.CurrentFile == tunes[2];

            File.WriteAllBytes(tunes[1], middle);
            session.LoadTune(tunes[1]);
            File.Delete(tunes[1]);
            session.StepFile(-1);
            bool back = session.CurrentFile == tunes[0];
            return forward && back;
        }, "with B.sid deleted while it played, PgDn loads C.sid and PgUp loads A.sid");

        r.Check("looping the folder goes round past its last file, and a folder of one tune plays it again", () =>
        {
            // PgDn wrapped at the folder's end, but auto-advance stopped there.
            (string root, string[] tunes) = Fixtures.ShortTuneCollection(env.Scratch, "loop", ["A.sid", "B.sid"], songs: 1, length: "0:01");
            using var session = new PlayerSession(new SidPlayer(env.Roms), new AppConfiguration { HvscRootFolder = root, PlayOrder = PlayOrders.FolderLoop }, env.Roms);
            session.LoadTune(tunes[1]);
            session.SyncPlaybackState();
            List<string> events = PollFor(session, TimeSpan.FromSeconds(8), stopAfter: 1);
            bool wrapped = session.CurrentFile == tunes[0];

            (string oneRoot, string[] one) = Fixtures.ShortTuneCollection(env.Scratch, "loop-one", ["Only.sid"], songs: 1, length: "0:01");
            using var single = new PlayerSession(new SidPlayer(env.Roms), new AppConfiguration { HvscRootFolder = oneRoot, PlayOrder = PlayOrders.FolderLoop }, env.Roms);
            single.LoadTune(one[0]);
            single.SyncPlaybackState();
            List<string> again = PollFor(single, TimeSpan.FromSeconds(8), stopAfter: 1);
            events.Concat(again).ToList().ForEach(e => Console.WriteLine($"          {e}"));
            return wrapped && events.Count == 1 && events[0].Contains("Now A.sid", StringComparison.Ordinal)
                && again.Count == 1 && again[0].Contains("Now Only.sid", StringComparison.Ordinal) && single.Player.IsPlaying;
        }, "B.sid moves on to A.sid; Only.sid starts over and keeps playing");

        r.Check("shuffling plays every file of the folder once before any repeats, and PgUp goes back", () =>
        {
            (string root, string[] tunes) = Fixtures.ShortTuneCollection(env.Scratch, "shuffle", ["A.sid", "B.sid", "C.sid", "D.sid"], songs: 1, length: "0:30");
            using var session = new PlayerSession(new SidPlayer(env.Roms),
                new AppConfiguration { HvscRootFolder = root, AutoAdvance = false, PlayOrder = PlayOrders.ShuffleFolder }, env.Roms)
            { Dice = new Random(7) };
            session.LoadTune(tunes[0]);
            var seen = new List<string> { tunes[0] };
            for (int i = 0; i < 3; i++)
            {
                session.StepFile(+1);
                seen.Add(session.CurrentFile!);
            }

            bool everyOnce = seen.Distinct(StringComparer.Ordinal).Count() == 4;
            string last = seen[^1];
            string previous = seen[^2];
            session.StepFile(-1);
            bool back = session.CurrentFile == previous;
            session.StepFile(+1);   // a new round, without the file playing
            bool newRound = session.CurrentFile != previous;

            string first = session.CurrentFile!;
            while (session.StepFile(-1) is not "There is no earlier tune to go back to.") { }
            Console.WriteLine($"          {string.Join(" ", seen.Select(Path.GetFileName))} back to {Path.GetFileName(previous)}");
            return everyOnce && back && newRound && session.CurrentFile == tunes[0] && last != previous && first.Length > 0;
        }, "A then the other three in some order, PgUp returns to the one before, and back to the first tune and no further");

        r.Check("PgUp in shuffle skips unavailable history entries without losing the previous tune", () =>
        {
            (string root, string[] tunes) = Fixtures.ShortTuneCollection(env.Scratch, "shuffle-history", ["A.sid", "B.sid", "C.sid"], 1, "0:03");
            using var session = new PlayerSession(new SidPlayer(env.Roms),
                new AppConfiguration { HvscRootFolder = root, AutoAdvance = false, PlayOrder = PlayOrders.ShuffleFolder }, env.Roms);
            foreach (string file in tunes)
                session.Reopen(file, 1);
            File.Delete(tunes[1]);
            string back = session.StepFile(-1);
            if (session.CurrentFile != tunes[0] || !back.Contains("Skipped 1 file", StringComparison.Ordinal)
                || session.StepFile(-1) != "There is no earlier tune to go back to.")
                return false;

            session.Reopen(tunes[2], 1);
            File.Delete(tunes[0]);
            string none = session.StepFile(-1);
            return session.CurrentFile == tunes[2] && none.Contains("Skipped 1 file", StringComparison.Ordinal)
                && session.StepFile(-1) == "There is no earlier tune to go back to.";
        }, "after A, B, C and deleting B, reach A, then keep the current tune when no earlier file survives");

        r.Check("shuffling all of HVSC plays only tunes that are there, and Z leaves that order out without a collection", () =>
        {
            (string root, string[] tunes) = Fixtures.ShortTuneCollection(env.Scratch, "shuffle-hvsc", ["A.sid", "B.sid"], songs: 1, length: "0:30");
            string database = Path.Combine(root, "DOCUMENTS", "Songlengths.md5");
            File.AppendAllText(database, "; /MUSICIANS/T/Gone.sid\nfedcba9876543210fedcba9876543210=0:30\n");
            using var session = new PlayerSession(new SidPlayer(env.Roms),
                new AppConfiguration { HvscRootFolder = root, AutoAdvance = false, PlayOrder = PlayOrders.ShuffleHvsc }, env.Roms)
            { Dice = new Random(3) };
            session.LoadTune(tunes[0]);
            session.StepFile(+1);
            bool toOther = session.CurrentFile == tunes[1];
            string back = session.StepFile(+1);   // No unheard candidate remains. Reuse A, not B or Gone.
            bool restarted = session.CurrentFile == tunes[0];
            Console.WriteLine($"          {back}");

            var cycled = new List<string>();
            using var bare = new PlayerSession(new SidPlayer(env.Roms), new AppConfiguration { HvscRootFolder = null, AutoAdvance = false }, env.Roms);
            for (int i = 0; i < 4; i++)
            {
                bare.CyclePlayOrder();
                cycled.Add(bare.Config.PlayOrder);
            }
            return toOther && restarted
                && cycled.SequenceEqual([PlayOrders.FolderLoop, PlayOrders.ShuffleFolder, PlayOrders.Folder, PlayOrders.FolderLoop]);
        }, "A, B and then A again, never Gone.sid; without a collection Z goes folder, loop, shuffle folder, back to folder");

        r.Check("auto-advance waits for a WAV export that is running, then says how the export ended", () =>
        {
            // Moving on discards the cache and the export with it. A long render to a
            // file in the scratch folder stands in for K, which writes to LocalAppData.
            (string root, string[] tunes) = Fixtures.ShortTuneCollection(env.Scratch, "export-wait", ["A.sid", "B.sid"], songs: 1, length: "0:01");
            using var session = new PlayerSession(new SidPlayer(env.Roms), new AppConfiguration { HvscRootFolder = root }, env.Roms);
            session.LoadTune(tunes[0]);
            session.SyncPlaybackState();
            session.Player.StartCacheRender(TimeSpan.FromMinutes(5), Path.Combine(env.Scratch, "wait.wav"));

            List<string> waiting = PollFor(session, TimeSpan.FromSeconds(4), stopAfter: 2);
            bool held = waiting.Count == 1
                && waiting[0].Contains("Moving on once the WAV export has finished", StringComparison.Ordinal)
                && session.CurrentFile == tunes[0];

            session.Player.CancelCacheRender();
            List<string> after = PollFor(session, TimeSpan.FromSeconds(5), stopAfter: 1);
            waiting.Concat(after).ToList().ForEach(e => Console.WriteLine($"          {e}"));
            return held && after.Count == 1
                && after[0].StartsWith("WAV export cancelled.", StringComparison.Ordinal)
                && after[0].Contains("B.sid", StringComparison.Ordinal);
        }, "one waiting message with A still loaded; after the cancel, \"WAV export cancelled. End of song ... Now B.sid.\"");

        r.Check("a seek that reaches the end of a finished cache ends the song instead of restarting it", () =>
        {
            (string root, string[] tunes) = Fixtures.ShortTuneCollection(env.Scratch, "seek-end", ["A.sid"], songs: 1, length: "0:03");
            using var session = new PlayerSession(new SidPlayer(env.Roms), new AppConfiguration { HvscRootFolder = root, AutoAdvance = false }, env.Roms);
            // Start inside the rendered interval even on a slow machine.
            // Once live playback has passed the cache, staying live is correct.
            session.Reopen(tunes[0], 1);
            if (!Fixtures.WaitWhileRendering(session.Player, TimeSpan.FromSeconds(60)).Complete)
                return false;

            session.TogglePlay();
            if (!session.Player.IsPlaying || session.Player.CacheInfo.PlayingFromCache)
                return false;
            session.Seek(+1);
            // Observe well before a restarted three-second song could finish.
            Thread.Sleep(300);
            Console.WriteLine($"          playing {session.Player.IsPlaying} at {session.Player.CurrentTime.TotalSeconds:0.00} s");
            return !session.Player.IsPlaying && session.Player.CacheInfo.PlayingFromCache
                && session.Player.CurrentTime == TimeSpan.FromSeconds(3);
        }, "stopped at the 3-second end, not playing again from 0:00");

        r.Check("a tune that crashes the emulated CPU partway through is reported, not shown as a pause", () =>
        {
            // The render thread stopped playback on a libsidplayfp failure and the
            // screen only said Stopped/Paused; the reason sat unseen in the bridge.
            string jam = Path.Combine(env.Scratch, "jam.sid");
            File.WriteAllBytes(jam, Fixtures.JamPsid());
            using var session = new PlayerSession(new SidPlayer(env.Roms), new AppConfiguration { HvscRootFolder = null }, env.Roms);
            // LoadTune already records a successful start. As in the player,
            // let Poll see the failure even if the device has drained by now.
            session.LoadTune(jam);

            var clock = System.Diagnostics.Stopwatch.StartNew();
            while (clock.Elapsed < TimeSpan.FromSeconds(10))
            {
                try
                {
                    session.Poll();
                }
                catch (InvalidOperationException ex)
                {
                    TimeSpan heard = session.Player.CurrentTime;
                    Console.WriteLine($"          after {clock.Elapsed.TotalSeconds:0.0} s, heard up to {heard.TotalSeconds:0.00} s: {ex.Message}");
                    // The audio rendered before the crash is played out first: the
                    // JAM comes on the 64th frame, 1.28 s into the tune.
                    return ex.Message.Contains("Illegal instruction", StringComparison.Ordinal)
                        && !session.Player.IsPlaying
                        && heard > TimeSpan.FromSeconds(1.0);
                }
                Thread.Sleep(40);
            }
            return false;
        }, "Poll throws \"Playback stopped: Illegal instruction ...\" after the buffered audio has played out");
    }

    /// <summary>Polls the session as the main loop does, collecting what it reports.</summary>
    private static List<string> PollFor(PlayerSession session, TimeSpan timeout, int stopAfter) =>
        PollTimed(session, System.Diagnostics.Stopwatch.StartNew(), timeout, stopAfter).Select(e => e.Message).ToList();

    /// <summary>
    /// Polls as the main loop does, stamping each report with when its poll began
    /// and returned on <paramref name="clock"/>; <paramref name="timeout"/> counts
    /// from this call.
    /// </summary>
    private static List<(string Message, TimeSpan Start, TimeSpan End)> PollTimed(PlayerSession session, System.Diagnostics.Stopwatch clock, TimeSpan timeout, int stopAfter)
    {
        List<(string, TimeSpan, TimeSpan)> events = new();
        TimeSpan deadline = clock.Elapsed + timeout;
        while (clock.Elapsed < deadline && events.Count < stopAfter)
        {
            Thread.Sleep(40);
            TimeSpan start = clock.Elapsed;
            if (session.Poll() is string message)
                events.Add((message, start, clock.Elapsed));
        }
        return events;
    }
}
