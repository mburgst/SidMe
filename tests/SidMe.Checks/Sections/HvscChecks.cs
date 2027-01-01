using System.Runtime.InteropServices;
using System.Text.Json;
using SidMe.App;
using SidMe.Checks.Harness;
using SidMe.Config;
using SidMe.Hvsc;
using SidMe.Interop;
using SidMe.Model;
using SidMe.Text;
using SidMe.Tui;

namespace SidMe.Checks.Sections;

/// <summary>HVSC song lengths and STIL: a synthetic collection everywhere, the real one where present.</summary>
internal static class HvscChecks
{
    public static void RunHvscLookupSyntheticCollection(CheckRunner r, TestEnv env)
    {
        if (!r.Section("HVSC lookup (synthetic collection)", Needs.None))
            return;

        // A miniature HVSC in a temp folder, so the lookup rules are checked without a
        // real collection: C64/C64Music with DOCUMENTS, and a second collection in Other.
        string fixture = Directory.CreateTempSubdirectory("sidfp-hvsc-").FullName;
        string mainRoot = Path.Combine(fixture, "C64", "C64Music");
        string otherRoot = Path.Combine(fixture, "Other", "C64Music");
        string mainTune = Path.Combine(mainRoot, "MUSICIANS", "X", "Tune.sid");
        string otherTune = Path.Combine(otherRoot, "MUSICIANS", "X", "Tune.sid");
        foreach ((string root, string tune, string comment) in new[] { (mainRoot, mainTune, "main collection"), (otherRoot, otherTune, "other collection") })
        {
            Directory.CreateDirectory(Path.Combine(root, "DOCUMENTS"));
            Directory.CreateDirectory(Path.GetDirectoryName(tune)!);
            byte[] data = Fixtures.Psid(4, 1, 0x1000, payload: 64);
            data[0x7c] = (byte)comment.Length;   // make the two tunes' MD5s differ
            File.WriteAllBytes(tune, data);
            string md5 = Convert.ToHexString(System.Security.Cryptography.MD5.HashData(data)).ToLowerInvariant();
            File.WriteAllText(Path.Combine(root, "DOCUMENTS", "Songlengths.md5"),
                $"[Database]\n; /MUSICIANS/X/Tune.sid\n{md5}=1:23 0:45 9:9x 0:10.5\n", SidCharset.HvscDocuments);
            // The section banner after the tune's entry is how the real STIL.txt
            // continues with the next folder.
            File.WriteAllText(Path.Combine(root, "DOCUMENTS", "STIL.txt"),
                $"/MUSICIANS/X/\nCOMMENT: folder comment\n\n/MUSICIANS/X/Tune.sid\nCOMMENT: {comment}\n\n### /MUSICIANS/Y ####\n\n/MUSICIANS/Y/Other.sid\nCOMMENT: another folder\n",
                SidCharset.HvscDocuments);
        }

        HvscTuneMetadata MetadataFor(string tune, string? configuredRoot) =>
            HvscTuneMetadata.Load(tune, SidTuneInfo.Empty with { CurrentSong = 1 }, configuredRoot);

        bool FindsOwnEntry(HvscTuneMetadata m, string comment) =>
            m.Stil is { HvscPath: "/MUSICIANS/X/Tune.sid" } stil
            && stil.EntryLines.Any(l => l.Contains(comment, StringComparison.Ordinal))
            && stil.DirectoryLines.Any(l => l.Contains("folder comment", StringComparison.Ordinal))
            && m.SongLengths is not null;

        r.Check("a tune is found whether the root is the collection, its parent, or unset", () =>
            FindsOwnEntry(MetadataFor(mainTune, mainRoot), "main collection")
            && FindsOwnEntry(MetadataFor(mainTune, Path.Combine(fixture, "C64")), "main collection")
            && FindsOwnEntry(MetadataFor(mainTune, null), "main collection"),
            "the STIL entry and song lengths match in all three cases; a root above C64Music used to lose every STIL entry");

        r.Check("a tune from another collection is looked up in its own collection's databases", () =>
        {
            // The databases used to come from the configured root while the STIL key came
            // from the tune's own tree, so entries that differ between collections went
            // missing or were taken from the wrong one.
            HvscTuneMetadata m = MetadataFor(otherTune, mainRoot);
            return FindsOwnEntry(m, "other collection")
                && m.StilDatabasePath == Path.Combine(otherRoot, "DOCUMENTS", "STIL.txt");
        }, "the other collection's STIL.txt and Songlengths.md5 are used, not the configured root's");

        r.Check("an unparsable song length keeps the later subtunes in place", () =>
        {
            SongLengthInfo? lengths = MetadataFor(mainTune, mainRoot).SongLengths;
            return lengths is not null
                && lengths.GetLengthForSubtune(1) == TimeSpan.FromSeconds(83)
                && lengths.GetLengthForSubtune(2) == TimeSpan.FromSeconds(45)
                && lengths.GetLengthForSubtune(3) is null
                && lengths.GetLengthForSubtune(4) == TimeSpan.FromSeconds(10.5);
        }, "subtune 3's bad token reads as unknown and subtune 4 is still 0:10.5, not shifted onto 3");

        r.Check("a STIL entry ends at the next section banner, and one without subtune blocks is shown once", () =>
        {
            // The last entry of every folder used to run on into the next folder's
            // "### /DIR ###" banner, and an entry without (#n) blocks was printed
            // twice on the info screen, as the current subtune and as the full entry.
            StilInfo? stil = MetadataFor(mainTune, mainRoot).Stil;
            return stil is not null
                && stil.EntryLines.SequenceEqual(["/MUSICIANS/X/Tune.sid", "COMMENT: main collection"])
                && stil.DirectoryLines.SequenceEqual(["/MUSICIANS/X/", "COMMENT: folder comment"])
                && stil.CurrentSubtuneLines.Count == 0;
        }, "entry and folder comment without the banner or the blank lines, and no separate current-subtune text");

        r.Check("a tune copied out of the collection still gets its STIL text, through the path Songlengths.md5 records", () =>
        {
            // Its MD5 found the song lengths and their HVSC path, but STIL was only
            // ever looked up by the tune's position inside a collection.
            string loose = Path.Combine(fixture, "Loose", "Tune.sid");
            Directory.CreateDirectory(Path.GetDirectoryName(loose)!);
            File.Copy(mainTune, loose, overwrite: true);
            HvscTuneMetadata m = MetadataFor(loose, mainRoot);
            return m.SongLengths?.HvscPath == "/MUSICIANS/X/Tune.sid"
                && m.Stil is { HvscPath: "/MUSICIANS/X/Tune.sid" } stil
                && stil.EntryLines.Any(l => l.Contains("main collection", StringComparison.Ordinal));
        }, "the copy's STIL entry is the original's, found under /MUSICIANS/X/Tune.sid");

        r.Check("a folder comment does not hide the STIL entry of a renamed copy", () =>
        {
            string copy = Path.Combine(Path.GetDirectoryName(mainTune)!, "Renamed.sid");
            File.Copy(mainTune, copy);
            return FindsOwnEntry(MetadataFor(copy, mainRoot), "main collection");
        }, "the original entry found by MD5 and the folder comment are both shown");

        r.Check("an exact STIL path in the length database resolves an ambiguous spelling", () =>
        {
            var (root, files) = Fixtures.ShortTuneCollection(fixture, "exact-stil", ["Copy.sid"], 1, "0:17");
            string db = Path.Combine(root, "DOCUMENTS", "Songlengths.md5");
            File.WriteAllText(db, File.ReadAllText(db).Replace("Copy.sid", "copy.sid", StringComparison.Ordinal));
            string stil = Path.Combine(root, "DOCUMENTS", "STIL.txt");
            File.WriteAllText(stil, "/MUSICIANS/T/copy.sid\nCOMMENT: lower\n/MUSICIANS/T/COPY.sid\nCOMMENT: upper\n");
            if (MetadataFor(files[0], root).Stil?.EntryLines.LastOrDefault() != "COMMENT: lower")
                return false;
            File.AppendAllText(stil, "/MUSICIANS/T/Copy.sid\nCOMMENT: own\n");
            return MetadataFor(files[0], root).Stil?.EntryLines.LastOrDefault() == "COMMENT: own";
        }, "only an exact duplicate path is skipped and a tune's own entry still comes first");

        r.Check("a length without a path cannot inherit the previous tune's STIL", () =>
        {
            var (root, files) = Fixtures.ShortTuneCollection(fixture, "pathless", ["First.sid", "Second.sid"], 1, "0:17");
            string db = Path.Combine(root, "DOCUMENTS", "Songlengths.md5");
            File.WriteAllLines(db, File.ReadAllLines(db).Where(line => !line.Contains("Second.sid", StringComparison.Ordinal)));
            File.WriteAllText(Path.Combine(root, "DOCUMENTS", "STIL.txt"), "/MUSICIANS/T/First.sid\nCOMMENT: first\n");
            var second = MetadataFor(files[1], root);
            return second.SongLengths is { HvscPath: null } && second.GetCurrentSongLength(1) == TimeSpan.FromSeconds(17)
                && second.Stil is null && MetadataFor(files[0], root).Stil?.EntryLines.LastOrDefault() == "COMMENT: first";
        }, "each path comment belongs to just one data row, the second tune keeps its own duration");

        r.Check("an unreadable database is reported as unreadable, not as a missing entry", () =>
        {
            string stil = Path.Combine(mainRoot, "DOCUMENTS", "STIL.txt");
            HvscTuneMetadata m;
            if (OperatingSystem.IsWindows())
            {
                using var lockIt = new FileStream(stil, FileMode.Open, FileAccess.Read, FileShare.None);
                m = MetadataFor(mainTune, mainRoot);
            }
            else
            {
                UnixFileMode mode = File.GetUnixFileMode(stil);
                File.SetUnixFileMode(stil, UnixFileMode.None);
                try { m = MetadataFor(mainTune, mainRoot); }
                finally { File.SetUnixFileMode(stil, mode); }
            }

            return m.Stil is null && m.StilError is not null
                && m.GetDatabaseSummary().Contains("STIL=unreadable", StringComparison.Ordinal)
                && m.DescribeFor(SidTuneInfo.Empty).Any(l => l.Contains("could not be read", StringComparison.Ordinal));
        }, "StilError is set, the summary says STIL=unreadable and the info screen says it could not be read");

        r.Check("a folder above the root with an empty DOCUMENTS folder does not become the collection", () =>
        {
            // A user profile has a Documents folder. Counting any DOCUMENTS folder as
            // a collection made the home folder the root on Windows and macOS, so a
            // root of ~/Music/HVSC keyed every tune as "/Music/HVSC/MUSICIANS/...".
            // Named exactly DOCUMENTS here, so the rule is checked on Linux as well.
            string home = Path.Combine(fixture, "Home");
            Directory.CreateDirectory(Path.Combine(home, "DOCUMENTS"));
            File.WriteAllText(Path.Combine(home, "DOCUMENTS", "letter.txt"), "not a database");
            string hvsc = Path.Combine(home, "Music", "HVSC");
            string tune = Path.Combine(hvsc, "MUSICIANS", "X", "Tune.sid");
            Directory.CreateDirectory(Path.GetDirectoryName(tune)!);
            File.Copy(mainTune, tune);
            // The databases directly in the root, which the locator has always accepted.
            File.Copy(Path.Combine(mainRoot, "DOCUMENTS", "STIL.txt"), Path.Combine(hvsc, "STIL.txt"));
            File.Copy(Path.Combine(mainRoot, "DOCUMENTS", "Songlengths.md5"), Path.Combine(hvsc, "Songlengths.md5"));

            HvscCollection collection = HvscCollection.Resolve(tune, hvsc);
            return collection.Root == hvsc
                && collection.RelativePath == "/MUSICIANS/X/Tune.sid"
                && FindsOwnEntry(MetadataFor(tune, hvsc), "main collection");
        }, "the configured root stays the root, the key is /MUSICIANS/X/Tune.sid and the STIL entry matches");

        r.Check("a tune whose file has gone still shows the databases of the configured root", () =>
        {
            string gone = Path.Combine(mainRoot, "MUSICIANS", "X", "Moved-away.sid");
            HvscCollection collection = HvscCollection.Resolve(gone, mainRoot);
            HvscTuneMetadata m = HvscTuneMetadata.Load(gone, SidTuneInfo.Empty, mainRoot);
            return collection.SongLengthsPath is not null && collection.StilPath is not null
                && m.SongLengthError is null
                && m.GetDatabaseSummary() == "songlengths=db only, STIL=db only";
        }, "both database paths are found and reported as present, not as missing or unreadable");

        r.Check("a tune that cannot be read is still matched by libsidplayfp's MD5, and the database is not blamed", () =>
        {
            // The whole-file hash failing (a locked file, or FIPS mode refusing MD5)
            // used to be reported as Songlengths.md5 being unreadable.
            string md5 = Convert.ToHexString(System.Security.Cryptography.MD5.HashData(File.ReadAllBytes(mainTune))).ToLowerInvariant();
            SidTuneInfo info = SidTuneInfo.Empty with { Md5 = md5, CurrentSong = 1 };
            HvscTuneMetadata m;
            if (OperatingSystem.IsWindows())
            {
                using var lockIt = new FileStream(mainTune, FileMode.Open, FileAccess.Read, FileShare.None);
                m = HvscTuneMetadata.Load(mainTune, info, mainRoot);
            }
            else
            {
                UnixFileMode mode = File.GetUnixFileMode(mainTune);
                File.SetUnixFileMode(mainTune, UnixFileMode.None);
                try { m = HvscTuneMetadata.Load(mainTune, info, mainRoot); }
                finally { File.SetUnixFileMode(mainTune, mode); }
            }
            return m.SongLengths is not null && m.SongLengthError is null;
        }, "song lengths matched through the tune's own MD5, no database error recorded");

        r.Check("a playlist gets each title's own folder, collection, STIL flag and start-song length", () =>
        {
            string root = Path.Combine(fixture, "mixed"), docs = Path.Combine(root, "DOCUMENTS");
            Directory.CreateDirectory(docs);
            string Write(string folder, int songs, int start)
            {
                string dir = Directory.CreateDirectory(Path.Combine(root, folder)).FullName;
                string file = Path.Combine(dir, "Demo.sid");
                File.WriteAllBytes(file, Fixtures.SilentPsid(songs, start));
                return file;
            }
            string a = Write("A", 2, 1), b = Write("B", 2, 2), c = Write("C", 2, 2);
            string bad = Write("D", 1, 1);
            byte[] sid = File.ReadAllBytes(bad);
            sid[14] = sid[15] = 255;
            File.WriteAllBytes(bad, sid);
            static string Key(string file) => Convert.ToHexString(System.Security.Cryptography.MD5.HashData(File.ReadAllBytes(file)));
            File.WriteAllText(Path.Combine(docs, "Songlengths.md5"),
                $"[Database]\n; /A/Demo.sid\n{Key(a)}=0:03 0:04\n; /B/Demo.sid\n{Key(b)}=0:16 0:30\n; /C/Demo.sid\n{Key(c)}=0:01\n");
            File.WriteAllText(Path.Combine(docs, "STIL.txt"), "/A/Demo.sid\nCOMMENT: entry\n");
            TuneDetails[] Read(params string[] files) =>
                [.. FolderDetails.Read(files, mainRoot, default).SelectMany(batch => batch)];
            var entries = Read(a, b, mainTune, c, bad, a);
            return entries[0].Length == TimeSpan.FromSeconds(3) && entries[0].HasStil
                && entries[1].Length == TimeSpan.FromSeconds(30) && !entries[1].HasStil
                && entries[2].Length == TimeSpan.FromSeconds(83) && entries[2].HasStil
                && entries[3].Length is null && entries[4].Songs == 256
                && entries[5].Length == entries[0].Length
                && Read(b, a).Select(t => t.Length).SequenceEqual([entries[1].Length, entries[0].Length]);
        }, "same-name files and different databases remain separate in both orders, and an absent second duration stays unknown");

        r.Check("folder lookup handles separated runs, CR, LF, CRLF, accents, case and changes", () =>
        {
            string database = Path.Combine(fixture, "runs.md5");
            const string text = "[Database]\r\n; /Ä/One.sid\r1=0:01\r\n  ;   /B/Skip.sid \n2=0:02\n"
                + "; /ä/Two.sid \r\n3=0:03\n; /Ä/Nested/Skip.sid\n4=0:04\n; /Ä/Three.sid\r5=0:05";
            File.WriteAllText(database, text, SidCharset.HvscDocuments);
            var expected = HvscDatabaseIndex.SongLengthsIn(File.ReadAllBytes(database))
                .Where(e => e.Path.StartsWith("/Ä/", StringComparison.OrdinalIgnoreCase) && e.Path.LastIndexOf('/') == 2);
            var got = HvscDatabaseIndex.SongLengthsIn(database, "/ä/");
            if (got.Count != 3 || !got.SequenceEqual(expected) || HvscDatabaseIndex.SongLengthsIn(database, "/absent/").Count != 0)
                return false;

            File.AppendAllText(database, "\n; /Ä/Four.sid\n6=0:06\n", SidCharset.HvscDocuments);
            var updated = HvscDatabaseIndex.SongLengthsIn(database, "/Ä/");
            return updated.Count == 4 && updated[^1].Line == "6=0:06";
        }, "repeated sections include only direct children in database order and the offsets refresh after a change");

        r.Check("a folder lookup reads a small slice after warm-up and can cancel before accessing the file", () =>
        {
            string database = Path.Combine(fixture, "large-folder.md5");
            try
            {
                _ = HvscDatabaseIndex.SongLengthsIn(database, "/small/", new CancellationToken(true));
                return false;
            }
            catch (OperationCanceledException) { }
            try
            {
                _ = FolderDetails.Read([mainTune], mainRoot, new CancellationToken(true)).First();
                return false;
            }
            catch (OperationCanceledException) { }

            using (var file = new StreamWriter(database, false, SidCharset.HvscDocuments))
            {
                file.WriteLine("[Database]\n; /Small/First.sid\n00000000000000000000000000000001=1:00");
                for (int i = 0; i < 10_000; i++)
                    file.WriteLine($"; /Big/{i}.sid\n00000000000000000000000000000002=2:00");
            }
            var expected = HvscDatabaseIndex.SongLengthsIn(database, "/small/");
            long start = GC.GetAllocatedBytesForCurrentThread();
            for (int i = 0; i < 5; i++)
                if (!expected.SequenceEqual(HvscDatabaseIndex.SongLengthsIn(database, "/small/")))
                    return false;
            long bytes = GC.GetAllocatedBytesForCurrentThread() - start;
            Console.WriteLine($"          five folder lookups: {bytes:N0} bytes");
            return expected.Count == 1 && bytes < 256 * 1024;
        }, "an already cancelled operation needs no database, and five warm calls allocate less than half the file size");

        r.Check("an explicit rebuild refreshes paths even when the database stamp is unchanged", () =>
        {
            string dir = Directory.CreateDirectory(Path.Combine(fixture, "same-stamp")).FullName;
            string db = Path.Combine(dir, "Songlengths.md5"), cache = Path.Combine(dir, "index.bin");
            string stil = Path.Combine(dir, "STIL.txt");
            void Write(char symbol)
            {
                File.WriteAllBytes(Path.Combine(dir, $"{symbol}.sid"), Fixtures.SilentPsid());
                File.WriteAllText(db, $"[Database]\n; /{symbol}.sid\n{new string(symbol, 32)}=0:10\n");
                File.WriteAllText(stil, $"/{symbol}.sid\nCOMMENT: test\n");
            }
            Write('A');
            DateTime oldDb = File.GetLastWriteTimeUtc(db), oldStil = File.GetLastWriteTimeUtc(stil);
            string PathAt(bool force) =>
                TuneIndex.Load(dir, db, stil, null, default, cache, force).Find("", 1).Shown.Single().Path;
            if (PathAt(false) != "/A.sid" || !HvscDatabaseIndex.HasStilEntry(stil, "/A.sid")
                || HvscDatabaseIndex.FindSongLengthLine(db, [new string('a', 32)]) is null)
                return false;
            Write('B');
            File.SetLastWriteTimeUtc(db, oldDb);
            File.SetLastWriteTimeUtc(stil, oldStil);
            if (PathAt(true) != "/B.sid" || !HvscDatabaseIndex.HasStilEntry(stil, "/B.sid")
                || HvscDatabaseIndex.HasStilEntry(stil, "/A.sid")
                || HvscDatabaseIndex.FindSongLengthLine(db, [new string('b', 32)])?.HvscPath != "/B.sid"
                || HvscDatabaseIndex.FindSongLengthLine(db, [new string('a', 32)]) is not null)
                return false;
            Write('C');
            File.SetLastWriteTimeUtc(db, oldDb);
            HvscDatabaseIndex.Invalidate();
            return !HvscDatabaseIndex.PathListIsBuilt(db) && PathAt(false) == "/C.sid";
        }, "manual rebuild reads the current catalogue and invalidating the collection releases all three caches");

        r.Check("switching database paths evicts old indexes and preserves an active reader", () =>
        {
            string[] databases = [.. Enumerable.Range(0, 4).Select(i => Path.Combine(fixture, $"bounded-{i}.md5"))];
            for (int i = 0; i < databases.Length; i++)
                File.WriteAllText(databases[i], $"; /{i}.sid\n");
            var first = HvscDatabaseIndex.GetPathList(databases[0]);
            foreach (string db in databases.Skip(1))
                _ = HvscDatabaseIndex.GetPathList(db);
            return !HvscDatabaseIndex.PathListIsBuilt(databases[0]) && !HvscDatabaseIndex.PathListIsBuilt(databases[1])
                && HvscDatabaseIndex.PathListIsBuilt(databases[2]) && HvscDatabaseIndex.PathListIsBuilt(databases[3])
                && first[0] == "/0.sid";
        }, "only the two most recent databases stay cached, and an earlier caller can finish its work");

        r.Check("STIL search and the detail view use exact or unambiguous case-insensitive paths", () =>
        {
            string dir = Directory.CreateDirectory(Path.Combine(fixture, "case-stil")).FullName;
            string db = Path.Combine(dir, "Songlengths.md5"), cache = Path.Combine(dir, "index.bin");
            string stil = Path.Combine(dir, "STIL.txt");
            File.WriteAllBytes(Path.Combine(dir, "Demo.sid"), Fixtures.SilentPsid());
            File.WriteAllText(db, "; /Demo.sid\n");
            int Search(string text) => TuneIndex.Load(dir, db, stil, null, default, cache).Find("stil:" + text, 1).Total;
            File.WriteAllText(stil, "/demo.sid\nCOMMENT: Zircon\n");
            if (Search("zircon") != 1 || Search("zirconx") != 0 || !HvscDatabaseIndex.HasStilEntry(stil, "/Demo.sid"))
                return false;
            File.AppendAllText(stil, "/Demo.sid\nCOMMENT: Quartz\n");
            return Search("zircon") == 0 && Search("quartz") == 1
                && HvscDatabaseIndex.FindStilEntry(stil, "/Demo.sid").Contains("COMMENT: Quartz")
                && HvscDatabaseIndex.FindStilEntry(stil, "/demo.sid").Contains("COMMENT: Zircon")
                && !HvscDatabaseIndex.HasStilEntry(stil, "/DEMO.sid");
        }, "a unique case change still matches and distinct entries keep their own text");

        r.Check("overlapping readers keep their own STIL text and the same header fields across refreshes", () =>
        {
            string dir = Directory.CreateDirectory(Path.Combine(fixture, "shared-fields")).FullName;
            string db = Path.Combine(dir, "Songlengths.md5"), stil = Path.Combine(dir, "STIL.txt");
            string[] names = ["Amber", "Bronze", "Copper"];
            foreach (string name in names)
                File.WriteAllBytes(Path.Combine(dir, name + ".sid"), Fixtures.SilentPsid());
            File.WriteAllLines(db, names.Select(name => $"; /{name}.sid"));
            File.WriteAllText(stil, "/Amber.sid\nCOMMENT: Zircon\n");
            var first = TuneIndex.Load(dir, db, stil, null, default, Path.Combine(dir, "index.bin"));
            var blank = first.RetryStil(dir, db, null, default);
            File.WriteAllText(stil, "/Copper.sid\nCOMMENT: Zircon\n");
            var latest = blank.RetryStil(dir, db, stil, default);
            TuneIndex[] views = [first, blank, latest];
            bool[] results = new bool[12];
            Parallel.For(0, results.Length, i =>
            {
                int row = i % views.Length;
                var match = views[row].Find("stil:zircon", 1);
                var header = views[row].Find("title:" + names[row], 1);
                results[i] = header.Total == 1 && header.Shown[0].Path == "/" + names[row] + ".sid"
                    && (row == 1 ? match.Total == 0 : match.Total == 1 && match.Shown[0].Path == header.Shown[0].Path);
            });
            return results.All(ok => ok);
        });

        r.Check("a partially entered or deleted surrogate pair does not break the search", () =>
        {
            string db = Path.Combine(mainRoot, "DOCUMENTS", "Songlengths.md5");
            var index = TuneIndex.Load(mainRoot, db, null, null, default, Path.Combine(fixture, "surrogates.bin"));
            return new[] { "title:tüne", "tune\ud83c", "tune\ud83c\udf89", "title:\udf89tune", "\ud83c" }
                    .All(query => index.Find(query, 1).Total == 1)
                && index.Find("missing\ud83c", 1).Total == 0;
        }, "a complete emoji and either half of it act as separators without hiding valid terms");

        r.Check("spelling suggestions allocate for distinct words and retain first occurrence order", () =>
        {
            string[] row = [" alpha one beta alpha ", " two gamma beta ", " ignored "];
            string[] keys = [.. Enumerable.Repeat(row, 5000).SelectMany(fields => fields),
                " gamma delta ", " epsilon delta ", " ignored "];
            _ = TuneIndex.SpellingWords(keys);
            long before = GC.GetAllocatedBytesForCurrentThread();
            string[] words = TuneIndex.SpellingWords(keys);
            long allocated = GC.GetAllocatedBytesForCurrentThread() - before;
            Console.WriteLine($"          spelling dictionary for {keys.Length / row.Length} repeated rows: {allocated:N0} bytes");
            return allocated < 32 * 1024 && words.SequenceEqual(["alpha", "beta", "gamma", "delta", "epsilon"]);
        }, "title and author words longer than three characters, no per-row strings or arrays");

        r.Check("the technical flag and the first incomplete term belong to the same search", () =>
        {
            string db = Path.Combine(mainRoot, "DOCUMENTS", "Songlengths.md5");
            const string query = "size:< load:$1000 format:unknown";
            using var search = new HvscSearch(mainRoot, db, null);
            var pending = search.Find(query, 5);
            var index = TuneIndex.Load(mainRoot, db, null, null, default, Path.Combine(fixture, "notes.bin"));
            var result = index.Find(query, 5, out string note, out bool technical);
            _ = index.Find("size:<", 5, out string incomplete, out bool hasFacts);
            return pending.Technical && pending.Refresh && pending.Note.StartsWith(note, StringComparison.Ordinal)
                && result.Total == 1 && technical && note.StartsWith("size:", StringComparison.Ordinal)
                && !hasFacts && incomplete == note;
        }, "both path-only and full results describe the valid filter while retaining the hint for the first unfinished one");

        r.Check("an index checkpoint is reusable and larger catalogues avoid repeated full rewrites", () =>
        {
            var (root, files) = Fixtures.ShortTuneCollection(fixture, "checkpoint", ["First.sid", "Second.sid"], 1, "0:20");
            string db = Path.Combine(root, "DOCUMENTS", "Songlengths.md5"), cache = Path.Combine(root, "index.bin");
            string path = HvscDatabaseIndex.GetPathList(db)[0];
            var cached = TuneIndex.ParseTune(path, File.ReadAllBytes(files[0])) with { Title = "Checkpoint" };
            TuneIndex.Save(root, db, new Dictionary<string, FoundTune> { [path] = cached }, cache);
            File.Delete(files[0]);
            var tunes = TuneIndex.Load(root, db, null, null, default, cache).Find("", 2).Shown;
            if (tunes.Count != 2 || tunes[0].Title != "Checkpoint" || tunes[1].ReadFailed)
                return false;

            int ready = 0, records = 0;
            const int count = 61_722;
            while (ready < count)
            {
                int next = TuneIndex.NextCheckpoint(ready, count);
                if (next <= ready || next - ready > 25_000 || next > count)
                    return false;
                records += next;
                ready = next;
            }
            return TuneIndex.NextCheckpoint(0, count) == 5000 && records < 3 * count;
        }, "resume an existing prefix even after its source is removed, with less than three catalogues written at HVSC scale");

        r.Check("folder labels are reused while scrolling and adapt to the displayed file name", () =>
        {
            var details = new TuneDetails("Test Title", "Author", "1987", 3, TimeSpan.FromSeconds(15), true);
            if (details.Credits("Test_Title.sid") != "Author, 1987"
                || details.Credits("Other.sid") != "Test Title  ·  Author, 1987"
                || details.Facts != "0:15  3 songs  STIL")
                return false;
            long before = GC.GetAllocatedBytesForCurrentThread();
            int length = 0;
            for (int i = 0; i < 500; i++)
                length += details.Credits("Other.sid").Length + details.Facts.Length;
            return length > 0 && GC.GetAllocatedBytesForCurrentThread() - before < 4096;
        }, "five hundred repeated calls reuse the prepared credits and facts");

        r.Check("a missing, empty, truncated or oversized file is retried when the saved search index opens again", () =>
        {
            (string root, string[] tunes) = Fixtures.ShortTuneCollection(fixture, "recover",
                ["Good.sid", "Missing.sid", "Large.sid", "Empty.sid", "Truncated.sid"], songs: 1, length: "0:30", _ => Fixtures.SilentPsid(1));
            string database = Path.Combine(root, "DOCUMENTS", "Songlengths.md5");
            string cache = Path.Combine(root, "index.bin");
            TuneIndex Load() => TuneIndex.Load(root, database, null, null, CancellationToken.None, cache);
            File.Delete(tunes[1]);
            using (var large = new FileStream(tunes[2], FileMode.Open, FileAccess.Write))
                large.SetLength((1 << 20) + 1);
            File.WriteAllBytes(tunes[3], []);
            File.WriteAllBytes(tunes[4], Fixtures.SilentPsid(1)[..0x7C]);
            TuneIndex first = Load();
            bool missing = first.Find("load:$1000", 10).Total == 1
                && first.Find("", 10).Shown.Count(t => t.ReadFailed) == 4;

            // Hold the catalogue fixed. The successful entry remains cached, so
            // even removing that file cannot hide a full rebuild from this test.
            File.Delete(tunes[0]);
            byte[] repaired = Fixtures.SilentPsid(1);
            "Recovered"u8.CopyTo(repaired.AsSpan(0x16));
            foreach (string file in tunes.Skip(1))
                File.WriteAllBytes(file, repaired);
            TuneIndex second = Load();
            foreach (string file in tunes.Skip(1))
                File.Delete(file);
            TuneIndex third = Load();
            return missing && second.Find("load:$1000", 10).Total == 5 && second.Find("title:recovered", 10).Total == 4
                && third.Find("load:$1000", 10).Total == 5 && third.Find("title:recovered", 10).Total == 4;
        }, "only the failed reads are retried, and the repaired index survives another restart");

        r.Check("a short header and a wrong signature never claim songs or permanent titles", () =>
        {
            var (root, files) = Fixtures.ShortTuneCollection(fixture, "bad-signatures", ["Short.sid", "Wrong.sid"], 1, "0:17");
            string db = Path.Combine(root, "DOCUMENTS", "Songlengths.md5"), cache = Path.Combine(root, "index.bin");
            File.WriteAllBytes(files[0], Fixtures.SilentPsid(1)[..18]);
            byte[] sid = Fixtures.SilentPsid(1);
            "Stale"u8.CopyTo(sid.AsSpan(0x16));
            sid[0] = (byte)'X';
            File.WriteAllBytes(files[1], sid);
            if (FolderDetails.Read(files, root, default).Single().Any(t => t.Title.Length != 0 || t.Songs != 0 || t.Length is not null))
                return false;
            TuneIndex Load() => TuneIndex.Load(root, db, null, null, default, cache);
            if (Load().Find("", 2).Shown.Any(t => !t.ReadFailed || t.Title.Length != 0))
                return false;
            sid[0] = (byte)'P';
            "Repaired"u8.CopyTo(sid.AsSpan(0x16));
            File.WriteAllBytes(files[1], sid);
            return Load().Find("title:repaired load:$1000", 1).Total == 1;
        }, "the folder and search agree on header validity and the repaired file is indexed with its unchanged catalogue");

        r.Check("an old cached title without technical data recovers after a header repair", () =>
        {
            var (root, files) = Fixtures.ShortTuneCollection(fixture, "legacy-signature", ["Good.sid"], 1, "0:17");
            string db = Path.Combine(root, "DOCUMENTS", "Songlengths.md5"), cache = Path.Combine(root, "index.bin");
            const string path = "/MUSICIANS/T/Good.sid";
            TuneIndex.Save(root, db, new Dictionary<string, FoundTune> { [path] = new(path, "Stale", "", "") }, cache);
            var recovered = TuneIndex.Load(root, db, null, null, default, cache).Find("", 1).Shown.Single();
            File.Delete(files[0]);
            return recovered is { Title: "", Facts.Load: 0x1000, ReadFailed: false }
                && TuneIndex.Load(root, db, null, null, default, cache).Find("load:$1000", 1).Total == 1;
        }, "the valid file replaces the v3 title-only entry and its technical data is persisted");

        r.Check("a cancelled index load leaves the current index available and a blank old entry can recover", () =>
        {
            (string root, string[] tunes) = Fixtures.ShortTuneCollection(fixture, "legacy-empty", ["New.sid"], 1, "0:30");
            string database = Path.Combine(root, "DOCUMENTS", "Songlengths.md5"), cache = Path.Combine(root, "index.bin");
            const string path = "/MUSICIANS/T/New.sid";
            TuneIndex.Save(root, database, new Dictionary<string, FoundTune> { [path] = new(path, "", "", "") }, cache);
            byte[] previous = File.ReadAllBytes(cache);
            using var cancel = new CancellationTokenSource();
            cancel.Cancel();
            try
            {
                TuneIndex.Load(root, database, null, null, cancel.Token, cache);
                return false;
            }
            catch (OperationCanceledException)
            {
                if (!File.ReadAllBytes(cache).SequenceEqual(previous))
                    return false;
            }
            TuneIndex recovered = TuneIndex.Load(root, database, null, null, default, cache);
            File.Delete(tunes[0]);
            return recovered.Find("load:$1000", 1).Total == 1
                && TuneIndex.Load(root, database, null, null, default, cache).Find("load:$1000", 1).Total == 1;
        }, "cancellation is observed even on a cache hit, then the formerly empty entry is read and saved");

        r.Check("search result text keeps empty fields, technical details and credits inexpensive", () =>
        {
            TuneFacts facts = TuneFacts.Parse(Fixtures.SilentPsid(1))! with { Flags = 0, Routine = "" };
            TuneFacts multi = facts with { Sids = 3, Flags = 0x3C, Routine = "Test_Routine" };
            var tune = new FoundTune("/Tune.sid", "Demo", "Author", "1987", facts);
            if (tune.Credits != "Author, 1987" || (tune with { Author = "" }).Credits != "1987"
                || (tune with { Released = "" }).Credits != "Author" || (tune with { Author = "", Released = "" }).Credits != ""
                || facts.Describe() != "$1000-$103F" || multi.Describe() != "$1000-$103F, 6581/8580, PAL/NTSC, 3 SIDs, Test Routine")
                return false;

            long start = GC.GetAllocatedBytesForCurrentThread();
            int length = 0;
            for (int i = 0; i < 500; i++)
                length += tune.Credits.Length + facts.Describe().Length;
            long bytes = GC.GetAllocatedBytesForCurrentThread() - start;
            Console.WriteLine($"          500 credits and technical descriptions: {bytes:N0} bytes");
            return length == 500 * ("Author, 1987".Length + "$1000-$103F".Length) && bytes < 80 * 1024;
        }, "the same strings, under 80 KiB per 500 pairs after warm-up");

        r.Check("a search with few or many hits avoids allocating a predicate or a result slot per tune", () =>
        {
            // A non-power-of-two index also exercises the unused tail of rented buffers.
            const int count = 16_385;
            string database = Path.Combine(fixture, "many.md5"), cache = Path.Combine(fixture, "many.bin");
            TuneFacts facts = TuneFacts.Parse(Fixtures.SilentPsid(1))! with { Routine = "GoatTracker_V2.x" };
            var tunes = new Dictionary<string, FoundTune>();
            for (int i = 0; i < count; i++)
            {
                string path = $"/T/{i}.sid";
                tunes.Add(path, new FoundTune(path, "Example", "", i % 2 == 0 ? "1985" : "1986", facts));
            }
            File.WriteAllLines(database, tunes.Keys.Select(path => $"; {path}"));
            TuneIndex.Save(fixture, database, tunes, cache);
            TuneIndex index = TuneIndex.Load(fixture, database, null, null, default, cache);

            (string Query, int Hits)[] cases =
            [
                ("year:1970", 0), ("year:1985", count / 2 + 1), ("load:$1000", count), ("example", count),
                ("routine:Goat-Tracker", count), ("player:cadaver", count), ("routine:none", 0),
            ];
            bool Correct(string query, int hits)
            {
                var (shown, total) = index.Find(query, 10);
                return total == hits && shown.Count == Math.Min(hits, 10)
                    && (hits == 0 || shown[^1].Path == (query == "year:1985" ? "/T/18.sid" : "/T/9.sid"));
            }

            foreach ((string query, int hits) in cases)
            {
                // Include worker threads. Take the quietest of several warm calls so
                // unrelated background work cannot spoil a single measurement.
                if (!Correct(query, hits))
                    return false;
                long best = long.MaxValue;
                for (int i = 0; i < 5; i++)
                {
                    long before = GC.GetTotalAllocatedBytes(precise: true);
                    if (!Correct(query, hits))
                        return false;
                    best = Math.Min(best, GC.GetTotalAllocatedBytes(precise: true) - before);
                }
                Console.WriteLine($"          {query} over {count} tunes: {best:N0} bytes");
                if (best >= 256 * 1024)  // one captured predicate per tune alone cost over 1 MB
                    return false;
            }

            return Enumerable.Range(0, 24).AsParallel().All(i =>
            {
                var (query, hits) = cases[i % cases.Length];
                return Correct(query, hits);
            });
        }, "under 256 KiB for each warmed search, with correct counts and order even when searches overlap");

        HvscDocumentChecks.Run(r, fixture);
        HvscRecoveryChecks.Run(r, fixture);
        try { Directory.Delete(fixture, recursive: true); } catch { /* best effort */ }
    }

