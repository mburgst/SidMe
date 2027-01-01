using System.Text.Json;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.VisualTree;
using SidMe.App;
using SidMe.Checks.Harness;
using SidMe.Config;
using SidMe.Gui;
using SidMe.Hvsc;
using SidMe.Tui;

namespace SidMe.Checks.Sections;

/// <summary>File identity, visible selections and the order followed after a choice.</summary>
internal static class LibraryChecks
{
    private static readonly JsonSerializerOptions Indented = new() { WriteIndented = true };

    internal static void Lists(CheckRunner r, TestEnv env)
    {
        r.Check("reconnected spellings disappear together when a star is removed and a replay keeps one recent row", () =>
        {
            foreach (string action in new[] { "remove", "toggle", "keep", "offline" })
            {
                string path = Path.Combine(env.Scratch, $"aliases-{action}.json");
                var first = new LibraryTune(Path.ChangeExtension(path, ".sid"), "First", "");
                var second = first with { Path = Path.ChangeExtension(path, ".SID"), Title = "Second" };
                AtomicFile.Write(path, new UserLibrary.Lists { Favourites = [first, second], Recent = [first, second] }.WriteTo);
                var library = new UserLibrary(path);
                var original = library.Snapshot(first.Path);
                if (action != "offline")
                {
                    File.WriteAllBytes(first.Path, Fixtures.SilentPsid());
                    if (!File.Exists(second.Path))
                        File.WriteAllBytes(second.Path, Fixtures.SilentPsid());
                }
                bool alias = Paths.SameFile(first.Path, second.Path);
                bool keep = action == "keep";
                bool result = action == "toggle" ? library.ToggleFavourite(first) : library.SetFavourite(first, keep);
                int expected = (alias ? 0 : 1) + (keep ? 1 : 0);
                if (result != keep || library.IsFavourite(first.Path) != keep || library.Favourites.Count != expected
                    || new UserLibrary(path).Favourites.Count != expected || original.Favourites.Count != 2)
                    return false;
                library.Played(first);
                if (library.Recent.Count != (alias ? 1 : 2) || original.Recent.Count != 2)
                    return false;
                library.Played(second);
                if (library.Recent.Count != (alias ? 1 : 2) || library.Recent[0] != second
                    || (!alias && !library.Favourites.Contains(second)))
                    return false;
            }
            return true;
        }, "remove verified aliases only, preserving offline entries, distinct files and the original snapshot");

        r.Check("a restored spelling merges before the recent limit, with or without a refresh", () =>
        {
            foreach (int total in new[] { 198, 199, 200 })
            foreach (bool refresh in new[] { false, true })
            {
                string path = Path.Combine(env.Scratch, $"restored-{total}-{refresh}.json");
                var first = new LibraryTune(Path.ChangeExtension(path, ".sid"), "First", "");
                var second = first with { Path = Path.ChangeExtension(path, ".SID"), Title = "Second" };
                var next = first with { Path = path + ".next.sid" };
                var older = Enumerable.Range(1, total - 1).Select(i => first with { Path = path + i + ".sid" }).ToList();
                AtomicFile.Write(path, new UserLibrary.Lists { Favourites = [first], Recent = [first, .. older] }.WriteTo);
                var library = new UserLibrary(path);
                library.SetFavourite(second, true);
                library.Played(second);
                var offline = library.Snapshot(second.Path);
                if (offline.Favourites.Count != 2 || offline.Recent.Count != Math.Min(total + 1, 200))
                    return false;
                File.WriteAllBytes(first.Path, []);
                if (!File.Exists(second.Path))
                    File.WriteAllBytes(second.Path, []); // distinct on a case-sensitive filesystem
                bool alias = Paths.SameFile(first.Path, second.Path);
                var stars = alias ? new[] { first } : [first, second];
                var expected = offline.Recent.Where(t => !alias || t != first).ToList();
                if (refresh)
                {
                    var online = library.Snapshot(second.Path);
                    if (!online.Favourites.SequenceEqual(stars) || !online.Recent.SequenceEqual(expected)
                        || (alias && online.Version == offline.Version))
                        return false;
                }
                library.Played(next);
                var saved = new UserLibrary(path);
                if (!saved.Favourites.SequenceEqual(stars) || !saved.Recent.SequenceEqual(expected.Prepend(next).Take(200))
                    || !library.Recent.SequenceEqual(saved.Recent) || offline.Favourites.Count != 2
                    || offline.Recent[0] != second || offline.Recent[1] != first)
                    return false;
            }
            return true;
        }, "keep the oldest star, newest replay and every distinct row that still fits");

        r.Check("a returning relative file joins its absolute row even on a case-sensitive drive", () =>
        {
            string previous = Environment.CurrentDirectory;
            try
            {
                Environment.CurrentDirectory = env.Scratch;
                string path = Path.GetFullPath("relative-pair.json");
                var legacy = new LibraryTune("relative-pair.sid", "Earlier", "");
                var full = legacy with { Path = Path.GetFullPath(legacy.Path), Title = "Later" };
                AtomicFile.Write(path, new UserLibrary.Lists { Favourites = [legacy, full], Recent = [full, legacy] }.WriteTo);
                var library = new UserLibrary(path);
                var offline = library.Snapshot(full.Path);
                File.WriteAllBytes(full.Path, []);
                var online = library.Snapshot(full.Path);
                return offline.Favourites.Count == 2 && offline.Recent.Count == 2
                    && online.Favourites.SequenceEqual([legacy with { Path = full.Path }])
                    && online.Recent.SequenceEqual([full]) && online.Version != offline.Version
                    && library.Version == online.Version;
            }
            finally { Environment.CurrentDirectory = previous; }
        });

        r.Check("a second disconnect restores only spellings that are still on disk", () =>
        {
            foreach (bool save in new[] { false, true })
            {
                string path = Path.Combine(env.Scratch, $"twice-{save}.json");
                var a = new LibraryTune(path + ".sid", "A", "");
                var b = a with { Path = path + ".SID", Title = "B" };
                var older = Enumerable.Range(1, 198).Select(i => a with { Path = path + i + ".sid" });
                AtomicFile.Write(path, new UserLibrary.Lists { Favourites = [a, b], Recent = [b, a, .. older] }.WriteTo);
                var library = new UserLibrary(path);
                var original = File.ReadAllBytes(path);
                var offline = library.Snapshot(b.Path);
                File.WriteAllBytes(a.Path, []);
                bool same = File.Exists(b.Path);
                if (!same) File.WriteAllBytes(b.Path, []);
                var online = library.Snapshot(b.Path);
                if (!online.IsFavourite || online.Favourites.Count != (same ? 1 : 2)
                    || online.Recent.Count != (same ? 199 : 200) || !File.ReadAllBytes(path).SequenceEqual(original))
                    return false;
                if (save)
                    library.Played(a with { Path = path + ".new.sid" });
                File.Delete(a.Path);
                if (!same) File.Delete(b.Path);
                var after = library.Snapshot(b.Path);
                var fresh = new UserLibrary(path).Snapshot(b.Path);
                if (after.IsFavourite != fresh.IsFavourite || !after.Favourites.SequenceEqual(fresh.Favourites)
                    || !after.Recent.SequenceEqual(fresh.Recent) || offline.Favourites.Count != 2
                    || (save && same && after.Favourites.Count != 1)
                    || (!save && (!after.IsFavourite || after.Recent.Count != 200
                        || !File.ReadAllBytes(path).SequenceEqual(original))))
                    return false;
            }
            return true;
        });

        r.Check("dense star checks allocate for candidate names only and see a hidden returning file", () =>
        {
            string folder = Directory.CreateDirectory(Path.Combine(env.Scratch, "dense-stars")).FullName;
            for (int i = 0; i < 1024; i++)
                File.WriteAllBytes(Path.Combine(folder, $"Neighbour-{i:D4}.sid"), []);
            foreach (int pairs in new[] { 7, 8, 16 })
            {
                string path = Path.Combine(env.Scratch, $"dense-stars-{pairs}.json");
                var names = Enumerable.Range(0, pairs).Select(i =>
                    new LibraryTune(Path.Combine(folder, $".Song{i}.sid"), "Song", "")).ToList();
                var others = names.Select(t => t with { Path = Path.ChangeExtension(t.Path, ".SID") }).ToList();
                AtomicFile.Write(path, new UserLibrary.Lists { Favourites = [.. names, .. others] }.WriteTo);
                var library = new UserLibrary(path);
                var before = library.Snapshot(null);
                _ = library.Snapshot(null);
                long start = GC.GetAllocatedBytesForCurrentThread();
                var idle = library.Snapshot(null);
                long cost = GC.GetAllocatedBytesForCurrentThread() - start;
                Console.WriteLine($"          {pairs} missing pairs, 1024 neighbours: {cost:N0} bytes");
                if (before.Favourites.Count != 2 * pairs || idle != before || cost > 64 * 1024)
                    return false;

                string a = names[^1].Path, b = others[^1].Path;
                File.WriteAllBytes(a, []);
                if (OperatingSystem.IsWindows())
                    File.SetAttributes(a, FileAttributes.Hidden);
                bool same = File.Exists(b);
                if (!same)
                    File.WriteAllBytes(b, []);
                var back = library.Snapshot(b);
                if (!back.IsFavourite || back.Favourites.Count != 2 * pairs - (same ? 1 : 0)
                    || back.MarkedPath != (same ? a : b))
                    return false;
                File.Delete(a);
                if (!same)
                    File.Delete(b);
                if (!library.Favourites.SequenceEqual(before.Favourites))
                    return false;
            }
            return true;
        });

        r.Check("terminal filters use the same favourites and recent list as their sampled version", () =>
        {
            string path = Path.Combine(env.Scratch, "terminal-snapshot.json");
            var a = new LibraryTune(path + ".sid", "A", "");
            var b = new LibraryTune(path + ".other.sid", "B", "");
            var writer = new UserLibrary(path);
            writer.SetFavourite(a, true);
            writer.Played(b);
            var reader = new UserLibrary(path);
            var original = reader.Snapshot(null);
            writer.SetFavourite(a, false);
            writer.Played(a);
            var oldRows = SearchScreen.Search(original, "").Entries;
            var rows = SearchScreen.Search(reader, "").Entries;
            return oldRows.Count == 2 && oldRows[0].FromFavourites && oldRows[0].Path == a.Path
                && !oldRows[1].FromFavourites && oldRows[1].Path == b.Path
                && reader.Version != original.Version && rows.Count == 2 && !rows[0].FromFavourites
                && rows[0].Path == a.Path && rows[1].Path == b.Path;
        });

        r.Check("idle library checks group missing pairs and still verify each returning file", () =>
        {
            string dir = Directory.CreateDirectory(Path.Combine(env.Scratch, "idle-pairs")).FullName;
            var checks = new UserLibrary.SpellingChecks();
            for (int i = 0; i < 320; i++)
                checks.Pair(Path.Combine(dir, $"{i}.sid"), Path.Combine(dir, $"{i}.SID"), false);
            if (checks.Changed(out var idle) || idle != (1, 0))
                return false;
            string file = Path.Combine(dir, "319.sid");
            File.WriteAllBytes(file, []);
            bool alias = File.Exists(Path.ChangeExtension(file, ".SID"));
            if (checks.Changed(out var back) != alias || back != (1, 1))
                return false;
            Directory.Move(dir, dir + "-away");
            return !checks.Changed(out var gone) && gone == (1, 0);
        });

        r.Check("one unresolved pair does not force a second player to reparse 3,000 stars", () =>
        {
            string path = Path.Combine(env.Scratch, "one-pair.json");
            var a = new LibraryTune(path + ".sid", "A", "");
            var b = a with { Path = path + ".SID", Title = "B" };
            var stars = Enumerable.Range(0, 2998).Select(i => a with { Path = path + i + ".sid" }).ToList();
            AtomicFile.Write(path, new UserLibrary.Lists { Favourites = [a, b, .. stars] }.WriteTo);
            var reader = new UserLibrary(path);
            var writer = new UserLibrary(path);
            var initial = reader.Favourites;
            writer.Played(stars[0]);
            if (!ReferenceEquals(reader.Favourites, initial) || initial.Count != 3000)
                return false;
            writer.Played(stars[1]);
            File.WriteAllBytes(a.Path, []);
            bool same = File.Exists(b.Path);
            var back = reader.Snapshot(b.Path);
            if (back.Favourites.Count != (same ? 2999 : 3000) || !back.IsFavourite || back.Recent[0] != stars[1])
                return false;
            File.Delete(a.Path);
            return reader.Favourites.SequenceEqual(initial) && reader.IsFavourite(b.Path);
        });

        r.Check("a second player shares only verified favourites across large recent-only updates", () =>
        {
            string path = Path.Combine(env.Scratch, "large-reader.json");
            var stars = Enumerable.Range(0, 3000).Select(i =>
                new LibraryTune(Path.Combine(env.Scratch, $"star-{i:D4}.sid"), $"Title {i}", "Author")).ToList();
            AtomicFile.Write(path, new UserLibrary.Lists { Favourites = stars }.WriteTo);
            var writer = new UserLibrary(path);
            var reader = new UserLibrary(path);
            var initial = reader.Snapshot(stars[0].Path);
            writer.Played(stars[1]);
            var before = reader.Snapshot(stars[0].Path);
            writer.Played(stars[2]);
            long start = GC.GetAllocatedBytesForCurrentThread();
            var after = reader.Snapshot(stars[0].Path);
            long allocated = GC.GetAllocatedBytesForCurrentThread() - start;
            Console.WriteLine($"          observer refresh with 3,000 favourites: {allocated:N0} bytes");
            if (allocated >= 128 * 1024 || !ReferenceEquals(initial.Favourites, before.Favourites)
                || !ReferenceEquals(before.Favourites, after.Favourites) || initial.Recent.Count != 0
                || !before.Recent.SequenceEqual([stars[1]]) || !after.Recent.SequenceEqual([stars[2], stars[1]]))
                return false;
            writer.SetFavourite(stars[0], false);
            var changed = reader.Snapshot(stars[0].Path);
            if (changed.IsFavourite || !changed.Favourites.SequenceEqual(stars.Skip(1))
                || after.Favourites.Count != stars.Count)
                return false;
            string unexpected = File.ReadAllText(path).TrimEnd()[..^1] + ", \"Unknown\": true}";
            File.WriteAllText(path, unexpected);
            return reader.Favourites.Count == 0 && File.ReadAllText(path + ".bad") == unexpected;
        }, "retain previous snapshots, detect changed stars and rescue unexpected fields after Recent");

        r.Check("a legacy library checks many spelling variants with one scan per directory", () =>
        {
            string dir = Directory.CreateDirectory(Path.Combine(env.Scratch, "legacy-stars")).FullName;
            var stars = Enumerable.Range(0, 160).Select(i =>
                new LibraryTune(Path.Combine(dir, $"Track{i:D3}.sid"), $"Title {i}", "")).ToList();
            foreach (var tune in stars)
                File.WriteAllBytes(tune.Path, []);
            var aliases = stars.Select(x => x with { Path = Path.ChangeExtension(x.Path, ".SID") }).ToList();
            bool separate = !File.Exists(aliases[0].Path);
            if (separate)
                foreach (var tune in aliases)
                    File.WriteAllBytes(tune.Path, []);
            string path = Path.Combine(env.Scratch, "legacy-stars.json");
            AtomicFile.Write(path, new UserLibrary.Lists { Favourites = [.. stars, .. aliases] }.WriteTo);
            long start = GC.GetAllocatedBytesForCurrentThread();
            var loaded = new UserLibrary(path).Favourites;
            long bytes = GC.GetAllocatedBytesForCurrentThread() - start;
            Console.WriteLine($"          {loaded.Count} stars after resolving 160 pairs: {bytes:N0} bytes");
            return bytes < 3 * 1024 * 1024 && loaded.SequenceEqual(separate ? stars.Concat(aliases) : stars);
        }, "retain distinct files and avoid repeated directory scans for case aliases");

        r.Check("a relative star for an existing tune is the same star when loading its full path", () =>
        {
            string sid = Path.Combine(env.Scratch, "relative.sid"), file = Path.Combine(env.Scratch, "relative.json");
            File.WriteAllBytes(sid, Fixtures.SilentPsid());
            var relative = new LibraryTune(Path.GetRelativePath(Environment.CurrentDirectory, sid), "Relative", "");
            var offline = new LibraryTune("offline/unknown.sid", "Missing", "");
            File.WriteAllText(file, JsonSerializer.Serialize(new { Favourites = new[] { relative, offline }, Recent = new[] { relative } }));
            var library = new UserLibrary(file);
            var full = relative with { Path = sid };
            if (!library.IsFavourite(sid) || !library.IsFavourite(relative.Path) || library.ToggleFavourite(full))
                return false;
            library.Played(full);
            var saved = new UserLibrary(file);
            return saved.Favourites.SequenceEqual([offline]) && saved.Recent.SequenceEqual([full]);
        }, "one click removes the intended star, one history entry remains and an offline relative path stays relative");

        r.Check("a relative star follows a tune that comes online after the list was read", () =>
        {
            string file = Path.Combine(env.Scratch, "reconnected.json");
            string original = Environment.CurrentDirectory;
            try
            {
                // The build and scratch folders may be on different drives.
                Environment.CurrentDirectory = env.Scratch;
                var relative = new LibraryTune("reconnected.sid", "Reconnected", "");
                string sid = Path.GetFullPath(relative.Path);
                File.WriteAllText(file, JsonSerializer.Serialize(new { Favourites = new[] { relative } }));
                var library = new UserLibrary(file);
                if (library.Favourites.Single().Path != relative.Path || library.IsFavourite(sid)
                    || library.Snapshot(sid).IsFavourite || library.Snapshot(sid).IsFavourite)
                    return false;
                File.WriteAllBytes(sid, Fixtures.SilentPsid());
                return library.Snapshot(sid).IsFavourite && library.IsFavourite(sid) && library.IsFavourite(relative.Path)
                    && !library.ToggleFavourite(relative with { Path = sid }) && new UserLibrary(file).Favourites.Count == 0;
            }
            finally { Environment.CurrentDirectory = original; }
        }, "both spellings regain the same star, the first click removes it");

        r.Check("library keys accept different casing and unknown fields survive in a backup", () =>
        {
            string file = Path.Combine(env.Scratch, "cased-library.json");
            var a = new LibraryTune(Path.Combine(env.Scratch, "Lower.sid"), "Über", "Composer");
            var b = new LibraryTune(Path.Combine(env.Scratch, "Upper.sid"), "Two", "");
            File.WriteAllText(file, JsonSerializer.Serialize(new { favourites = new[] { new { path = a.Path, title = a.Title, author = a.Author } }, recent = new[] { a } }));
            var library = new UserLibrary(file);
            library.Played(b);
            var saved = new UserLibrary(file);
            if (!saved.Favourites.SequenceEqual([a]) || !saved.Recent.SequenceEqual([b, a]) || File.Exists(file + ".bad"))
                return false;
            string unknown = JsonSerializer.Serialize(new { futureList = new[] { a } });
            File.WriteAllText(file, unknown);
            new UserLibrary(file).Played(b);
            return File.Exists(file + ".bad") && File.ReadAllText(file + ".bad") == unknown;
        }, "case changes retain titles and order, an unrecognised format is never silently lost");

        r.Check("a replay sees a second library writer even with matching size and time", () =>
        {
            string file = Path.Combine(env.Scratch, "coarse-clock.json");
            var one = new UserLibrary(file);
            var two = new UserLibrary(file);
            var a = new LibraryTune(Path.Combine(env.Scratch, "One.sid"), "One", "");
            var b = new LibraryTune(Path.Combine(env.Scratch, "Two.sid"), "Two", "");
            one.Played(a);
            one.Played(b);
            var stamp = File.GetLastWriteTimeUtc(file);
            long size = new FileInfo(file).Length;
            two.Played(a);
            File.SetLastWriteTimeUtc(file, stamp);
            if (File.GetLastWriteTimeUtc(file) != stamp || new FileInfo(file).Length != size)
                return false;
            one.Played(b);
            return one.Recent.SequenceEqual([b, a]) && new UserLibrary(file).Recent.SequenceEqual([b, a]);
        }, "a changed order on disk invalidates the unchanged-replay shortcut");

        r.Check("a passive library reader sees new revisions even when the file size and time repeat", () =>
        {
            string file = Path.Combine(env.Scratch, "repeated-stamp.json");
            var a = new LibraryTune(Path.Combine(env.Scratch, "One.sid"), "One", "");
            var b = new LibraryTune(Path.Combine(env.Scratch, "Two.sid"), "Two", "");
            var reader = new UserLibrary(file);
            reader.Played(a);
            reader.Played(b);
            reader.ToggleFavourite(a);
            int version = reader.Version;
            DateTime stamp = File.GetLastWriteTimeUtc(file);
            long size = new FileInfo(file).Length;
            var writer = new UserLibrary(file);
            writer.Played(a);
            writer.ToggleFavourite(a);
            writer.ToggleFavourite(b);
            File.SetLastWriteTimeUtc(file, stamp);
            using (new FileStream(file + ".lock", FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            {
                if (reader.Version != version || reader.Recent[0] != b)
                    return false;
            }
            return File.GetLastWriteTimeUtc(file) == stamp && new FileInfo(file).Length == size
                && reader.Version > version && reader.Recent.SequenceEqual([a, b])
                && reader.IsFavourite(b.Path) && !reader.IsFavourite(a.Path);
        }, "a busy writer leaves the previous view intact until the next refresh");

        r.Check("a fresh or previously saved library detects an external reorder at the same size and timestamp", () =>
        {
            foreach (int count in new[] { 0, 50, 200, 201, 1000 })
            {
                var first = new LibraryTune(Path.Combine(env.Scratch, "A.sid"), "First", "");
                var second = new LibraryTune(Path.Combine(env.Scratch, "B.sid"), "Second", "");
                var stars = Enumerable.Range(0, count)
                    .Select(i => new LibraryTune(Path.Combine(env.Scratch, $"F{i}.sid"), $"Favourite {i}", "")).ToList();
                string path = Path.Combine(env.Scratch, $"external-order-{count}.json");
                var original = new UserLibrary.Lists { Favourites = stars, Recent = [first, second] };
                AtomicFile.Write(path, original.WriteTo);
                var reader = new UserLibrary(path);
                if (reader.Snapshot(null).Recent[0] != first)
                    return false;
                for (int attempt = 0; attempt < 2; attempt++)
                {
                    var stamp = File.GetLastWriteTimeUtc(path);
                    long bytes = new FileInfo(path).Length;
                    AtomicFile.Write(path, new UserLibrary.Lists { Favourites = stars, Recent = [second, first] }.WriteTo);
                    File.SetLastWriteTimeUtc(path, stamp);
                    if (File.GetLastWriteTimeUtc(path) != stamp || new FileInfo(path).Length != bytes)
                        return false;
                    reader.Played(first);
                    var disk = new UserLibrary(path).Snapshot(first.Path);
                    if (!disk.Recent.SequenceEqual(original.Recent) || !disk.Favourites.SequenceEqual(stars))
                        return false;
                }
            }
            return true;
        }, "replay verifies the file on the initial read and after a write, including both sides of 200 favourites");

        r.Check("explicit favourite actions survive a refresh and leave an already correct file alone", () =>
        {
            string path = Path.Combine(env.Scratch, "star-target.json");
            var a = new LibraryTune(Path.Combine(env.Scratch, "A.sid"), "One", "");
            var b = new LibraryTune(Path.Combine(env.Scratch, "B.sid"), "Two", "");
            var reader = new UserLibrary(path);
            var writer = new UserLibrary(path);
            writer.Played(b);
            foreach (bool desired in new[] { true, false })
            {
                var before = reader.Snapshot(a.Path);
                if (before.IsFavourite == desired || writer.ToggleFavourite(a) != desired)
                    return false;
                var view = reader.Snapshot(a.Path);
                if (view.IsFavourite != desired || view.Version == before.Version
                    || view.Favourites.Contains(a) != desired || !view.Recent.SequenceEqual([b]))
                    return false;
                var token = File.ReadAllBytes(path + ".lock");
                if (reader.SetFavourite(a, desired) != desired || new UserLibrary(path).IsFavourite(a.Path) != desired
                    || !File.ReadAllBytes(path + ".lock").SequenceEqual(token) || reader.Version != view.Version)
                    return false;
            }
            return true;
        });

        r.Check("verified star edits copy only the changed list and keep previous snapshots intact", () =>
        {
            string path = Path.Combine(env.Scratch, "large-star-edit.json");
            var stars = Enumerable.Range(0, 3000)
                .Select(i => new LibraryTune(Path.Combine(env.Scratch, $"Star{i:D4}.sid"), $"Title {i}", "Author")).ToList();
            var extra = new LibraryTune(Path.Combine(env.Scratch, "Extra.sid"), "Extra", "");
            AtomicFile.Write(path, new UserLibrary.Lists { Favourites = stars, Recent = [extra] }.WriteTo);
            var library = new UserLibrary(path);
            var original = library.Snapshot(extra.Path);
            if (library.SetFavourite(extra, false) || original.Version != library.Version)
                return false;
            long start = GC.GetAllocatedBytesForCurrentThread();
            bool added = library.SetFavourite(extra, true);
            long allocated = GC.GetAllocatedBytesForCurrentThread() - start;
            var updated = library.Snapshot(extra.Path);
            Console.WriteLine($"          add star with 3,000 favourites: {allocated:N0} bytes allocated");
            if (!added || allocated >= 256 * 1024 || !updated.IsFavourite || updated.Favourites.Count != stars.Count + 1
                || !original.Favourites.SequenceEqual(stars) || !ReferenceEquals(updated.Recent, original.Recent))
                return false;
            if (library.SetFavourite(extra, false) || !updated.Favourites.Contains(extra))
                return false;

            var stamp = File.GetLastWriteTimeUtc(path);
            long size = new FileInfo(path).Length;
            stars.Reverse();
            AtomicFile.Write(path, new UserLibrary.Lists { Favourites = stars, Recent = [extra] }.WriteTo);
            File.SetLastWriteTimeUtc(path, stamp);
            if (new FileInfo(path).Length != size || !library.SetFavourite(extra, true))
                return false;
            var saved = new UserLibrary(path);
            return saved.Favourites.SequenceEqual(stars.Append(extra)) && saved.Recent.SequenceEqual([extra]);
        });

        r.Check("a single case collision does not allocate every neighbouring file name", () =>
        {
            string folder = Directory.CreateDirectory(Path.Combine(env.Scratch, "one-alias")).FullName;
            string a = Path.Combine(folder, "Mixed.sid"), b = Path.Combine(folder, "MIXED.SID");
            File.WriteAllBytes(a, Fixtures.SilentPsid());
            bool same = File.Exists(b);
            if (!same)
                File.WriteAllBytes(b, Fixtures.SilentPsid());
            for (int i = 0; i < 256; i++)
                File.WriteAllBytes(Path.Combine(folder, $"Neighbour-{i:D4}.sid"), []);
            if (Paths.SameFile(a, b) != same)
                return false;
            long before = GC.GetAllocatedBytesForCurrentThread();
            for (int i = 0; i < 5; i++)
                if (Paths.SameFile(a, b) != same)
                    return false;
            long bytes = GC.GetAllocatedBytesForCurrentThread() - before;
            File.Delete(b);
            return !Paths.SameFile(a, b) && bytes < 128 * 1024;
        }, "unique aliases and separate files stay distinct, with bounded allocations");

        r.Check("a cached star follows the title and rechecks case-dependent matches", () =>
        {
            string path = Path.Combine(env.Scratch, "star-snapshot.json");
            string unmarked = Path.Combine(env.Scratch, "unmarked.sid");
            string alias = Path.Combine(env.Scratch, "Star-Case.sid");
            string otherCase = Path.Combine(env.Scratch, "STAR-CASE.sid");
            var absolute = new LibraryTune(alias, "Case", "");
            AtomicFile.Write(path, new UserLibrary.Lists { Favourites = [absolute] }.WriteTo);
            var library = new UserLibrary(path);
            int version = library.Version;
            if (!library.Snapshot(alias).IsFavourite || library.Snapshot(unmarked).IsFavourite
                || library.Snapshot(unmarked).IsFavourite || library.Snapshot(otherCase).IsFavourite)
                return false;
            File.WriteAllBytes(alias, Fixtures.SilentPsid());
            if (library.Snapshot(otherCase).IsFavourite != Paths.SameFile(alias, otherCase))
                return false;
            File.Delete(alias);
            return !library.Snapshot(otherCase).IsFavourite && library.Snapshot(alias).IsFavourite
                && !library.Snapshot(null).IsFavourite && library.Version == version;
        });

        r.Check("changing recent tunes reuses a large verified library and detects a same-stamp external edit", () =>
        {
            string file = Path.Combine(env.Scratch, "verified-history.json");
            var items = Enumerable.Range(0, 3000)
                .Select(i => new LibraryTune(Path.Combine(env.Scratch, $"Song{i}.sid"), $"Title {i}", "ABC")).ToList();
            AtomicFile.Write(file, new UserLibrary.Lists { Favourites = items }.WriteTo);
            var library = new UserLibrary(file);
            library.Played(items[0]);
            library.Played(items[1]);
            var before = library.Recent;
            long start = GC.GetAllocatedBytesForCurrentThread();
            library.Played(items[2]);
            long bytes = GC.GetAllocatedBytesForCurrentThread() - start;
            Console.WriteLine($"          change recent with 3,000 favourites: {bytes:N0} bytes allocated");
            if (bytes >= 128 * 1024 || !before.SequenceEqual([items[1], items[0]]))
                return false;
            var expected = new UserLibrary.Lists { Favourites = items, Recent = [items[2], items[1], items[0]] };
            using var stream = new MemoryStream();
            expected.WriteTo(stream);
            if (!File.ReadAllBytes(file).AsSpan().SequenceEqual(stream.ToArray()))
                return false;
            DateTime stamp = File.GetLastWriteTimeUtc(file);
            items[^1] = items[^1] with { Author = "XYZ" };
            AtomicFile.Write(file, expected.WriteTo);
            File.SetLastWriteTimeUtc(file, stamp);
            library.Played(items[3]);
            var saved = new UserLibrary(file);
            return saved.Favourites.SequenceEqual(items) && saved.Recent.SequenceEqual([items[3], items[2], items[1], items[0]]);
        }, "subsequent updates allocate below 128 KiB, preserve earlier snapshots and merge a non-player edit");

        r.Check("streaming a library preserves the original JSON bytes and a failed replacement leaves them intact", () =>
        {
            string dir = Directory.CreateDirectory(Path.Combine(env.Scratch, "streaming-library")).FullName;
            string file = Path.Combine(dir, "library.json");
            var a = new LibraryTune(Path.Combine(dir, "El Niño.sid"), "Café \"A\"", "Søren");
            var library = new UserLibrary(file);
            library.ToggleFavourite(a);
            library.Played(a);
            byte[] expected = JsonSerializer.SerializeToUtf8Bytes(new { Favourites = new[] { a }, Recent = new[] { a } }, Indented);
            if (!File.ReadAllBytes(file).SequenceEqual(expected))
                return false;
            try
            {
                AtomicFile.Write(file, stream =>
                {
                    new UserLibrary.Lists { Recent = [a] }.WriteTo(stream);
                    throw new IOException("injected before replacement");
                });
                return false;
            }
            catch (IOException ex) when (ex.Message == "injected before replacement") { }
            return File.ReadAllBytes(file).SequenceEqual(expected) && !Directory.EnumerateFiles(dir, "*.tmp").Any();
        }, "UTF-8 including escapes is byte-identical, failure leaves the old library and no temporary file");

        r.Check("writing a large library streams JSON without allocating another copy of the document", () =>
        {
            var lists = new UserLibrary.Lists();
            for (int i = 0; i < 3000; i++)
                lists.Favourites.Add(new LibraryTune($"Group {i % 5}/Track_{i:D4}.sid", $"Track {i:D4}", "Müller"));
            using var sample = new MemoryStream();
            lists.WriteTo(sample);
            long before = GC.GetAllocatedBytesForCurrentThread();
            lists.WriteTo(Stream.Null);
            long allocated = GC.GetAllocatedBytesForCurrentThread() - before;
            Console.WriteLine($"          {sample.Length:N0} B of JSON, {allocated:N0} B allocated when writing");
            return sample.Length > 256 * 1024 && allocated < 64 * 1024;
        }, "over 256 KiB written, under 64 KiB allocated after warmup excluding the destination");

        r.Check("replaying the first recent tune avoids rewriting a large unchanged library but retains repairs and external edits", () =>
        {
            string file = Path.Combine(env.Scratch, "replayed.json");
            LibraryTune[] stars = [.. Enumerable.Range(0, 1000)
                .Select(i => new LibraryTune(Path.Combine(env.Scratch, $"Song{i}.sid"), $"Title {i}", ""))];
            File.WriteAllText(file, JsonSerializer.Serialize(new { Favourites = stars, Recent = new[] { stars[0], stars[0] } }));
            var library = new UserLibrary(file);
            library.Played(stars[0]);
            using (var json = JsonDocument.Parse(File.ReadAllText(file)))
                if (json.RootElement.GetProperty("Recent").GetArrayLength() != 1)
                    return false;
            File.SetLastWriteTimeUtc(file, DateTime.UtcNow.AddMinutes(-5));
            DateTime stamp = File.GetLastWriteTimeUtc(file);
            int version = library.Version;
            long before = GC.GetAllocatedBytesForCurrentThread();
            library.Played(stars[0]);
            long bytes = GC.GetAllocatedBytesForCurrentThread() - before;
            Console.WriteLine($"          already first of 1000 favourites: {bytes:N0} B");
            if (bytes >= 64 * 1024 || library.Version != version || File.GetLastWriteTimeUtc(file) != stamp)
                return false;
            var other = new UserLibrary(file);
            other.Played(stars[1]);
            library.Played(stars[0]);
            if (!library.Recent.SequenceEqual([stars[0], stars[1]]))
                return false;
            var updated = stars[0] with { Author = "Edited" };
            library.Played(updated);
            return new UserLibrary(file).Recent.SequenceEqual([updated, stars[1]]);
        }, "duplicates repaired, identical replay below 64 KiB with timestamp and version unchanged, newest title and other history retained");

        r.Check("playlist merges verify omitted aliases in two linear passes, even near the last row", () =>
        {
            string folder = Directory.CreateDirectory(Path.Combine(env.Scratch, "playlist-rows")).FullName;
            string[] files = [.. Enumerable.Range(0, 9900).Select(i => Path.Combine(folder, $"{i:D4}.sid"))];
            var rows = files.Select(file => new LibraryEntry(Path.GetFileName(file), file, false)).ToArray();
            foreach (int first in new[] { 0, files.Length - 100 })
            {
                var before = new List<LibraryEntry>(10000);
                for (int i = 0; i < files.Length; i++)
                {
                    before.Add(rows[i]);
                    if (i < first || i >= first + 100)
                        continue;
                    string alternate = Path.ChangeExtension(files[i], ".SID");
                    File.WriteAllBytes(files[i], []);
                    if (!File.Exists(alternate))
                    {
                        // Distinct on this drive. Validate rejection first,
                        // then use exact duplicates for the traversal count.
                        File.WriteAllBytes(alternate, []);
                        var distinct = new LibraryEntry("Other", alternate, false);
                        if (LibraryViewModel.MergedPlaylist([rows[i], distinct], [files[i]]) is not null)
                            return false;
                        alternate = files[i];
                    }
                    before.Add(new LibraryEntry("Alias", alternate, false));
                }
                var measured = new CountedFiles(files);
                var kept = LibraryViewModel.MergedPlaylist(before, measured);
                Console.WriteLine($"          100 pairs from {first} in 10,000 rows: {measured.Visits:N0} visits");
                if (kept is null || !kept.SequenceEqual(rows) || measured.Visits > 3 * before.Count)
                    return false;
                if (LibraryViewModel.MergedPlaylist(before, files[1..]) is not null)
                    return false;
            }
            return true;
        });

        r.Check("a playlist merge keeps only relevant names even beside thousands of unrelated files", () =>
        {
            string root = Directory.CreateDirectory(Path.Combine(env.Scratch, "sparse-merge")).FullName;
            string first = Directory.CreateDirectory(Path.Combine(root, "First")).FullName;
            string second = Directory.CreateDirectory(Path.Combine(root, "Second")).FullName;
            string one = Path.Combine(first, ".One.sid"), two = Path.Combine(second, "Two.sid");
            string alias = Path.Combine(first, ".one.SID"), parent = Path.Combine(root, "second", "Two.sid");
            File.WriteAllBytes(one, []);
            File.WriteAllBytes(two, []);
            for (int i = 0; i < 1024; i++)
                File.WriteAllBytes(Path.Combine(first, $"unrelated-{i}.txt"), []);
            bool same = File.Exists(alias), sameParent = File.Exists(parent);
            if (!same)
                File.WriteAllBytes(alias, []);
            if (!sameParent)
            {
                Directory.CreateDirectory(Path.GetDirectoryName(parent)!);
                File.WriteAllBytes(parent, []);
            }
            static LibraryEntry Entry(string file) => new(Path.GetFileName(file), file, false);
            LibraryEntry[] rows = [Entry(one), Entry(alias), Entry(two), Entry(parent)];
            string[] files = [one, two];
            _ = LibraryViewModel.MergedPlaylist(rows, files);
            long start = GC.GetAllocatedBytesForCurrentThread();
            var kept = LibraryViewModel.MergedPlaylist(rows, files);
            long bytes = GC.GetAllocatedBytesForCurrentThread() - start;
            Console.WriteLine($"          two pairs, 1024 neighbours: {bytes:N0} bytes");
            return bytes < 64 * 1024 && (same && sameParent
                ? kept is not null && kept.SequenceEqual([rows[0], rows[2]]) : kept is null)
                && (LibraryViewModel.MergedPlaylist([rows[0], rows[1]], [one]) is not null) == same
                && (LibraryViewModel.MergedPlaylist([rows[2], rows[3]], [two]) is not null) == sameParent
                && LibraryViewModel.MergedPlaylist(rows, [two, one]) is null;
        });

        r.Check("rechecking a differently cased playlist scans each folder once and respects distinct names", () =>
        {
            long Cost(int count)
            {
                string dir = Directory.CreateDirectory(Path.Combine(env.Scratch, $"playlist-spelling-{count}")).FullName;
                string[] files = [.. Enumerable.Range(0, count).Select(i => Path.Combine(dir, $"Song{i}.sid"))];
                string[] other = [.. Enumerable.Range(0, count).Select(i => Path.Combine(dir, $"song{i}.sid"))];
                foreach (string file in files)
                    File.WriteAllBytes(file, []);
                var queue = new PlayQueue(new AppConfiguration());
                queue.SetPlaylist(files);
                if (!File.Exists(other[0]))
                {
                    File.WriteAllBytes(other[0], []);
                    queue.SetPlaylist([other[0], .. files.Skip(1)]);
                    return queue.Playlist[0] == other[0] ? 0 : -1;
                }
                queue.SetPlaylist(other);
                long before = GC.GetAllocatedBytesForCurrentThread();
                queue.SetPlaylist(other);
                return ReferenceEquals(queue.Playlist, files) ? GC.GetAllocatedBytesForCurrentThread() - before : -1;
            }
            long small = Cost(64), large = Cost(192);
            Console.WriteLine($"          alternate spelling 64/192: {small:N0}/{large:N0} B (0 on case-sensitive folders)");
            return small >= 0 && large >= 0 && large <= small * 6;
        }, "tripling a list in one folder stays below six times the allocations, or both spellings are separate files");

        r.Check("a shortened terminal credit still matches the full title and the other fields", () =>
        {
            var details = new TuneDetails("Sunflower", "Author", "1990", 1, null, false);
            var row = new FileBrowser.Entry(FileBrowser.EntryKind.Sid, "Sun_Flower.sid", "file");
            return !details.Credits(row.Text).Contains(details.Title, StringComparison.Ordinal)
                && FileBrowser.Filter([row], "flower.sid sunflower author 1990", _ => details).Single() == row;
        }, "the title is hidden in the credits, searchable as Sunflower");
    }

    internal static void Navigation(CheckRunner r, TestEnv env)
    {
        r.Check("manual HVSC shuffle steps over a broken unseen tune into playback history", () =>
        {
            (string root, string[] tunes) = Fixtures.ShortTuneCollection(env.Scratch, "shuffle-damaged", ["A.sid", "B.sid", "C.sid", "D.sid"], 1, "0:05");
            File.WriteAllBytes(tunes[3], new byte[36]);
            using var session = new PlayerSession(new SidPlayer(env.Roms),
                new AppConfiguration { HvscRootFolder = root, AutoAdvance = false, PlayOrder = PlayOrders.ShuffleHvsc }, env.Roms)
            { Dice = new Random(13) };
            foreach (string file in tunes.Take(3))
                session.Reopen(file, 1);
            for (int i = 0; i < 5; i++)
                if (!session.StepFile(1).Contains("Skipped 1 file", StringComparison.Ordinal) || session.CurrentFile != tunes[i % 3])
                    return false;
            session.StepFile(-1);
            return session.CurrentFile == tunes[0];
        }, "A, B, C, A, B after skipping D once each time, PgUp returns to A");

        r.Check("dropping a single folder skips unreadable files and preserves the previous list when all fail", () =>
        {
            (string root, string[] tunes) = Fixtures.ShortTuneCollection(env.Scratch, "drop-folder", ["A.sid", "B.sid"], 1, "0:05");
            string folder = Directory.CreateDirectory(Path.Combine(env.Scratch, "drop-folder-broken")).FullName;
            File.WriteAllBytes(Path.Combine(folder, "A.sid"), []);
            using var session = new PlayerSession(new SidPlayer(env.Roms),
                new AppConfiguration { HvscRootFolder = root, AutoAdvance = false }, env.Roms);
            session.PlayDropped(tunes);
            try { session.PlayDropped([folder]); return false; }
            catch (InvalidOperationException) { }
            session.StepFile(1);
            if (!session.Playlist.SequenceEqual(tunes) || session.CurrentFile != tunes[1])
                return false;
            string next = Path.Combine(folder, "B.sid");
            File.WriteAllBytes(next, Fixtures.SilentPsid(1));
            string message = session.PlayDropped([folder], out bool accepted);
            return accepted && message.Contains("Skipped 1 file", StringComparison.Ordinal) && session.Playlist.Count == 0
                && session.CurrentFile == next;
        }, "a rejected replacement retains the playlist, the next drop accepts B in normal folder order");

        r.Check("the terminal keeps a recent row separate from the star with the same path", () =>
        {
            (string root, string[] tunes) = Fixtures.ShortTuneCollection(env.Scratch, "recent-source", ["A.sid", "B.sid", "C.sid"], 1, "0:05");
            using var session = new PlayerSession(new SidPlayer(env.Roms),
                new AppConfiguration { HvscRootFolder = root, AutoAdvance = false }, env.Roms);
            var a = new LibraryTune(tunes[0], "A", "");
            var c = new LibraryTune(tunes[2], "C", "");
            session.Library.ToggleFavourite(a);
            session.Library.ToggleFavourite(c);
            try
            {
                session.Library.Played(a);
                var rows = SearchScreen.Search(session.Library, "recent-source").Entries;
                var recent = rows[2];
                session.Library.Played(c);
                var changed = SearchScreen.Search(session.Library, "recent-source").Entries;
                if (SearchScreen.KeepSelection(recent, changed) != 3 || SearchScreen.KeepSelection(recent, [rows[0]]) != -1)
                    return false;
                PlayerApp.PlaySelection(session, rows[0]);
                if (!session.Playlist.Contains(tunes[2]))
                    return false;
                PlayerApp.PlaySelection(session, recent);
                session.StepFile(1);
                return session.Playlist.Count == 0 && session.CurrentFile == tunes[1];
            }
            finally
            {
                session.Library.ToggleFavourite(a);
                session.Library.ToggleFavourite(c);
            }
        }, "the selection follows the recent row, and choosing it leaves the favourites to play B next");
    }

    internal static void Window(CheckRunner r, TestEnv env, HeadlessUnitTestSession headless)
    {
        r.Check("favourite actions use the selected offline relative row, independent of list order", () =>
            headless.Dispatch(() =>
            {
                string before = Environment.CurrentDirectory;
                try
                {
                    Environment.CurrentDirectory = env.Scratch;
                    using var session = new PlayerSession(new SidPlayer(env.Roms), new AppConfiguration(), env.Roms);
                    var player = new PlayerViewModel(session, null, null);
                    var view = player.Library;
                    var relative = new LibraryTune("offline-menu.sid", "Original title", "Original author");
                    var absolute = relative with { Path = Path.GetFullPath(relative.Path), Title = "Absolute" };
                    var library = session.Library;
                    library.Played(relative);
                    foreach (var first in new[] { absolute, relative })
                    {
                        library.SetFavourite(first, true);
                        library.SetFavourite(first == absolute ? relative : absolute, true);
                        view.RefreshLists();
                        var selected = view.Favourites.Single(e => e.Path == relative.Path);
                        player.SetFavourite(selected.Path, false);
                        var disk = new UserLibrary();
                        if (disk.IsFavourite(relative.Path) || !disk.Favourites.Contains(absolute)
                            || view.Favourites.Contains(selected) || !view.Favourites.Any(e => e.Path == absolute.Path))
                            return false;
                        player.SetFavourite(absolute.Path, false);
                        if (library.IsFavourite(absolute.Path))
                            return false;
                    }

                    var recent = view.Recent.Single(e => e.Path == relative.Path);
                    player.SetFavourite(recent.Path, true);
                    if (!new UserLibrary().Favourites.Contains(relative) || library.IsFavourite(absolute.Path))
                        return false;
                    player.SetFavourite(recent.Path, false);
                    if (new UserLibrary().IsFavourite(relative.Path))
                        return false;
                    session.ToggleFavourite(relative.Path);
                    if (!new UserLibrary().IsFavourite(relative.Path) || library.IsFavourite(absolute.Path))
                        return false;
                    File.WriteAllBytes(absolute.Path, Fixtures.SilentPsid());
                    player.SetFavourite(relative.Path, false);
                    return !new UserLibrary().IsFavourite(absolute.Path) && File.Exists(absolute.Path);
                }
                finally { Environment.CurrentDirectory = before; }
            }, CancellationToken.None).GetAwaiter().GetResult());

        r.Check("losing an alias after opening the star menu cannot confirm an unverified removal", () =>
            headless.Dispatch(() =>
            {
                string a = Path.Combine(env.Scratch, "menu-alias.sid");
                string b = Path.ChangeExtension(a, ".SID");
                File.WriteAllBytes(a, Fixtures.SilentPsid());
                var tune = new LibraryTune(a, "Alias", "");
                using var session = new PlayerSession(new SidPlayer(env.Roms), new AppConfiguration(), env.Roms);
                var player = new PlayerViewModel(session, null, null);
                session.Library.SetFavourite(tune, true);
                bool same = session.Library.IsFavourite(b);
                File.Move(a, a + ".away");
                try
                {
                    player.SetFavourite(b, false);
                    if (!player.Status.Contains("No matching favourite", StringComparison.Ordinal)
                        || !new UserLibrary().Favourites.Contains(tune))
                        return false;
                }
                finally { File.Move(a + ".away", a); }
                bool restored = player.Library.RefreshLists(b);
                player.SetFavourite(a, false);
                return restored == same && !new UserLibrary().IsFavourite(a);
            }, CancellationToken.None).GetAwaiter().GetResult());

        r.Check("a relative selection follows its verified row on reconnect and clears on removal", () =>
            headless.Dispatch(() =>
            {
                string before = Environment.CurrentDirectory;
                try
                {
                    Environment.CurrentDirectory = env.Scratch;
                    using var session = new PlayerSession(new SidPlayer(env.Roms), new AppConfiguration(), env.Roms);
                    var relative = new LibraryTune("selection-return.sid", "Relative", "");
                    var absolute = relative with { Path = Path.GetFullPath(relative.Path), Title = "Absolute" };
                    var library = session.Library;
                    foreach (var tune in new[] { absolute, relative })
                    {
                        library.SetFavourite(tune, true);
                        library.Played(tune);
                    }
                    var view = new PlayerViewModel(session, null, null).Library;
                    view.RefreshLists(absolute.Path);
                    view.SelectedFavourite = view.Favourites.Single(e => e.Path == relative.Path);
                    view.SelectedRecent = view.Recent.Single(e => e.Path == relative.Path);
                    File.WriteAllBytes(absolute.Path, []);
                    if (!view.RefreshLists(absolute.Path) || view.SelectedFavourite?.Path != absolute.Path
                        || view.SelectedRecent?.Path != absolute.Path)
                        return false;
                    library.SetFavourite(absolute, false);
                    return !view.RefreshLists(absolute.Path) && view.SelectedFavourite is null;
                }
                finally { Environment.CurrentDirectory = before; }
            }, CancellationToken.None).GetAwaiter().GetResult());

        r.Check("the star click keeps its displayed intent across an unrelated menu lookup", () =>
            headless.Dispatch(() =>
            {
                var (root, songs) = Fixtures.ShortTuneCollection(env.Scratch, "star-intent", ["A.sid", "B.sid"], 1, "0:05");
                using var session = new PlayerSession(new SidPlayer(env.Roms),
                    new AppConfiguration { HvscRootFolder = root, Volume = 0 }, env.Roms);
                session.Reopen(songs[0], 1);
                var player = new PlayerViewModel(session, null, null);
                var other = new UserLibrary();
                var a = new LibraryTune(songs[0], "A", "");
                foreach (bool desired in new[] { true, false })
                {
                    if (player.IsFavourite == desired)
                        return false;
                    other.SetFavourite(a, desired);
                    _ = session.Library.IsFavourite(songs[1]);
                    player.ToggleFavourite();
                    if (player.IsFavourite != desired || new UserLibrary().IsFavourite(songs[0]) != desired)
                        return false;
                }
                return true;
            }, CancellationToken.None).GetAwaiter().GetResult(), "both adding and removing agree with the visible star");

        r.Check("reconnected favourites and recent rows follow the star without rebuilding the list", () =>
            headless.Dispatch(() =>
            {
                var (root, songs) = Fixtures.ShortTuneCollection(env.Scratch, "star-reconnect", ["A.sid", "B.sid"], 1, "0:05");
                var a = new LibraryTune(Path.ChangeExtension(songs[0], ".SID"), "Alias", "");
                var b = new LibraryTune(songs[1], "Other", "");
                bool same = File.Exists(a.Path);
                if (!same)
                    File.WriteAllBytes(a.Path, Fixtures.SilentPsid());
                var other = new UserLibrary();
                other.SetFavourite(a, true);
                other.Played(a);
                using var session = new PlayerSession(new SidPlayer(env.Roms),
                    new AppConfiguration { HvscRootFolder = root, Volume = 0 }, env.Roms);
                session.Reopen(songs[0], 1);
                var player = new PlayerViewModel(session, null, null);
                var view = player.Library;
                var star = view.Favourites.Single(e => e.Path == a.Path);
                var recent = view.Recent.Single(e => e.Path == a.Path);
                view.SelectedFavourite = star;
                bool Matches(bool expected) => player.IsFavourite == expected && star.IsCurrent == expected
                    && recent.IsCurrent == expected && view.SelectedFavourite == star;
                try
                {
                    if (!Matches(same))
                        return false;
                    void Unplug(bool edit)
                    {
                        File.Move(songs[0], songs[0] + ".offline");
                        try
                        {
                            if (edit) other.SetFavourite(b, true);
                            player.Run(() => null);
                            if (!Matches(false))
                                throw new InvalidOperationException("The disconnected alias still appears current.");
                        }
                        finally { File.Move(songs[0] + ".offline", songs[0]); }
                    }
                    Unplug(true);
                    var rows = view.Favourites;
                    player.Run(() => null);
                    if (!Matches(same) || view.Favourites != rows)
                        return false;
                    Unplug(false);
                    player.ToggleFavourite();
                    return player.IsFavourite && new UserLibrary().IsFavourite(songs[0]);
                }
                finally
                {
                    other.SetFavourite(a, false);
                    other.SetFavourite(a with { Path = songs[0] }, false);
                    other.SetFavourite(b, false);
                }
            }, CancellationToken.None).GetAwaiter().GetResult(),
            "selection, star and both rows follow reconnect, separate files stay separate");

        r.Check("a filtered playlist reactivates in full and Up follows the playing file out of HVSC", () =>
            headless.Dispatch(async () =>
            {
                (string root, _) = Fixtures.ShortTuneCollection(env.Scratch, "gui-other-root", ["A.sid"], 1, "0:05");
                (_, string[] tunes) = Fixtures.ShortTuneCollection(env.Scratch, "gui-reactivate", ["A.sid", "B.sid", "Sun_Flower.sid"], 1, "0:05", i =>
                {
                    if (i != 2)
                        return null;
                    byte[] data = Fixtures.SilentPsid(1);
                    data.AsSpan(0x16, 96).Clear();
                    "Sunflower"u8.CopyTo(data.AsSpan(0x16));
                    "Author"u8.CopyTo(data.AsSpan(0x36));
                    "1990"u8.CopyTo(data.AsSpan(0x56));
                    return data;
                });
                using var session = new PlayerSession(new SidPlayer(env.Roms),
                    new AppConfiguration { HvscRootFolder = root, AutoAdvance = false }, env.Roms);
                var player = new PlayerViewModel(session, "Hello.", null);
                try
                {
                    var library = player.Library;
                    string[] playlist = [tunes[2], tunes[0]];
                    if (!library.Show(true) || !player.PlayDropped(playlist))
                        return false;
                    library.ShowPlaylist(session.Playlist);
                    player.Play(tunes[1]);
                    if (session.Playlist.Count != 0)
                        return false;
                    library.Filter = "flower.sid sunflower author 1990";
                    for (int i = 0; i < 200 && library.Entries.Count != 1; i++)
                        await Task.Delay(20);
                    library.Activate(library.Entries.Single());
                    if (session.CurrentFile != tunes[2] || !session.Playlist.SequenceEqual(playlist))
                        return false;
                    session.StepFile(1);
                    library.Up();
                    return session.CurrentFile == tunes[0] && library.Folder == Path.GetDirectoryName(tunes[0])
                        && library.IsFiles && library.Selected?.Path == tunes[0];
                }
                finally { player.LeaveMediaKeys(); }
            }, CancellationToken.None).GetAwaiter().GetResult(),
            "a hidden title still matches, PgDn plays A in the original order, Up selects it in Files");

        r.Check("favourites and recent selections survive independent updates and the recent row restores folder order", () =>
            headless.Dispatch(async () =>
            {
                (string root, string[] tunes) = Fixtures.ShortTuneCollection(env.Scratch, "gui-list-refresh", ["A.sid", "B.sid", "C.sid"], 1, "0:05");
                using var session = new PlayerSession(new SidPlayer(env.Roms),
                    new AppConfiguration { HvscRootFolder = root, AutoAdvance = false }, env.Roms);
                var a = new LibraryTune(tunes[0], "A", "");
                var c = new LibraryTune(tunes[2], "C", "");
                session.Library.ToggleFavourite(a);
                session.Library.ToggleFavourite(c);
                var player = new PlayerViewModel(session, "Hello.", null);
                var window = new MainWindow(player, new StartRequest.PlayFile(tunes[0], 0));
                window.Show();
                try
                {
                    LibraryViewModel library = player.Library;
                    window.FindControl<TabControl>("LibraryTabs")!.SelectedIndex = 2;
                    ListBox? list = null;
                    for (int i = 0; i < 100 && list is null; i++)
                    {
                        await Task.Delay(20);
                        list = window.GetVisualDescendants().OfType<ListBox>().FirstOrDefault(l => ReferenceEquals(l.ItemsSource, library.Favourites));
                    }
                    if (list is null)
                        return false;
                    var stars = library.Favourites;
                    list.SelectedItem = stars.Single(row => row.Path == tunes[2]);
                    library.SelectedRecent = library.Recent.Single(row => row.Path == tunes[0]);
                    session.Library.Played(c);
                    library.RefreshLists();
                    if (library.Favourites != stars || list.SelectedItem != library.SelectedFavourite
                        || library.SelectedFavourite?.Path != tunes[2] || library.SelectedRecent?.Path != tunes[0]
                        || !library.Recent.Contains(library.SelectedRecent))
                        return false;
                    session.Library.ToggleFavourite(a);
                    library.RefreshLists();
                    await Task.Delay(30);
                    if (list.SelectedItem is not LibraryEntry row || row.Path != tunes[2])
                        return false;
                    library.Activate(row);
                    if (!session.Playlist.Contains(tunes[2]))
                        return false;
                    library.Activate(library.Recent.Single(item => item.Path == tunes[2]));
                    session.StepFile(1);
                    return session.Playlist.Count == 0 && session.CurrentFile == tunes[0];
                }
                finally
                {
                    window.Close();
                    if (session.Library.IsFavourite(tunes[0]))
                        session.Library.ToggleFavourite(a);
                    session.Library.ToggleFavourite(c);
                }
            }, CancellationToken.None).GetAwaiter().GetResult(),
            "unchanged stars keep their objects, a changed list keeps the selected path, Recent C leads to A in its folder");
    }
}