    public static void RunHvscDatabases(CheckRunner r, TestEnv env)
    {
        if (!r.Section("HVSC databases", Needs.Hvsc))
            return;

        string hvscRoot = env.HvscRoot!;
        string stilPath = Path.Combine(hvscRoot, "DOCUMENTS", "STIL.txt");

        r.Check("the indexed lookups return exactly what the old full scans returned", () =>
        {
            // The index replaced a top-down scan of both databases per tune load.
            // Tunes spread across the whole collection, so early, middle and late
            // entries, tunes with and without STIL text, and folder comments are all
            // compared against the old scan, kept as the reference.
            string songLengthsPath = Path.Combine(hvscRoot, "DOCUMENTS", "Songlengths.md5");
            List<string> sample = Fixtures.SpreadSample(hvscRoot).ToList();

            int stilMatches = 0, directoryMatches = 0;
            foreach (string tune in sample)
            {
                HvscCollection collection = HvscCollection.Resolve(tune, hvscRoot);
                string md5 = Convert.ToHexString(System.Security.Cryptography.MD5.HashData(File.ReadAllBytes(tune))).ToLowerInvariant();

                SongLengthInfo? indexed = SongLengthDatabase.Lookup(songLengthsPath, tune, SidTuneInfo.Empty);
                var linear = LinearHvscScan.FindSongLengths(songLengthsPath, new HashSet<string>(StringComparer.OrdinalIgnoreCase) { md5 });
                bool lengthsAgree = (indexed, linear) switch
                {
                    (null, null) => true,
                    ({ } i, { } l) => i.MatchedMd5 == l.Md5 && i.HvscPath == l.HvscPath
                        && i.Lengths.SequenceEqual(SongLengthDatabase.ParseLengthList(l.Values)),
                    _ => false,
                };

                string relative = collection.RelativePath!;
                string directoryPath = relative[..(relative.LastIndexOf('/') + 1)];
                (List<string> entry, List<string> directory) = LinearHvscScan.FindStil(stilPath, relative, directoryPath);
                StilInfo? stil = StilDatabase.Lookup(stilPath, relative, SidTuneInfo.Empty with { CurrentSong = 1 });
                bool stilAgrees = stil is null
                    ? entry.Count == 0 && directory.Count == 0
                    : stil.EntryLines.SequenceEqual(entry) && stil.DirectoryLines.SequenceEqual(directory);

                if (!lengthsAgree || !stilAgrees)
                {
                    Console.WriteLine($"          differs for {relative}: lengths {(lengthsAgree ? "agree" : "DIFFER")}, STIL {(stilAgrees ? "agrees" : "DIFFERS")}");
                    return false;
                }

                if (entry.Count > 0) stilMatches++;
                if (directory.Count > 0) directoryMatches++;
            }

            Console.WriteLine($"          {sample.Count} tunes agree; {stilMatches} with a STIL entry, {directoryMatches} with a folder comment");
            return true;
        }, "song lengths, HVSC path, STIL entry and folder comment identical for every sampled tune");

        r.Check("a tune load reads the databases once, not on every load", () =>
        {
            // The last tune in the collection is the worst case for a top-down scan.
            // Compared with a scan in the same run, not an absolute time: over a WSL
            // /mnt mount or a network share even a seek and a stat are slow.
            string tune = Fixtures.LastTune(hvscRoot)!;
            string songLengthsPath = Path.Combine(hvscRoot, "DOCUMENTS", "Songlengths.md5");
            string relative = HvscCollection.Resolve(tune, hvscRoot).RelativePath!;
            string md5 = Convert.ToHexString(System.Security.Cryptography.MD5.HashData(File.ReadAllBytes(tune))).ToLowerInvariant();

            var clock = System.Diagnostics.Stopwatch.StartNew();
            LinearHvscScan.FindSongLengths(songLengthsPath, new HashSet<string>(StringComparer.OrdinalIgnoreCase) { md5 });
            LinearHvscScan.FindStil(stilPath, relative, relative[..(relative.LastIndexOf('/') + 1)]);
            double scan = clock.Elapsed.TotalMilliseconds;

            HvscTuneMetadata.Load(tune, SidTuneInfo.Empty, hvscRoot);   // builds the index if no check has yet
            clock.Restart();
            for (int i = 0; i < 10; i++)
                HvscTuneMetadata.Load(tune, SidTuneInfo.Empty, hvscRoot);
            double indexed = clock.Elapsed.TotalMilliseconds / 10;

            Console.WriteLine($"          last tune: {indexed:0.0} ms per indexed load, {scan:0} ms for one scan of both databases");
            return indexed * 5 < scan;
        }, "an indexed load at least five times faster than one scan of both databases");

        r.Check("STIL.txt is read as ISO-8859-1, not UTF-8", () =>
        {
            // The real STIL.txt is not valid UTF-8. Read as UTF-8 every accented
            // character becomes U+FFFD, which is how it used to reach the screen.
            string accented = File.ReadLines(stilPath, SidCharset.HvscDocuments)
                .FirstOrDefault(l => l.Contains("Ein Fall f", StringComparison.Ordinal)) ?? string.Empty;
            return accented.Contains('ü') && !accented.Contains('�');
        }, "the title reads \"Ein Fall für Zwei\" with no replacement characters");

        r.Check("a tune with only a folder-level STIL comment still reports one", () =>
        {
            string folder = Path.Combine(hvscRoot, "DEMOS", "Commodore");
            if (!Directory.Exists(folder))
                CheckRunner.Skip("this HVSC has no DEMOS/Commodore folder");

            using var player = new SidPlayer(env.Roms);
            string? tune = FirstThatLoads(player, Directory.EnumerateFiles(folder, "*.sid"));
            if (tune is null)
                CheckRunner.Skip("DEMOS/Commodore holds no .sid file that loads with these ROMs");

            var metadata = HvscTuneMetadata.Load(tune, player.CurrentInfo, hvscRoot);

            // /DEMOS/Commodore/ carries a directory comment that applies to every tune
            // in it; tunes with no entry of their own used to report "no STIL entry".
            return metadata.Stil is not null && metadata.Stil.DirectoryLines.Count > 0;
        }, "StilInfo.DirectoryLines carries the folder comment");
    }

    /// <summary>
    /// Loads the first of <paramref name="files"/> that <paramref name="player"/>
    /// accepts. Without the ROMs a BASIC program is refused, and DEMOS/Commodore
    /// starts with one.
    /// </summary>
    private static string? FirstThatLoads(SidPlayer player, IEnumerable<string> files) =>
        files.FirstOrDefault(path =>
        {
            try
            {
                player.LoadSidFile(path);
                return true;
            }
            catch (InvalidOperationException)
            {
                return false;
            }
        });
}
