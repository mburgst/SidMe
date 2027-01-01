using System.Security.Cryptography;
using System.Text;
using SidMe.App;
using SidMe.Checks.Harness;
using SidMe.Config;
using SidMe.Hvsc;
using SidMe.Model;

namespace SidMe.Checks.Sections;

/// <summary>Conflicting or replaced catalogues, recoverable reads and persisted search keys.</summary>
internal static class HvscRecoveryChecks
{
    private static string Lengths(string root) => Path.Combine(root, "DOCUMENTS", "Songlengths.md5");
    private static string Stil(string root) => Path.Combine(root, "DOCUMENTS", "STIL.txt");

    // v3 had the same layout but unconditionally decoded headers as Latin-1.
    private static void MarkLegacy(string cache)
    {
        using var stream = File.Open(cache, FileMode.Open, FileAccess.ReadWrite);
        using var reader = new BinaryReader(stream);
        using var writer = new BinaryWriter(stream);
        string stamp = reader.ReadString();
        stream.Position = 0;
        writer.Write("3" + stamp[1..]);
    }

    private static void RemoveCatalogueId(string cache)
    {
        using var source = new MemoryStream(File.ReadAllBytes(cache));
        using var reader = new BinaryReader(source);
        string stamp = reader.ReadString();
        using var target = File.Create(cache);
        using var writer = new BinaryWriter(target);
        writer.Write(stamp[..stamp.LastIndexOf('|')]);
        source.CopyTo(target);
    }

    private static string Row(string file, string name, string duration = "0:11") =>
        $"; /MUSICIANS/T/{name}.sid\n{Convert.ToHexStringLower(MD5.HashData(File.ReadAllBytes(file)))}={duration}\n";

    private static byte[] Tune(string title)
    {
        byte[] file = Fixtures.SilentPsid(1);
        Encoding.UTF8.GetBytes(title).CopyTo(file, 0x16);
        return file;
    }

    public static void Run(CheckRunner r, string fixture)
    {
        r.Check("a repair during a rescan does not displace the complete result", () =>
        {
            foreach (bool newReader in new[] { false, true })
            {
                var (root, files) = Fixtures.ShortTuneCollection(fixture, "rescan-repair-" + newReader,
                    ["A.sid", "B.sid", "C.sid"], 1, "0:11", i => Tune(i switch { 0 => "Alpha", 1 => "Bravo", _ => "Chico" }));
                string db = Lengths(root), stil = Stil(root), cache = Path.Combine(root, "overlap.bin");
                File.WriteAllText(stil, "/MUSICIANS/T/B.sid\nCOMMENT: Berry\n/MUSICIANS/T/C.sid\nCOMMENT: Cherry\n");
                TuneIndex Load() => TuneIndex.Load(root, db, stil, null, default, cache);
                bool Current(TuneIndex index) => index.Find("title:chico stil:cherry", 3).Total == 2
                    && index.Find("title:bravo", 3).Total == 0;
                File.Move(files[0], files[0] + ".offline");
                TuneIndex earlier = Load();
                File.Move(files[0] + ".offline", files[0]);
                File.Copy(files[2], files[1], true);
                bool repaired = false;
                TuneIndex complete = TuneIndex.Load(root, db, stil, done =>
                {
                    if (done == 1)
                    {
                        var other = newReader ? Load() : earlier.RetryTitles(root, db, stil, false, default);
                        repaired = other.Unavailable == 0 && other.Find("title:bravo", 1).Total == 1;
                    }
                }, default, cache, rebuild: true);
                if (!repaired || earlier.Unavailable != 1 || !Current(complete) || !Current(Load()))
                    return false;
            }
            return true;
        });

        foreach (bool reopen in new[] { false, true })
        r.Check($"a repaired publication remains visible to a different player ({(reopen ? "reopen" : "retry")})", () =>
        {
            var (root, files) = Fixtures.ShortTuneCollection(fixture, "publish-repaired-" + reopen,
                ["A.sid", "B.sid"], 1, "0:11", i => Tune(i == 0 ? "Original" : "Second"));
            string db = Lengths(root), cache = Path.Combine(root, "shared.bin");
            TuneIndex Read(bool rebuild = false) => TuneIndex.Load(root, db, null, null, default, cache, rebuild);
            var first = Read(true);
            File.WriteAllBytes(files[0], Tune("Repaired"));
            File.Move(files[1], files[1] + ".away");
            var rescan = Read(true);
            File.Move(files[1] + ".away", files[1]);
            var repaired = reopen ? Read() : rescan.RetryTitles(root, db, null, false, default);
            var latest = first.RefreshPublished(root, db, null, default);
            return first.Find("title:original", 2).Total == 1 && rescan.Unavailable == 1
                && repaired.Unavailable == 0 && latest.Unavailable == 0
                && latest.Find("title:repaired", 2).Total == 1 && latest.Find("title:second", 2).Total == 1
                && ReferenceEquals(latest, latest.RefreshPublished(root, db, null, default));
        });

        r.Check("a refresh retains a known offline title without borrowing its STIL or technical facts", () =>
        {
            var (root, files) = Fixtures.ShortTuneCollection(fixture, "publish-offline",
                ["A.sid", "B.sid"], 1, "0:11", i => Tune(i == 0 ? "Original" : "Second"));
            string db = Lengths(root), stil = Stil(root), cache = Path.Combine(root, "shared.bin");
            File.WriteAllText(stil, "/MUSICIANS/T/A.sid\nCOMMENT: Apricot\n");
            TuneIndex Scan() => TuneIndex.Load(root, db, stil, null, default, cache, rebuild: true);
            var before = Scan();
            if (before.Find("stil:apricot", 2).Total != 1) return false;
            File.Move(files[0], files[0] + ".away");
            File.WriteAllBytes(files[1], Tune("Changed"));
            _ = Scan();
            var refreshed = before.RefreshPublished(root, db, stil, default);
            if (refreshed.Unavailable != 1 || refreshed.Find("title:original", 2).Shown.SingleOrDefault()
                    is not { ReadFailed: true, Facts: null }
                || refreshed.Find("stil:apricot", 2).Total != 0 || refreshed.Find("title:changed", 2).Total != 1)
                return false;
            File.Move(files[0] + ".away", files[0]);
            var back = refreshed.RetryTitles(root, db, stil, false, default);
            if (back.Unavailable != 0 || back.Find("stil:apricot", 2).Total != 1) return false;
            File.WriteAllBytes(files[0], [1, 2, 3]);
            _ = Scan();
            return back.RefreshPublished(root, db, stil, default).Find("title:original", 2).Total == 0;
        });

        r.Check("a later cancelled or unreadable scan leaves the completed rescan publishable", () =>
        {
            foreach (string kind in new[] { "cancel", "other", "failed" })
            {
                var (root, files) = Fixtures.ShortTuneCollection(fixture, "rescan-" + kind, ["A.sid"], 1,
                    "0:11", _ => Tune("Alpha"));
                string second = kind == "other"
                    ? Fixtures.ShortTuneCollection(fixture, "other-collection", ["B.sid"], 1, "0:11").Root : root;
                string cache = Path.Combine(root, "overlap.bin");
                TuneIndex Read() => TuneIndex.Load(root, Lengths(root), null, null, default, cache);
                _ = Read();
                File.WriteAllBytes(files[0], Tune("Bravo"));
                bool interrupted = false;
                var first = TuneIndex.Load(root, Lengths(root), null, progress =>
                {
                    if (progress != 1)
                        return;
                    using var cancel = new CancellationTokenSource();
                    string db = Lengths(second);
                    using var held = kind == "failed" ? File.Open(db, FileMode.Open, FileAccess.Read, FileShare.None) : null;
                    try
                    {
                        _ = TuneIndex.Load(second, db, null, _ => cancel.Cancel(), cancel.Token, cache, rebuild: true);
                    }
                    catch (OperationCanceledException) when (cancel.IsCancellationRequested) { interrupted = true; }
                    catch (IOException) when (held is not null) { interrupted = true; }
                }, default, cache, rebuild: true);
                if (!interrupted || first.Find("title:bravo", 1).Total != 1 || Read().Find("title:bravo", 1).Total != 1)
                    return false;
            }
            return true;
        });

        r.Check("a newer explicit scan wins even if it restores identical checkpoint bytes", () =>
        {
            var (root, files) = Fixtures.ShortTuneCollection(fixture, "overlap-explicit", ["A.sid"], 1, "0:11", _ => Tune("Alpha"));
            string db = Lengths(root), cache = Path.Combine(root, "overlap.bin");
            TuneIndex Load(bool scan = false, Action<double>? progress = null, CancellationToken token = default) =>
                TuneIndex.Load(root, db, null, progress, token, cache, scan);
            if (Load().Find("title:alpha", 1).Total != 1)
                return false;
            // ShortTuneCollection makes the bytes unique per file. Restore
            // those exact bytes so the catalogue key and retry bit also match.
            byte[] alpha = File.ReadAllBytes(files[0]);
            byte[] baseline = File.ReadAllBytes(cache);
            File.WriteAllBytes(files[0], Tune("Bravo"));
            var older = Load(true, done =>
            {
                if (done == 1)
                {
                    File.WriteAllBytes(files[0], alpha);
                    _ = Load(true);
                }
            });
            if (older.Find("title:bravo", 1).Total != 1 || !baseline.SequenceEqual(File.ReadAllBytes(cache)))
                return false;
            using var cancel = new CancellationTokenSource();
            File.WriteAllBytes(files[0], Tune("Chico"));
            try
            {
                _ = Load(true, _ => cancel.Cancel(), cancel.Token);
                return false;
            }
            catch (OperationCanceledException) { }
            return baseline.SequenceEqual(File.ReadAllBytes(cache)) && Load().Find("title:alpha", 1).Total == 1
                && Load(true).Find("title:chico", 1).Total == 1 && Load().Find("title:chico", 1).Total == 1;
        });

        r.Check("an earlier rescan preserves a newer installation and a changed catalogue", () =>
        {
            foreach (bool install in new[] { false, true })
            {
                var (root, files) = Fixtures.ShortTuneCollection(fixture, "rescan-install-" + install,
                    ["A.sid"], 1, "0:11", _ => Tune("Alpha"));
                const string path = "/MUSICIANS/T/A.sid";
                string db = Lengths(root), cache = Path.Combine(root, "overlap.bin");
                TuneIndex Load() => TuneIndex.Load(root, db, null, null, default, cache);
                _ = Load();
                byte[] alpha = File.ReadAllBytes(files[0]);
                File.WriteAllBytes(files[0], Tune("Bravo"));
                byte[]? winner = null;
                _ = TuneIndex.Load(root, db, null, done =>
                {
                    if (done != 1)
                        return;
                    if (install)
                    {
                        File.WriteAllBytes(files[0], alpha);
                        TuneIndex.Save(root, db, new Dictionary<string, FoundTune>
                            { [path] = TuneIndex.ParseTune(path, alpha) }, cache);
                    }
                    else
                    {
                        File.WriteAllBytes(files[0], Tune("Chico"));
                        File.WriteAllText(db, Row(files[0], "A", "0:33"));
                        _ = Load();
                    }
                    winner = File.ReadAllBytes(cache);
                }, default, cache, rebuild: true);
                if (winner is null || !winner.SequenceEqual(File.ReadAllBytes(cache))
                    || Load().Find(install ? "title:alpha" : "title:chico", 1).Total != 1)
                    return false;
            }
            return true;
        });

        foreach (string change in new[] { "catalogue", "collection", "install", "external", "retry", "reopen" })
        r.Check($"a later {change} survives an earlier publication between reading and saving", () =>
        {
            bool repair = change is "retry" or "reopen";
            var (root, files) = Fixtures.ShortTuneCollection(fixture, "write-order-" + change,
                repair ? ["A.sid", "B.sid"] : ["A.sid"], 1, "0:11", _ => Tune("Alpha"));
            string cache = Path.Combine(root, "overlap.bin");
            string db = Lengths(root);
            _ = TuneIndex.Load(root, db, null, null, default, cache);
            byte[] baseline = File.ReadAllBytes(cache);
            File.WriteAllBytes(files[0], Tune("Bravo"));
            if (repair) File.Move(files[1], files[1] + ".away");
            using var ready = new ManualResetEventSlim();
            using var finish = new ManualResetEventSlim();
            var older = Task.Run(() => TuneIndex.Load(root, db, null, done =>
            {
                if (done != 1) return;
                ready.Set();
                if (!finish.Wait(TimeSpan.FromSeconds(30)))
                    throw new TimeoutException();
            }, default, cache, rebuild: true));
            void PublishFirst()
            {
                finish.Set();
                older.GetAwaiter().GetResult();
                if (repair)
                {
                    File.Move(files[1] + ".away", files[1]);
                    var completed = change == "retry"
                        ? older.Result.RetryTitles(root, db, null, false, default)
                        : TuneIndex.Load(root, db, null, null, default, cache);
                    if (older.Result.Unavailable != 1 || completed.Unavailable != 0)
                        throw new InvalidOperationException("The intervening repair did not complete.");
                }
                // Simulate an unrelated replacement after the earlier
                // writer has released the lock. Its receipt no longer fits.
                if (change == "external")
                {
                    byte[] external = (byte[])baseline.Clone();
                    external[^1] ^= 1;
                    File.WriteAllBytes(cache, external);
                }
            }
            try
            {
                if (!ready.Wait(TimeSpan.FromSeconds(30)))
                    return false;
                var (target, tunes) = change == "collection" || repair
                    ? Fixtures.ShortTuneCollection(fixture, "write-other-" + change, ["A.sid"], 1, "0:33")
                    : (root, files);
                string lengths = Lengths(target);
                File.WriteAllBytes(tunes[0], Tune("Chico"));
                File.WriteAllText(lengths, Row(tunes[0], "A", "0:33"));
                HvscDatabaseIndex.Invalidate();
                if (change == "install")
                {
                    // Save looks up the first known tune after taking
                    // the initial checkpoint, just before publication.
                    const string path = "/MUSICIANS/T/A.sid";
                    var comparer = EqualityComparer<string>.Create((a, b) =>
                    {
                        PublishFirst();
                        return a == b;
                    }, StringComparer.Ordinal.GetHashCode);
                    TuneIndex.Save(target, lengths, new Dictionary<string, FoundTune>(comparer)
                    {
                        [path] = TuneIndex.ParseTune(path, File.ReadAllBytes(tunes[0]))
                    }, cache);
                }
                else
                    _ = TuneIndex.Load(target, lengths, null, done =>
                    {
                        if (done == 1) PublishFirst();
                    }, default, cache, rebuild: true);
                if (!finish.IsSet || older.Result.Find("title:bravo", 1).Total != 1)
                    return false;
                if (change == "external")
                {
                    baseline[^1] ^= 1;
                    return baseline.SequenceEqual(File.ReadAllBytes(cache));
                }
                File.Move(tunes[0], tunes[0] + ".offline");
                var reader = TuneIndex.Load(target, lengths, null, null, default, cache);
                return reader.Unavailable == 0 && reader.Find("title:chico", 1).Total == 1;
            }
            finally
            {
                finish.Set();
                older.GetAwaiter().GetResult();
            }
        });

        r.Check("a delayed retry cannot roll back a newer scan in the same profile", () =>
        {
            foreach (bool lateStil in new[] { false, true })
            {
                var (root, files) = Fixtures.ShortTuneCollection(fixture, "overlap-" + lateStil,
                    ["A.sid", "B.sid", "C.sid"], 1, "0:11", i => Tune(i switch { 0 => "Alpha", 1 => "Bravo", _ => "Chico" }));
                string db = Lengths(root), stil = Stil(root), cache = Path.Combine(root, "overlap.bin");
                File.WriteAllText(stil, "/MUSICIANS/T/B.sid\nCOMMENT: Berry\n/MUSICIANS/T/C.sid\nCOMMENT: Cherry\n");
                TuneIndex Load() => TuneIndex.Load(root, db, stil, null, default, cache);
                bool Current(TuneIndex index) => index.Find("title:chico stil:cherry", 3).Total == 2
                    && index.Find("title:bravo", 3).Total == 0;
                TuneIndex earlier;
                if (lateStil)
                {
                    File.WriteAllText(db, "; /MUSICIANS/T/A.sid\nbad=0:11\n" + Row(files[1], "B") + Row(files[2], "C"));
                    _ = TuneIndex.Load(root, db, null, null, default, cache, rebuild: true);
                    earlier = TuneIndex.Load(root, db, null, null, default, cache);
                }
                else
                {
                    File.Move(files[0], files[0] + ".offline");
                    earlier = Load();
                    File.Move(files[0] + ".offline", files[0]);
                }
                if (earlier.Unavailable != (lateStil ? 0 : 1) || earlier.Find("title:bravo", 3).Total != 1)
                    return false;
                DateTime stamp = File.GetLastWriteTimeUtc(cache);
                long size = new FileInfo(cache).Length;
                File.Copy(files[2], files[1], true);
                // A trailing separator cannot turn the winner into a different collection.
                string rebuiltRoot = lateStil ? root : root + Path.DirectorySeparatorChar;
                if (!Current(TuneIndex.Load(rebuiltRoot, db, stil, null, default, cache, rebuild: true)))
                    return false;
                File.SetLastWriteTimeUtc(cache, stamp);
                byte[] fresh = File.ReadAllBytes(cache);
                if (lateStil)
                {
                    File.Move(files[0], files[0] + ".offline");
                    if (fresh.Length != size || earlier.RetryStil(root, db, stil, default).Unavailable != 1)
                        return false;
                    File.Move(files[0] + ".offline", files[0]);
                }
                else if (earlier.RetryTitles(root, db, stil, false, default).Find("title:alpha", 1).Total != 1)
                    return false;
                if (!File.ReadAllBytes(cache).SequenceEqual(fresh)
                    || !Current(TuneIndex.Load(rebuiltRoot, db, stil, null, default, cache)))
                    return false;
            }
            return true;
        }, "both title recovery and late STIL leave a newer checkpoint intact, even at equal size and timestamp");

        r.Check("a resumed partial scan cannot replace a complete scan published during its last block", () =>
        {
            var (root, files) = Fixtures.ShortTuneCollection(fixture, "overlap-prefix", ["A.sid", "B.sid"],
                1, "0:11", i => Tune(i == 0 ? "Alpha" : "Bravo"));
            string db = Lengths(root), cache = Path.Combine(root, "partial.bin");
            TuneIndex Load(bool scan = false, Action<double>? progress = null) =>
                TuneIndex.Load(root, db, null, progress, default, cache, scan);
            FoundTune first = Load().Find("title:alpha", 1).Shown.Single();
            TuneIndex.Save(root, db, new Dictionary<string, FoundTune> { [first.Path] = first }, cache);
            byte[]? winner = null;
            TuneIndex resumed = Load(progress: done =>
            {
                if (done != 1)
                    return;
                File.WriteAllBytes(files[1], Tune("Chico"));
                if (Load(scan: true).Find("title:chico", 2).Total == 1)
                    winner = File.ReadAllBytes(cache);
            });
            return resumed.Find("title:bravo", 2).Total == 1 && winner is not null
                && File.ReadAllBytes(cache).SequenceEqual(winner) && Load().Find("title:chico", 2).Total == 1;
        });

        r.Check("case-only aliases keep exact local STIL unless a valid declaration contradicts the file", () =>
        {
            var (root, files) = Fixtures.ShortTuneCollection(fixture, "local-alias", ["A.sid", "B.sid"],
                1, "0:11", i => Tune(i == 0 ? "Alpha" : "Bravo"));
            string lower = Path.Combine(Path.GetDirectoryName(files[0])!, "a.sid");
            if (!File.Exists(lower))
                File.Copy(files[0], lower);
            string db = Lengths(root), stil = Stil(root), cache = Path.Combine(root, "alias.bin");
            const string own = "/MUSICIANS/T/A.sid", other = "/MUSICIANS/T/a.sid";
            foreach (string declaration in new[] { "; " + own + "\n", "; " + own + "\nbad=0:11\n",
                Row(files[0], "A"), Row(files[1], "A") })
            {
                File.WriteAllText(db, declaration + Row(files[0], "a", "0:22"));
                foreach (bool localText in new[] { true, false })
                {
                    File.WriteAllText(stil, (localText ? own + "\nCOMMENT: Apple\n" : "") + other + "\nCOMMENT: Berry\n");
                    bool apple = localText && declaration != Row(files[1], "A");
                    foreach (bool scan in new[] { true, false })
                    {
                        var index = TuneIndex.Load(root, db, stil, null, default, cache, scan);
                        bool Hit(string path, string term) => index.Find("title:alpha stil:" + term, 2).Shown.Any(t => t.Path == path);
                        if (Hit(own, "apple") != apple || Hit(own, "berry") == apple || !Hit(other, "berry") || Hit(other, "apple"))
                            return false;
                    }
                }
            }
            return true;
        }, "cold and warm searches fall back to a confirmed alias only when the exact text is missing or disqualified");

        r.Check("a third spelling or a preceding identical copy cannot separate player and search STIL", () =>
        {
            var (root, files) = Fixtures.ShortTuneCollection(fixture, "aliases-three",
                ["A.sid", "B.sid", "C.sid"], 1, "0:11", i => Tune(i == 1 ? "Bravo" : "Alpha"));
            string db = Lengths(root), stil = Stil(root), cache = Path.Combine(root, "alias.bin");
            const string own = "/MUSICIANS/T/A.sid", alias = "/MUSICIANS/T/a.sid", copy = "/MUSICIANS/T/C.sid";
            File.WriteAllText(stil, $"{own}\nCOMMENT: Apple\n{alias}\nCOMMENT: Berry\n{copy}\nCOMMENT: Cherry\n");
            if (!File.Exists(HvscCollection.FilePath(root, alias)))
                File.Copy(files[0], HvscCollection.FilePath(root, alias));
            var known = new Dictionary<string, FoundTune> { [own] = TuneIndex.ParseTune(own, Tune("Alpha")) };
            string lower = Row(files[0], "a"), identical = Row(files[2], "C"), conflict = Row(files[1], "A");
            string confirmed = Row(files[0], "A");
            foreach (string declaration in new[] { "; " + own + "\n", "; " + own + "\nbad=0:11\n", confirmed, conflict })
            foreach (string suffix in new[] { lower + identical, identical + lower,
                lower + conflict.Replace("/MUSICIANS/", "/musicians/"), lower + conflict })
            {
                File.WriteAllText(db, declaration + suffix);
                HvscDatabaseIndex.Invalidate();
                string? player = HvscTuneMetadata.Load(files[0], SidTuneInfo.Empty, root).Stil?.EntryLines.Last();
                if (player is not ("COMMENT: Apple" or "COMMENT: Berry"))
                    return false;
                bool apple = player == "COMMENT: Apple";
                foreach (int mode in new[] { 0, 1, 2 })
                {
                    // Seed an unkeyed prefix without a persisted retry bit,
                    // to cover the sparse warm verification independently.
                    if (mode == 2)
                    {
                        if (declaration == confirmed || declaration == conflict)
                            continue;
                        TuneIndex.Save(root, db, known, cache);
                    }
                    var index = TuneIndex.Load(root, db, stil, null, default, cache, rebuild: mode == 0);
                    bool Hit(string term) => index.Find("title:alpha stil:" + term, 10).Shown.Any(t => t.Path == own);
                    if (Hit("apple") != apple || Hit("berry") == apple || Hit("cherry"))
                        return false;
                }
            }
            return true;
        });

        r.Check("a sparse warm verification keeps the first named match without allocating the length index", () =>
        {
            var (root, files) = Fixtures.ShortTuneCollection(fixture, "sparse-keys", ["A.sid", "B.sid"], 1, "0:22");
            string db = Lengths(root);
            byte[] sid = File.ReadAllBytes(files[1]);
            var rows = new StringBuilder("; /MUSICIANS/T/A.sid\nbad=0:11\n");
            // A pathless hit before two named duplicates must not shift the ordinals.
            rows.AppendLine(Convert.ToHexString(MD5.HashData(sid)) + "=0:33");
            rows.Append(Row(files[1], "B")).Append(Row(files[1], "C"));
            for (int i = 0; i < 2048; i++)
                rows.AppendLine($"; /T/Tune{i}.sid\n{i:x32}=0:11");
            File.WriteAllText(db, rows.ToString());
            HvscPathList paths = HvscDatabaseIndex.CurrentPaths(db);
            long start = GC.GetAllocatedBytesForCurrentThread();
            var match = HvscDatabaseIndex.VerifyPaths(db, paths, default, unkeyedOnly: true)(0, sid);
            long bytes = GC.GetAllocatedBytesForCurrentThread() - start;
            return bytes < 64 * 1024 && match?.Path == "/MUSICIANS/T/B.sid"
                && match == HvscDatabaseIndex.VerifyPaths(db, paths, default)(0, sid);
        });

        r.Check("a mixed listing retries absent, foreign and briefly locked documents on the next block", () =>
        {
            var (_, fill) = Fixtures.ShortTuneCollection(fixture, "mixed-fill",
                Enumerable.Range(1, 99).Select(i => $"F{i}.sid").ToArray(), 1, "0:11");
            foreach (string change in new[] { "both", "lengths", "stil", "foreign", "locked", "locked-both",
                "prefer-lengths", "prefer-stil", "prefer-both" })
            {
                var (root, files) = Fixtures.ShortTuneCollection(fixture, "mixed-" + change, ["A.sid", "B.sid"], 1, "0:22");
                string db = Lengths(root), stil = Stil(root), source = root;
                string rows = Row(files[0], "A") + Row(files[1], "B", "0:22");
                const string text = "/MUSICIANS/T/B.sid\nCOMMENT: Berry\n";
                File.WriteAllText(db, rows);
                File.WriteAllText(stil, text);
                bool preferLengths = change is "prefer-lengths" or "prefer-both";
                bool preferStil = change is "prefer-stil" or "prefer-both";
                if (preferLengths)
                    File.Move(db, Path.Combine(root, "Songlengths.md5"));
                if (preferStil)
                    File.Move(stil, Path.Combine(root, "STIL.txt"));
                if (change == "foreign")
                {
                    var (other, _) = Fixtures.ShortTuneCollection(fixture, "mixed-foreign-source", ["X.sid"], 1, "0:11");
                    source = other;
                    File.WriteAllText(Lengths(other), rows);
                    File.WriteAllText(Stil(other), text);
                }
                if (change is "lengths" or "both")
                    File.Delete(db);
                if (change is "stil" or "both" or "foreign")
                    File.Delete(stil);
                string[] list = [files[0], .. fill, files[1]];
                using var pages = FolderDetails.Read(list, source, default).GetEnumerator();
                using (var locked = change.StartsWith("locked", StringComparison.Ordinal)
                    ? File.Open(db, FileMode.Open, FileAccess.Read, FileShare.None) : null)
                using (var also = change == "locked-both" ? File.Open(stil, FileMode.Open, FileAccess.Read, FileShare.None) : null)
                    if (!pages.MoveNext() || pages.Current.Count != 100)
                        return false;
                if (!File.Exists(db))
                    File.WriteAllText(db, preferLengths ? rows.Replace("0:22", "0:33") : rows);
                if (!File.Exists(stil))
                    File.WriteAllText(stil, change == "foreign" || preferStil ? "/MUSICIANS/T/A.sid\nCOMMENT: Apple\n" : text);
                if (!pages.MoveNext() || pages.Current.Single().Length != TimeSpan.FromSeconds(preferLengths ? 33 : 22)
                    || pages.Current.Single().HasStil != (change != "foreign" && !preferStil))
                    return false;
            }
            return true;
        });

        r.Check("mixed pages reuse missing document locations across loose directories", () =>
        {
            string[] files = new string[100];
            for (int i = 0; i < files.Length; i++)
            {
                var directory = Directory.CreateDirectory(Path.Combine(fixture, "loose-pages", "Dir" + i));
                files[i] = Path.Combine(directory.FullName, "Alpha.sid");
                File.WriteAllBytes(files[i], Tune("Alpha"));
            }
            using var pages = FolderDetails.Read([.. files, .. files, .. files], null, default).GetEnumerator();
            if (!pages.MoveNext())
                return false;
            long start = GC.GetAllocatedBytesForCurrentThread();
            for (int page = 1; page <= 2; page++)
                if (!pages.MoveNext() || pages.Current.Count != 100 || pages.Current.Any(row => row.Title != "Alpha"))
                    return false;
            long allocated = GC.GetAllocatedBytesForCurrentThread() - start;
            Console.WriteLine($"          two mixed pages, 100 loose directories (calling thread): {allocated:N0} bytes");
            return allocated < 1024 * 1024;
        });

        r.Check("a foreign length snapshot expires before the next block even at the same file size and time", () =>
        {
            var (root, files) = Fixtures.ShortTuneCollection(fixture, "foreign-block", ["A.sid", "B.sid"], 1, "0:11");
            var (other, _) = Fixtures.ShortTuneCollection(fixture, "foreign-block-source", ["X.sid"], 1, "0:11");
            File.Delete(Lengths(root));
            File.WriteAllText(Stil(root), "/MUSICIANS/T/A.sid\nCOMMENT: Apple\n");
            string db = Lengths(other), old = Row(files[0], "A", "0:11");
            File.WriteAllText(db, Row(files[1], "B", "0:22") + old);
            DateTime stamp = File.GetLastWriteTimeUtc(db);
            using var pages = FolderDetails.Read(Enumerable.Repeat(files[0], 101).ToArray(), other, default).GetEnumerator();
            if (!pages.MoveNext() || pages.Current.Count != 100 || pages.Current.Any(t => t.Length != TimeSpan.FromSeconds(11)))
                return false;
            // The old hit is intact. Only the first matching declaration changed.
            File.WriteAllText(db, Row(files[0], "B", "0:22") + old);
            File.SetLastWriteTimeUtc(db, stamp);
            return pages.MoveNext() && pages.Current.Single().Length == TimeSpan.FromSeconds(22);
        });

        r.Check("a second collection uses another catalogue's relative paths only through a matching file", () =>
        {
            var (root, files) = Fixtures.ShortTuneCollection(fixture, "full", ["Copy.sid", "Other.sid"], 1, "0:11");
            var (onlyLengths, b) = Fixtures.ShortTuneCollection(fixture, "lengths", ["Copy.sid"], 1, "0:22", _ => Tune("Beta"));
            var (onlyStil, c) = Fixtures.ShortTuneCollection(fixture, "stil", ["Copy.sid"], 1, "0:33", _ => Tune("Gamma"));
            File.Delete(Lengths(onlyStil));
            File.WriteAllText(Stil(root), "/MUSICIANS/T/Copy.sid\nCOMMENT: Alpha\n/MUSICIANS/T/Other.sid\nCOMMENT: Other\n");
            File.WriteAllText(Stil(onlyStil), "/MUSICIANS/T/Copy.sid\nCOMMENT: Gamma\n");

            HvscTuneMetadata Read(string file) => HvscTuneMetadata.Load(file, SidTuneInfo.Empty, root);
            TuneDetails Folder(string file) => FolderDetails.Read([file], root, default).Single().Single();
            if (Read(b[0]).Stil is not null || Folder(b[0]).HasStil
                || Read(b[0]).GetCurrentSongLength(1) != TimeSpan.FromSeconds(22)
                || Folder(b[0]).Length != TimeSpan.FromSeconds(22)
                || Read(c[0]).Stil?.EntryLines.Last() != "COMMENT: Gamma" || !Folder(c[0]).HasStil
                || Read(c[0]).SongLengths is not null || Folder(c[0]).Length is not null)
                return false;

            // Both are now genuine copies with a different name in the other collection.
            File.Copy(files[1], b[0], overwrite: true);
            File.Copy(files[1], c[0], overwrite: true);
            return Read(b[0]).Stil?.EntryLines.Last() == "COMMENT: Other" && Folder(b[0]).HasStil
                && Read(c[0]).GetCurrentSongLength(1) == TimeSpan.FromSeconds(11)
                && Folder(c[0]).Length == TimeSpan.FromSeconds(11)
                && Read(c[0]).Stil?.EntryLines.Last() == "COMMENT: Gamma";
        }, "folder and player reject unrelated data, even if a different database has the very same path");

        r.Check("search requires matching song identities before using STIL from another collection", () =>
        {
            var (root, files) = Fixtures.ShortTuneCollection(fixture, "search-local", ["One.sid", "Two.sid"], 1, "0:11");
            var (other, _) = Fixtures.ShortTuneCollection(fixture, "search-other", ["One.sid", "Renamed.sid"], 1, "0:22",
                i => i == 0 ? Tune("Different") : Fixtures.SilentPsid(1));
            File.WriteAllText(Stil(other), "/MUSICIANS/T/One.sid\nCOMMENT: Unrelated\n/MUSICIANS/T/Renamed.sid\nCOMMENT: Genuine\n");
            string cache = Path.Combine(root, "match.bin");
            TuneIndex Load() => TuneIndex.Load(root, Lengths(root), Stil(other), null, default, cache);

            bool Correct(TuneIndex index) => index.Find("stil:unrelated", 2).Total == 0
                && index.Find("stil:genuine", 2).Shown.Single().Path == "/MUSICIANS/T/Two.sid";
            if (!Correct(Load()) || !Correct(Load()))
                return false;
            using var search = new HvscSearch(root, Lengths(root), Stil(other));
            File.Move(Stil(other), Stil(other) + ".offline");
            search.Prepare().GetAwaiter().GetResult();
            if (!search.Find("One", 2).Note.Contains("STIL", StringComparison.Ordinal))
                return false;
            File.Move(Stil(other) + ".offline", Stil(other));
            search.Prepare().GetAwaiter().GetResult();
            if (search.Find("stil:genuine", 2).Total != 1 || search.Find("stil:unrelated", 2).Total != 0)
                return false;

            File.Delete(Lengths(other));
            var unpaired = Load();
            return unpaired.Find("stil:unrelated", 2).Total == 0 && unpaired.Find("stil:genuine", 2).Total == 0
                && unpaired.Count == files.Length;
        }, "cold, warm and retry use the other catalogue's paths only through an exact MD5, even after a rename");

        r.Check("reopening a search detects changed STIL and catalogue files without a manual rescan", () =>
        {
            var (root, files) = Fixtures.ShortTuneCollection(fixture, "refresh-search", ["A.sid", "B.sid"], 1, "0:11",
                i => Tune(i == 0 ? "Alpha" : "Bravo"));
            string db = Lengths(root), stil = Stil(root);
            File.WriteAllText(stil, "/MUSICIANS/T/A.sid\nCOMMENT: Apple\n/MUSICIANS/T/B.sid\nCOMMENT: Orange\n");
            using var search = new HvscSearch(root, db, stil);
            search.Prepare().GetAwaiter().GetResult();
            if (search.Find("stil:apple", 2).Total != 1 || search.Find("stil:orange", 2).Total != 1)
                return false;

            // A text-only update can reuse the loaded titles, even offline.
            File.Delete(files[0]);
            File.WriteAllText(stil, "/MUSICIANS/T/A.sid\nCOMMENT: Cherry\n");
            search.Prepare().GetAwaiter().GetResult();
            if (search.Find("title:alpha stil:cherry", 2).Total != 1 || search.Find("stil:orange", 2).Total != 0)
                return false;

            File.WriteAllText(db, "; /MUSICIANS/T/B.sid\n" + Convert.ToHexStringLower(MD5.HashData(File.ReadAllBytes(files[1]))) + "=0:12\n");
            search.Prepare().GetAwaiter().GetResult();
            return search.Count == 1 && search.Find("title:alpha", 2).Total == 0 && search.Find("title:bravo", 2).Total == 1;
        });

        r.Check("a new hash and path are visible despite an unchanged length and timestamp", () =>
        {
            var (root, files) = Fixtures.ShortTuneCollection(fixture, "new-key", ["A.sid"], 1, "0:11", _ => Tune("Alpha"));
            string db = Lengths(root);
            string next = Path.Combine(Path.GetDirectoryName(files[0])!, "C.sid");
            File.WriteAllBytes(next, Tune("Chico"));
            string Key(string file) => Convert.ToHexStringLower(MD5.HashData(File.ReadAllBytes(file)));
            string Row(string file, int seconds) => $"; /MUSICIANS/T/{Path.GetFileName(file)}\n{Key(file)}=0:{seconds}\n";
            File.WriteAllText(db, Row(files[0], 11));
            DateTime stamp = File.GetLastWriteTimeUtc(db);
            using var search = new HvscSearch(root, db, null);
            search.Prepare().GetAwaiter().GetResult();
            if (HvscDatabaseIndex.FindSongLengthLine(db, [Key(files[0])]) is null)
                return false;
            File.WriteAllText(db, Row(next, 33));
            File.SetLastWriteTimeUtc(db, stamp);
            if (HvscTuneMetadata.Load(next, SidTuneInfo.Empty, root).GetCurrentSongLength(1) != TimeSpan.FromSeconds(33))
                return false;
            search.Prepare().GetAwaiter().GetResult();
            return search.Find("title:chico", 2).Total == 1 && search.Find("title:alpha", 2).Total == 0;
        });

        r.Check("folder ranges cannot silently cut a fractional duration after an equal-size replacement", () =>
        {
            var (root, files) = Fixtures.ShortTuneCollection(fixture, "shifted-folder", ["A.sid", "B.sid"], 1, "0:11");
            string db = Lengths(root);
            string a = Row(files[0], "A", "0:11"), b = Row(files[1], "B", "0:11.987");
            string z = "; /Z/C.sid\n00000000000000000000000000000001=0:33\n";
            static string Pad(string row) => row.Insert(1, "     ");
            File.WriteAllText(db, a + b + Pad(z));
            DateTime stamp = File.GetLastWriteTimeUtc(db);
            TimeSpan? Second() => FolderDetails.Read(files, root, default, files[0]).Single()[1].Length;
            if (Second() != TimeSpan.FromMilliseconds(11987))
                return false;
            File.WriteAllText(db, a + Pad(b) + z);
            File.SetLastWriteTimeUtc(db, stamp);
            if (Second() != TimeSpan.FromMilliseconds(11987) || Second() != TimeSpan.FromMilliseconds(11987))
                return false;

            // An absent folder also needs freshness validation before returning.
            File.WriteAllText(db, z.Replace("/Z/", "/Y/", StringComparison.Ordinal) + a + Pad(b));
            File.SetLastWriteTimeUtc(db, stamp);
            return HvscDatabaseIndex.SongLengthsIn(db, "/Y/").Single().Line.EndsWith("0:33", StringComparison.Ordinal)
                && HvscDatabaseIndex.SongLengthsIn(db, "/Z/").Count == 0 && Second() == TimeSpan.FromMilliseconds(11987);
        });

        r.Check("HVSC shuffle checks the current path list before drawing from a replacement", () =>
        {
            var (root, files) = Fixtures.ShortTuneCollection(fixture, "shuffle-stamp", ["A.sid", "B.sid", "X.sid"], 1, "0:11");
            var queue = new PlayQueue(new AppConfiguration { PlayOrder = PlayOrders.ShuffleHvsc, HvscRootFolder = root });
            string db = Lengths(root);
            File.WriteAllText(db, Row(files[0], "A"));
            DateTime stamp = File.GetLastWriteTimeUtc(db);
            if (queue.After(files[2]).Single() != files[0])
                return false;
            File.WriteAllText(db, Row(files[1], "B"));
            File.SetLastWriteTimeUtc(db, stamp);
            return queue.After(files[2]).Single() == files[1];
        }, "A still exists, but only B remains in the catalogue");

        r.Check("identical catalogue bytes retain offline titles after a touch, temporary lock and restart", () =>
        {
            var (root, files) = Fixtures.ShortTuneCollection(fixture, "preserve", ["A.sid"], 1, "0:11", _ => Tune("Alpha"));
            string db = Lengths(root), stil = Stil(root);
            File.WriteAllText(stil, "/MUSICIANS/T/A.sid\nCOMMENT: Apple\n");
            bool Kept(HvscSearch search)
            {
                search.Prepare().GetAwaiter().GetResult();
                return search.Find("title:alpha stil:apple", 1) is { Total: 1, Note.Length: 0 };
            }
            using var live = new HvscSearch(root, db, stil);
            if (!Kept(live))
                return false;
            File.Delete(files[0]);
            using (File.Open(db, FileMode.Open, FileAccess.Read, FileShare.None))
                live.Prepare().GetAwaiter().GetResult();
            if (!Kept(live))
                return false;
            File.SetLastWriteTimeUtc(db, File.GetLastWriteTimeUtc(db).AddMinutes(-5));
            if (!Kept(live))
                return false;
            HvscDatabaseIndex.Invalidate();
            using var reopened = new HvscSearch(root, db, stil);
            if (!Kept(reopened))
                return false;
            // An explicit rescan still reads the actual SID even if the
            // catalogue is unchanged and the cache would match.
            File.WriteAllBytes(files[0], Tune("Bravo"));
            using var scan = new HvscSearch(root, db, stil, rebuild: true);
            scan.Prepare().GetAwaiter().GetResult();
            return scan.Find("title:bravo", 1).Total == 1 && scan.Find("stil:apple", 1).Total == 0;
        });

        r.Check("an unchanged catalogue keeps the live snapshot when another collection owns the checkpoint", () =>
        {
            var (root, files) = Fixtures.ShortTuneCollection(fixture, "live-index", ["A.sid"], 1, "0:11", _ => Tune("Alpha"));
            var (other, _) = Fixtures.ShortTuneCollection(fixture, "other-index", ["B.sid"], 1, "0:22", _ => Tune("Bravo"));
            string db = Lengths(root), stil = Stil(root);
            File.WriteAllText(stil, "/MUSICIANS/T/A.sid\nCOMMENT: Apple\n");
            using var live = new HvscSearch(root, db, stil);
            using var second = new HvscSearch(other, Lengths(other), null);
            FoundTune Alpha()
            {
                live.Prepare().GetAwaiter().GetResult();
                return live.Find("title:alpha stil:apple", 1).Shown.Single();
            }
            var original = Alpha();
            second.Prepare().GetAwaiter().GetResult();
            if (second.Find("title:bravo", 1).Total != 1)
                return false;
            File.Delete(files[0]);
            File.SetLastWriteTimeUtc(db, File.GetLastWriteTimeUtc(db).AddMinutes(-2));
            if (!ReferenceEquals(original, Alpha()))
                return false;
            File.Move(db, db + ".offline");
            live.Prepare().GetAwaiter().GetResult();
            if (live.Find("title:alpha", 1).Total != 0)
                return false;
            File.Move(db + ".offline", db);
            if (!ReferenceEquals(original, Alpha()))
                return false;
            File.WriteAllText(stil, "/MUSICIANS/T/A.sid\nCOMMENT: Cherry\n");
            File.SetLastWriteTimeUtc(db, File.GetLastWriteTimeUtc(db).AddMinutes(-2));
            live.Prepare().GetAwaiter().GetResult();
            if (live.Find("title:alpha stil:cherry", 1).Total != 1)
                return false;
            File.WriteAllText(db, "; /MUSICIANS/T/C.sid\n");
            live.Prepare().GetAwaiter().GetResult();
            return live.Find("title:alpha", 1).Total == 0 && live.Find("", 1).Shown.Single().Path == "/MUSICIANS/T/C.sid";
        });

        r.Check("a missing title retries in memory without losing the other titles to a second collection's cache", () =>
        {
            var (root, files) = Fixtures.ShortTuneCollection(fixture, "sparse", ["A.sid", "B.sid"], 1, "0:11",
                i => Tune(i == 0 ? "Alpha" : "Bravo"));
            string db = Lengths(root), stil = Stil(root);
            File.WriteAllText(stil, "/MUSICIANS/T/A.sid\nCOMMENT: Apple\n/MUSICIANS/T/B.sid\nCOMMENT: Berry\n");
            File.Move(files[1], files[1] + ".offline");
            var first = TuneIndex.Load(root, db, stil, null, default);
            if (first.Unavailable != 1 || !ReferenceEquals(first, first.RetryTitles(root, db, stil, false, default)))
                return false;
            using var search = new HvscSearch(root, db, stil);
            search.Prepare().GetAwaiter().GetResult();
            var (other, _) = Fixtures.ShortTuneCollection(fixture, "second-cache", ["C.sid"], 1, "0:11", _ => Tune("Chico"));
            _ = TuneIndex.Load(other, Lengths(other), null, null, default);
            File.Delete(files[0]);
            File.Move(files[1] + ".offline", files[1]);
            search.Prepare().GetAwaiter().GetResult();
            bool Complete(HvscSearch index) => index.Find("title:alpha stil:apple", 2).Total == 1
                && index.Find("title:bravo stil:berry load:$1000", 2) is { Total: 1, Note.Length: 0 }
                && index.Find("title:chico", 2).Total == 0;
            File.Delete(files[1]);
            using var warm = new HvscSearch(root, db, stil);
            warm.Prepare().GetAwaiter().GetResult();
            return Complete(search) && Complete(warm);
        }, "an unchanged retry shares the same index, a recovered row updates title fields and the checkpoint");

        r.Check("an intact old hit cannot hide a new exact path or a newly listed duplicate", () =>
        {
            var (root, files) = Fixtures.ShortTuneCollection(fixture, "new-exact", ["A.sid", "B.sid"], 1, "0:11",
                i => Tune(i == 0 ? "Alpha" : "Bravo"));
            string db = Lengths(root), stil = Stil(root);
            const string text = "/MUSICIANS/T/\nCOMMENT: Folder\n/MUSICIANS/T/X.sid\nCOMMENT: Apple\n/MUSICIANS/T/a.sid\nCOMMENT: Berry\n";
            File.WriteAllText(stil, text);
            File.WriteAllText(db, Row(files[0], "A") + Row(files[1], "B", "0:22"));
            DateTime stamp = File.GetLastWriteTimeUtc(stil);
            HvscTuneMetadata Read() => HvscTuneMetadata.Load(files[0], SidTuneInfo.Empty, root);
            if (Read().Stil?.EntryLines.Last() != "COMMENT: Berry")
                return false;
            File.WriteAllText(stil, text.Replace("/X.sid", "/A.sid", StringComparison.Ordinal));
            File.SetLastWriteTimeUtc(stil, stamp);
            if (Read().Stil?.EntryLines.Last() != "COMMENT: Apple")
                return false;
            stamp = File.GetLastWriteTimeUtc(db);
            File.Copy(files[1], files[0], overwrite: true);
            File.WriteAllText(db, Row(files[0], "A") + Row(files[1], "B", "0:22"));
            File.SetLastWriteTimeUtc(db, stamp);
            var updated = Read();
            return updated.GetCurrentSongLength(1) == TimeSpan.FromSeconds(11)
                && updated.Stil?.EntryLines.Last() == "COMMENT: Apple"
                && Read().SongLengths?.HvscPath == "/MUSICIANS/T/A.sid";
        });

        r.Check("a pathless length before a named duplicate keeps its duration and finds the named STIL", () =>
        {
            var (root, files) = Fixtures.ShortTuneCollection(fixture, "local-pathless", ["A.sid"], 1, "0:11", _ => Tune("Alpha"));
            var (other, _) = Fixtures.ShortTuneCollection(fixture, "paired-pathless", ["Copy.sid"], 1, "0:22");
            string named = Row(files[0], "Copy", "0:22"), first = Row(files[0], "A", "0:33");
            File.WriteAllText(Lengths(other), first[(first.IndexOf('\n') + 1)..] + named);
            File.WriteAllText(Stil(other), "/MUSICIANS/T/Copy.sid\nCOMMENT: Apple\n");
            if (SongLengthDatabase.Lookup(Lengths(other), files[0], SidTuneInfo.Empty)?.GetLengthForSubtune(1) != TimeSpan.FromSeconds(33)
                || HvscTuneMetadata.Load(files[0], SidTuneInfo.Empty, other).Stil?.EntryLines.Last() != "COMMENT: Apple")
                return false;
            foreach (int size in new[] { 1, 10 })
                if (!FolderDetails.Read([.. Enumerable.Repeat(files[0], size)], other, default, files[0]).Single().All(row => row.HasStil))
                    return false;
            return TuneIndex.Load(root, Lengths(root), Stil(other), null, default, Path.Combine(root, "checkpoint.bin"))
                .Find("title:alpha stil:apple", 1).Total == 1;
        });

        r.Check("a pathless hit and a case-only match cannot override a contradictory exact declaration", () =>
        {
            var (root, files) = Fixtures.ShortTuneCollection(fixture, "conflict", ["A.sid", "B.sid"], 1, "0:11",
                i => Tune(i == 0 ? "Alpha" : "Bravo"));
            string db = Lengths(root), a = Row(files[0], "A"), b = Row(files[1], "a", "0:22");
            string pathless = b[(b.IndexOf('\n') + 1)..];
            File.Copy(files[1], files[0], overwrite: true);
            File.WriteAllText(Stil(root), "/MUSICIANS/T/A.sid\nCOMMENT: Apple\n/MUSICIANS/T/a.sid\nCOMMENT: Berry\n");
            HvscTuneMetadata Read(string catalogue)
            {
                File.WriteAllText(db, catalogue);
                return HvscTuneMetadata.Load(files[0], SidTuneInfo.Empty, root);
            }
            if (Read(pathless).Stil?.EntryLines.Last() != "COMMENT: Apple")
                return false;
            var unknown = Read(a + pathless);
            var alternate = Read(a + b);
            return unknown.Stil is null && unknown.GetCurrentSongLength(1) == TimeSpan.FromSeconds(22)
                && alternate.GetCurrentSongLength(1) == TimeSpan.FromSeconds(22)
                && alternate.Stil?.EntryLines.Last() == "COMMENT: Berry";
        });

        r.Check("a foreign STIL catalogue can supply a missing or invalid local digest", () =>
        {
            var (root, files) = Fixtures.ShortTuneCollection(fixture, "no-key", ["A.sid"], 1, "0:11");
            var (other, source) = Fixtures.ShortTuneCollection(fixture, "has-key", ["A.sid", "B.sid"], 1, "0:11",
                i => Tune(i == 0 ? "Alpha" : "Bravo"));
            string db = Lengths(root), stil = Stil(other), cache = Path.Combine(root, "checkpoint.bin");
            File.WriteAllText(stil, "/MUSICIANS/T/A.sid\nCOMMENT: Apple\n/MUSICIANS/T/B.sid\nCOMMENT: Berry\n");
            File.Copy(source[1], files[0], overwrite: true);
            bool Correct(TuneIndex index) => index.Find("title:bravo stil:berry", 2).Total == 1
                && index.Find("stil:apple", 2).Total == 0;
            foreach (string value in new[] { "", "bad=0:11\n" })
            {
                File.WriteAllText(db, "; /MUSICIANS/T/A.sid\n" + value);
                var cold = TuneIndex.Load(root, db, stil, null, default, cache, rebuild: true);
                var warm = TuneIndex.Load(root, db, stil, null, default, cache);
                if (!Correct(cold) || !Correct(warm)
                    || HvscTuneMetadata.Load(files[0], SidTuneInfo.Empty, other).Stil?.EntryLines.Last() != "COMMENT: Berry")
                    return false;
                File.Move(files[0], files[0] + ".offline");
                if (!Correct(cold.RetryStil(root, db, stil, default)) || !Correct(warm.RetryStil(root, db, stil, default)))
                    return false;
                File.Move(files[0] + ".offline", files[0]);
            }
            return true;
        });

        r.Check("an unkeyed local copy uses its confirmed original for STIL in the search, player and active row", () =>
        {
            var (root, files) = Fixtures.ShortTuneCollection(fixture, "unkeyed-local", ["A.sid", "B.sid"], 1, "0:11",
                i => Tune(i == 0 ? "Alpha" : "Bravo"));
            string db = Lengths(root), stil = Stil(root), cache = Path.Combine(root, "checkpoint.bin");
            string first = Row(files[0], "A"), second = Row(files[1], "B", "0:22");
            File.Copy(files[1], files[0], overwrite: true);
            foreach (string a in new[] { "; /MUSICIANS/T/A.sid\n", "; /MUSICIANS/T/A.sid\nbad=0:11\n", first, Row(files[0], "A") })
            {
                bool own = a == Row(files[1], "A");
                File.WriteAllText(db, a + second);
                File.WriteAllText(stil, "/MUSICIANS/T/A.sid\nCOMMENT: Apple\n/MUSICIANS/T/B.sid\nCOMMENT: Berry\n");
                var meta = HvscTuneMetadata.Load(files[0], SidTuneInfo.Empty, root);
                if (meta.GetCurrentSongLength(1) != TimeSpan.FromSeconds(own ? 11 : 22)
                    || meta.Stil?.EntryLines.Last() != (own ? "COMMENT: Apple" : "COMMENT: Berry"))
                    return false;
                foreach (bool rebuild in new[] { true, false })
                {
                    var index = TuneIndex.Load(root, db, stil, null, default, cache, rebuild);
                    if (index.Find("title:bravo stil:apple", 2).Total != (own ? 1 : 0)
                        || index.Find("title:bravo stil:berry", 2).Total != (own ? 1 : 2))
                        return false;
                }
                File.WriteAllText(stil, "/MUSICIANS/T/A.sid\nCOMMENT: Apple\n");
                if (FolderDetails.Read(files, root, default, files[0]).Single()[0].HasStil != own)
                    return false;
            }
            return true;
        });

        r.Check("a warm unkeyed row retries a temporary outage when joining a second STIL catalogue", () =>
        {
            var (root, files) = Fixtures.ShortTuneCollection(fixture, "unkeyed-retry", ["A.sid"], 1, "0:11", _ => Tune("Alpha"));
            var (other, _) = Fixtures.ShortTuneCollection(fixture, "unkeyed-text", ["Copy.sid"], 1, "0:11", _ => Tune("Alpha"));
            File.WriteAllText(Stil(other), "/MUSICIANS/T/Copy.sid\nCOMMENT: Apple\n");
            foreach (string key in new[] { "", "bad=0:11\n" })
            {
                File.WriteAllText(Lengths(root), "; /MUSICIANS/T/A.sid\n" + key);
                using (var cold = new HvscSearch(root, Lengths(root), Stil(other), rebuild: true))
                {
                    cold.Prepare().GetAwaiter().GetResult();
                    if (cold.Find("title:alpha stil:apple", 1).Total != 1)
                        return false;
                }
                using var warm = new HvscSearch(root, Lengths(root), Stil(other));
                File.Move(files[0], files[0] + ".offline");
                warm.Prepare().GetAwaiter().GetResult();
                var offline = warm.Find("title:alpha", 1);
                if (offline.Total != 1 || !offline.Shown[0].ReadFailed || offline.Note.Length == 0
                    || warm.Find("stil:apple", 1).Total != 0)
                    return false;
                File.Move(files[0] + ".offline", files[0]);
                warm.Prepare().GetAwaiter().GetResult();
                if (warm.Find("title:alpha stil:apple", 1) is not { Total: 1, Note.Length: 0 })
                    return false;
            }
            return true;
        });

        r.Check("a warm unkeyed row never combines an old title with another SID's foreign STIL", () =>
        {
            var (root, files) = Fixtures.ShortTuneCollection(fixture, "changed-unkeyed", ["A.sid"], 1, "0:11");
            var (other, source) = Fixtures.ShortTuneCollection(fixture, "keyed-text", ["A.sid", "B.sid"], 1, "0:11",
                i => Tune(i == 0 ? "Alpha" : "Bravo"));
            string db = Lengths(root), stil = Stil(other), cache = Path.Combine(root, "checkpoint.bin");
            File.WriteAllText(stil, "/MUSICIANS/T/A.sid\nCOMMENT: Apple\n/MUSICIANS/T/B.sid\nCOMMENT: Berry\n");
            foreach (string value in new[] { "", "bad=0:11\n" })
            {
                File.WriteAllText(db, "; /MUSICIANS/T/A.sid\n" + value);
                File.Copy(source[0], files[0], overwrite: true);
                var cold = TuneIndex.Load(root, db, null, null, default, cache, rebuild: true);
                var warm = TuneIndex.Load(root, db, null, null, default, cache);
                File.Copy(source[1], files[0], overwrite: true);
                var late = warm.RetryStil(root, db, stil, default);
                if (TuneIndex.Load(root, db, null, null, default, cache).Find("title:bravo", 1).Total != 1)
                    return false; // also persisted when the second STIL database goes away
                var reopened = TuneIndex.Load(root, db, stil, null, default, cache);
                bool Bravo(TuneIndex index) => index.Find("title:bravo stil:berry", 1).Total == 1
                    && index.Find("title:alpha", 1).Total == 0 && index.Find("stil:apple", 1).Total == 0;
                if (!Bravo(late) || !Bravo(reopened) || warm.Find("title:alpha", 1).Total != 1 ||
                    cold.RetryStil(root, db, stil, default).Find("title:alpha stil:apple", 1).Total != 1)
                    return false;
                if (!FolderDetails.Read([files[0], files[0]], other, default).Single().All(row => row.HasStil))
                    return false;
                File.Delete(files[0]);
                if (!Bravo(late.RetryStil(root, db, stil, default)))
                    return false;
                var offline = TuneIndex.Load(root, db, stil, null, default, cache);
                if (offline.Unavailable != 1 || offline.Find("title:bravo", 1).Total != 1 || offline.Find("stil:berry", 1).Total != 0)
                    return false;
            }
            return true;
        });

        r.Check("unverified offline rows hide STIL regardless of cache state, playlist order or batch boundary", () =>
        {
            var (root, files) = Fixtures.ShortTuneCollection(fixture, "offline-order", ["A.sid", "B.sid"], 1, "0:11",
                i => Tune(i == 0 ? "Alpha" : "Bravo"));
            string db = Lengths(root), stil = Stil(root), cache = Path.Combine(root, "index.bin");
            File.WriteAllText(stil, "/MUSICIANS/T/B.sid\nCOMMENT: Berry\n");
            File.Move(files[1], files[1] + ".offline");
            TuneIndex Open(bool force = false) => TuneIndex.Load(root, db, stil, null, default, cache, force);
            foreach (var index in new[] { Open(), Open(), Open(true) })
                if (index.Unavailable != 1 || index.Find("stil:berry", 1).Total != 0)
                    return false;
            string[] listing = [files[1], .. Enumerable.Repeat(files[0], 98), files[1], files[1]];
            if (FolderDetails.Read(listing, root, default).SelectMany(rows => rows).Any(row => row.HasStil))
                return false;
            File.Move(files[1] + ".offline", files[1]);
            return Open().Find("title:bravo stil:berry", 1).Total == 1;
        });

        r.Check("an invalid replacement cannot acquire the old file's STIL text on disconnect", () =>
        {
            var (root, files) = Fixtures.ShortTuneCollection(fixture, "bad-offline", ["A.sid"], 1, "0:11", _ => Tune("Alpha"));
            string db = Lengths(root), stil = Stil(root), cache = Path.Combine(root, "index.bin");
            File.WriteAllText(stil, "/MUSICIANS/T/A.sid\nCOMMENT: Apple\n");
            byte[] alpha = File.ReadAllBytes(files[0]);
            byte[] bad = Tune("Bad");
            bad[5] = 77;
            File.WriteAllBytes(files[0], bad);
            int Apples() => TuneIndex.Load(root, db, stil, null, default, cache).Find("stil:apple", 1).Total;
            if (Apples() != 0 || Apples() != 0)
                return false;
            File.Delete(files[0]);
            if (Apples() != 0)
                return false;
            File.WriteAllBytes(files[0], alpha);
            return Apples() == 1;
        });

        r.Check("a mixed playlist can stop after one block and later revisit a filtered directory", () =>
        {
            var (root, files) = Fixtures.ShortTuneCollection(fixture, "streamed", ["A.sid", "B.sid"], 1, "0:11");
            var (_, others) = Fixtures.ShortTuneCollection(fixture, "streamed-other", ["C.sid"], 1, "0:33");
            File.WriteAllText(Lengths(root), Row(files[0], "A") + Row(files[1], "B", "0:22") +
                string.Concat(Enumerable.Range(1, 200).Select(i => $"; /MUSICIANS/T/Other{i}.sid\n{i:x32}=0:44\n")));
            var listing = new CountedFiles([.. Enumerable.Repeat(files[0], 100), .. Enumerable.Repeat(others[0], 100),
                files[1], .. Enumerable.Repeat(files[0], 9800)]);
            using var cancel = new CancellationTokenSource();
            using var batches = FolderDetails.Read(listing, root, cancel.Token).GetEnumerator();
            if (!batches.MoveNext() || listing.Visits != 100 || batches.Current.Any(x => x.Length != TimeSpan.FromSeconds(11))
                || !batches.MoveNext() || batches.Current.Any(x => x.Length != TimeSpan.FromSeconds(33))
                || !batches.MoveNext() || batches.Current[0].Length != TimeSpan.FromSeconds(22) || listing.Visits != 300)
                return false;
            cancel.Cancel();
            try { batches.MoveNext(); }
            catch (OperationCanceledException) { return listing.Visits <= 400; }
            return false;
        });

        r.Check("a partial listing still filters neighbours above 128 selected files", () =>
        {
            var (root, files) = Fixtures.ShortTuneCollection(fixture, "larger-selection",
                [.. Enumerable.Range(0, 129).Select(i => $"Tune{i}.sid")], 1, "0:11");
            using (var file = new StreamWriter(Lengths(root), append: true))
                for (int i = 0; i < 2048; i++)
                    file.WriteLine($"; /MUSICIANS/T/Neighbour{i}.sid\n{i:x32}=0:22");
            long Cost(int count)
            {
                string[] selection = files[..count];
                long before = GC.GetAllocatedBytesForCurrentThread();
                int known = FolderDetails.Read(selection, root, default).SelectMany(rows => rows)
                    .Count(row => row.Length == TimeSpan.FromSeconds(11));
                return known == count ? GC.GetAllocatedBytesForCurrentThread() - before : -1;
            }
            _ = Cost(129);
            long lower = Cost(128), higher = Cost(129);
            Console.WriteLine($"          folder listing (calling thread), 128 files: {lower:N0} bytes, 129: {higher:N0}");
            return lower > 0 && higher > 0 && higher < 512 * 1024;
        });

        r.Check("the second playlist block stays bounded when unrelated paths bring it up to catalogue size", () =>
        {
            var (root, files) = Fixtures.ShortTuneCollection(fixture, "second-page",
                [.. Enumerable.Range(0, 200).Select(i => $"Tune{i}.sid")], 1, "0:11");
            const int count = 4096;
            using (var file = new StreamWriter(Lengths(root), append: true))
                for (int i = files.Length; i < count; i++)
                    file.WriteLine($"; /MUSICIANS/T/Neighbour{i}.sid\n{i:x32}=0:22");
            long Cost(int size)
            {
                var selection = new CountedFiles([.. files, .. Enumerable.Repeat(Path.Combine(root, "Elsewhere.sid"), size - files.Length)]);
                using var reader = FolderDetails.Read(selection, root, default).GetEnumerator();
                if (!reader.MoveNext() || selection.Visits != 100)
                    return -1;
                long before = GC.GetAllocatedBytesForCurrentThread();
                if (!reader.MoveNext() || selection.Visits != 200 || reader.Current.Count != 100
                    || reader.Current.Any(t => t.Length != TimeSpan.FromSeconds(11)))
                    return -1;
                return GC.GetAllocatedBytesForCurrentThread() - before;
            }
            _ = Cost(count);
            long lower = Cost(count - 1), higher = Cost(count);
            Console.WriteLine($"          playlist block 2 (calling thread), {count - 1}: {lower:N0} bytes, {count}: {higher:N0}");
            return lower > 0 && higher > 0 && higher < 512 * 1024;
        });

        r.Check("interleaved folder runs keep their order and share reads without allocating per run", () =>
        {
            string path = Path.Combine(fixture, "interleaved.md5");
            var text = new StringBuilder();
            for (int i = 0; i < 2048; i++)
            {
                text.Append($"; /T/Tune{i}.sid\n{i + 1:x32}=0:11\r\n; /U/Other{i}.sid\r{i + 2049:x32}=0:22\n");
                if (i == 1023)
                    text.Append("; ").Append('x', 8192).Append('\n');
            }
            File.WriteAllText(path, text.ToString(), Encoding.Latin1);
            var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "Tune0.sid", "Tune1024.sid", "Tune2047.SID" };
            bool Read()
            {
                var rows = HvscDatabaseIndex.SongLengthsIn(path, "/T/", selectNames: _ => names);
                return rows.Select(row => row.Path).SequenceEqual(["/T/Tune0.sid", "/T/Tune1024.sid", "/T/Tune2047.sid"])
                    && rows.All(row => row.Line.EndsWith("=0:11", StringComparison.Ordinal));
            }
            if (!Read())
                return false;
            long before = GC.GetAllocatedBytesForCurrentThread();
            for (int i = 0; i < 3; i++)
                if (!Read())
                    return false;
            long bytes = GC.GetAllocatedBytesForCurrentThread() - before;
            Console.WriteLine($"          three filtered reads of 2,048 runs (calling thread): {bytes:N0} bytes");
            return bytes < 192 * 1024;
        });

        r.Check("both the directory and the playlist refresh lengths and STIL between blocks", () =>
        {
            var (root, files) = Fixtures.ShortTuneCollection(fixture, "updated-blocks",
                [.. Enumerable.Range(0, 201).Select(i => $"Tune{i}.sid")], 1, "0:11");
            string db = Lengths(root), stil = Stil(root), old = File.ReadAllText(db);
            foreach (bool folder in new[] { true, false })
            {
                File.WriteAllText(db, old);
                File.WriteAllText(stil, "/MUSICIANS/T/Tune0.sid\nCOMMENT: Old\n");
                using var pages = FolderDetails.Read(files, root, default, wholeFolder: folder).GetEnumerator();
                if (!pages.MoveNext() || !pages.Current[0].HasStil || pages.Current[0].Length != TimeSpan.FromSeconds(11))
                    return false;
                File.WriteAllText(db, old.Replace("0:11", "0:22", StringComparison.Ordinal) + "; updated\n");
                File.WriteAllText(stil, "/MUSICIANS/T/Tune100.sid\nCOMMENT: Updated\n");
                if (!pages.MoveNext() || !pages.Current[0].HasStil || pages.Current[0].Length != TimeSpan.FromSeconds(22)
                    || !pages.MoveNext() || pages.Current.Single().Length != TimeSpan.FromSeconds(22))
                    return false;
            }
            return true;
        });

        r.Check("a loose copy sees a newly earlier occurrence even with unchanged size and time", () =>
        {
            var (root, files) = Fixtures.ShortTuneCollection(fixture, "loose-earlier", ["A.sid", "B.sid"], 1, "0:11",
                i => Tune(i == 0 ? "Alpha" : "Bravo"));
            string db = Lengths(root), loose = Path.Combine(fixture, "loose-earlier.sid");
            File.Copy(files[1], loose);
            string b = Row(files[1], "B", "0:22");
            File.WriteAllText(db, Row(files[0], "A") + b);
            File.WriteAllText(Stil(root), "/MUSICIANS/T/A.sid\nCOMMENT: Apple\n/MUSICIANS/T/B.sid\nCOMMENT: Berry\n");
            DateTime stamp = File.GetLastWriteTimeUtc(db);
            bool Sees(int seconds, string comment)
            {
                var meta = HvscTuneMetadata.Load(loose, SidTuneInfo.Empty, root);
                return meta.GetCurrentSongLength(1) == TimeSpan.FromSeconds(seconds)
                    && meta.Stil?.EntryLines.Last() == "COMMENT: " + comment;
            }
            if (!Sees(22, "Berry"))
                return false;
            File.Copy(files[1], files[0], overwrite: true);
            File.WriteAllText(db, Row(files[0], "A") + b);
            File.SetLastWriteTimeUtc(db, stamp);
            return Sees(11, "Apple") && Sees(11, "Apple")
                && HvscTuneMetadata.Load(files[1], SidTuneInfo.Empty, root).GetCurrentSongLength(1) == TimeSpan.FromSeconds(22);
        });

        r.Check("a STIL touch retains identical text but a change in the middle refreshes the search", () =>
        {
            var (root, _) = Fixtures.ShortTuneCollection(fixture, "stil-digest", ["A.sid"], 1, "0:11", _ => Tune("Alpha"));
            string db = Lengths(root), stil = Stil(root), pad = new(' ', 3000);
            string Text(string comment) => $"{pad}\n/MUSICIANS/T/A.sid\nCOMMENT: {comment}\n#{pad}\n";
            File.WriteAllText(stil, Text("Apple"));
            DateTime stamp = File.GetLastWriteTimeUtc(stil);
            var index = TuneIndex.Load(root, db, stil, null, default, Path.Combine(root, "checkpoint.bin"));
            using var search = new HvscSearch(root, db, stil);
            search.Prepare().GetAwaiter().GetResult();
            File.SetLastWriteTimeUtc(stil, stamp.AddMinutes(-2));
            search.Prepare().GetAwaiter().GetResult();
            if (!index.MatchesStil(stil) || search.Find("title:alpha stil:apple", 1).Total != 1)
                return false;
            File.WriteAllText(stil, Text("Berry"));
            File.SetLastWriteTimeUtc(stil, stamp.AddMinutes(-4));
            search.Prepare().GetAwaiter().GetResult();
            return !index.MatchesStil(stil) && search.Find("title:alpha stil:apple", 1).Total == 0
                && search.Find("title:alpha stil:berry", 1).Total == 1;
        });

        r.Check("a reopened search validates both the shared paths and a cache surviving a process restart", () =>
        {
            var (root, files) = Fixtures.ShortTuneCollection(fixture, "reopen", ["A.sid", "B.sid"], 1, "0:11",
                i => Tune(i == 0 ? "Alpha" : "Bravo"));
            string db = Lengths(root);
            void Select(string file) => File.WriteAllText(db,
                $"; /MUSICIANS/T/{Path.GetFileName(file)}\n{Convert.ToHexStringLower(MD5.HashData(File.ReadAllBytes(file)))}=0:11\n");
            bool Finds(string name)
            {
                using var search = new HvscSearch(root, db, null);
                search.Prepare().GetAwaiter().GetResult();
                return search.Count == 1 && search.Find("title:" + name, 1).Total == 1;
            }
            Select(files[0]);
            DateTime stamp = File.GetLastWriteTimeUtc(db);
            if (!Finds("alpha"))
                return false;
            Select(files[1]);
            File.SetLastWriteTimeUtc(db, stamp);
            if (!Finds("bravo"))
                return false;

            HvscDatabaseIndex.Invalidate();
            File.WriteAllBytes(files[1], Tune("Chico"));
            Select(files[1]);
            File.SetLastWriteTimeUtc(db, stamp);
            return Finds("chico") && Finds("chico");
        }, "same length and time, first a renamed path and then just a new hash at the same path");

        r.Check("retry a missing SID on reopening, and limit repeated attempts if it remains absent", () =>
        {
            var (root, files) = Fixtures.ShortTuneCollection(fixture, "retry-file", ["A.sid", "B.sid"], 1, "0:11",
                i => Tune(i == 0 ? "Alpha" : "Bravo"));
            File.Move(files[0], files[0] + ".offline");
            File.Delete(files[1]);
            using var search = new HvscSearch(root, Lengths(root), null);
            search.Prepare().GetAwaiter().GetResult();
            if (search.Find("", 2).Shown.Any(tune => !tune.ReadFailed))
                return false;
            File.Move(files[0] + ".offline", files[0]);
            Task retry = search.Prepare();
            retry.GetAwaiter().GetResult();
            var found = search.Find("title:alpha", 1);
            return found.Total == 1 && !found.Shown.Single().ReadFailed && !found.Refresh
                && found.Note.Contains("rescan", StringComparison.Ordinal) && ReferenceEquals(retry, search.Prepare());
        });

        r.Check("displaced files keep retrying without rewriting identical cache rows or inheriting a disproved comment", () =>
        {
            var (root, files) = Fixtures.ShortTuneCollection(fixture, "retry-swap", ["A.sid", "B.sid"], 1, "0:11",
                i => Tune(i == 0 ? "Alpha" : "Bravo"));
            string db = Lengths(root), stil = Stil(root), cache = Path.Combine(root, "checkpoint.bin");
            File.WriteAllText(stil, "/MUSICIANS/T/A.sid\nCOMMENT: Apple\n/MUSICIANS/T/B.sid\nCOMMENT: Berry\n");
            byte[] alpha = File.ReadAllBytes(files[0]);
            File.Copy(files[1], files[0], overwrite: true);
            TuneIndex Load() => TuneIndex.Load(root, db, stil, null, default, cache);
            if (Load().Find("title:bravo stil:berry", 2).Total != 2)
                return false;
            DateTime past = new(2020, 5, 6, 0, 0, 0, DateTimeKind.Utc);
            File.SetLastWriteTimeUtc(cache, past);
            if (Load().Find("title:bravo stil:berry", 2).Total != 2 || File.GetLastWriteTimeUtc(cache) != past)
                return false;

            File.Delete(files[0]);
            TuneIndex offline = Load();
            if (offline.Find("title:bravo", 2).Total != 2 || offline.Find("stil:apple", 2).Total != 0
                || File.GetLastWriteTimeUtc(cache) != past)
                return false;
            File.WriteAllBytes(files[0], alpha);
            if (Load().Find("title:alpha stil:apple", 1).Total != 1 || File.GetLastWriteTimeUtc(cache) == past)
                return false;
            File.Delete(files[0]);
            return !Load().Find("title:alpha stil:apple", 1).Shown.Single().ReadFailed;
        }, "cached Bravo stays visible while offline and only restoring Alpha replaces the checkpoint");

        r.Check("two paths for identical contents retain their own comments and detect a replacement at either path", () =>
        {
            var (root, files) = Fixtures.ShortTuneCollection(fixture, "duplicates", ["A.sid", "B.sid"], 1, "0:11");
            string db = Lengths(root), stil = Stil(root), cache = Path.Combine(root, "index.bin");
            const string a = "/MUSICIANS/T/A.sid", b = "/MUSICIANS/T/B.sid";
            File.Copy(files[0], files[1], overwrite: true);
            string key = Convert.ToHexStringLower(MD5.HashData(File.ReadAllBytes(files[0])));
            File.WriteAllText(db, $"; {a}\n{key}=0:11\n; {b}\n{key}=0:22\n");
            File.WriteAllText(stil, $"{a}\nCOMMENT: Apple\n{b}\nCOMMENT: Berry\n");
            HvscTuneMetadata Active() => HvscTuneMetadata.Load(files[1], SidTuneInfo.Empty, root);
            TuneDetails Current() => FolderDetails.Read(files, root, default, files[1]).Single()[1];
            TuneIndex Scan() => TuneIndex.Load(root, db, stil, null, default, cache, rebuild: true);
            if (Active().Stil?.EntryLines.Last() != "COMMENT: Berry" || Active().GetCurrentSongLength(1) != TimeSpan.FromSeconds(22)
                || Current().Length != TimeSpan.FromSeconds(22) || !Current().HasStil
                || HvscDatabaseIndex.FindSongLengthLine(db, [key])?.HvscPath != a
                || Scan().Find("stil:berry", 2).Shown.Single().Path != b)
                return false;
            File.WriteAllBytes(files[1], Tune("Unknown"));
            TuneIndex replaced = Scan();
            return Active().Stil is null && Current() is { HasStil: false, Length: null }
                && replaced.Find("title:unknown", 2).Total == 1 && replaced.Find("stil:berry", 2).Total == 0
                && replaced.Find("stil:apple", 2).Shown.Single().Path == a;
        });

        r.Check("a foreign catalogue can identify a changed file absent from the local catalogue", () =>
        {
            var (root, files) = Fixtures.ShortTuneCollection(fixture, "displaced", ["A.sid"], 1, "0:11", _ => Tune("Alpha"));
            var (other, copies) = Fixtures.ShortTuneCollection(fixture, "actual", ["A.sid", "B.sid"], 1, "0:11",
                i => Tune(i == 0 ? "Alpha" : "Bravo"));
            string db = Lengths(root), stil = Stil(other), cache = Path.Combine(root, "index.bin");
            File.WriteAllText(stil, "/MUSICIANS/T/A.sid\nCOMMENT: Apple\n/MUSICIANS/T/B.sid\nCOMMENT: Berry\n");
            File.Copy(copies[1], files[0], overwrite: true);
            TuneIndex Load() => TuneIndex.Load(root, db, stil, null, default, cache);
            bool Correct(TuneIndex index) => index.Find("title:bravo stil:berry", 2).Total == 1
                && index.Find("stil:apple", 2).Total == 0;
            TuneIndex first = Load();
            if (!Correct(first) || !Correct(Load()) || HvscTuneMetadata.Load(files[0], SidTuneInfo.Empty, other).Stil?.EntryLines.Last() != "COMMENT: Berry"
                || !FolderDetails.Read(files, other, default).Single().Single().HasStil)
                return false;
            File.Delete(files[0]);
            return Correct(first.RetryStil(root, db, stil, default));
        }, "the actual digest remains available for a STIL-only refresh even when the file has been removed");

        r.Check("a v4 checkpoint without a catalogue fingerprint is verified once, retaining offline titles cautiously", () =>
        {
            var (root, files) = Fixtures.ShortTuneCollection(fixture, "v4", ["A.sid", "B.sid"], 1, "0:11",
                i => Tune(i == 0 ? "Alpha" : "Bravo"));
            string db = Lengths(root), cache = Path.Combine(root, "checkpoint.bin"), stil = Stil(root);
            File.WriteAllText(stil, "/MUSICIANS/T/A.sid\nCOMMENT: Apple\n/MUSICIANS/T/B.sid\nCOMMENT: Berry\n");
            TuneIndex Load() => TuneIndex.Load(root, db, stil, null, default, cache);
            _ = Load();
            RemoveCatalogueId(cache);
            File.Delete(files[0]);
            File.WriteAllBytes(files[1], Tune("Chico"));
            TuneIndex migrated = Load();
            if (!migrated.Find("title:alpha", 1).Shown.Single().ReadFailed || migrated.Find("stil:apple", 1).Total != 0
                || migrated.Find("title:chico", 1).Total != 1 || migrated.Find("stil:berry", 1).Total != 0)
                return false;
            DateTime past = new(2020, 5, 6, 0, 0, 0, DateTimeKind.Utc);
            File.SetLastWriteTimeUtc(cache, past);
            return Load().Find("title:chico", 1).Total == 1 && File.GetLastWriteTimeUtc(cache) == past;
        });

        r.Check("cancelling an old v4 verification leaves the previous complete checkpoint intact", () =>
        {
            string root = Directory.CreateDirectory(Path.Combine(fixture, "v4-cancel")).FullName;
            string db = Path.Combine(root, "Songlengths.md5"), cache = Path.Combine(root, "index.bin");
            string[] paths = [.. Enumerable.Range(0, 100).Select(i => $"/Row{i}.sid")];
            File.WriteAllLines(db, paths.Select(path => $"; {path}\na=0:11"));
            TuneIndex.Save(root, db, paths.ToDictionary(path => path, path => TuneIndex.ParseTune(path, Tune("Kept"))), cache);
            RemoveCatalogueId(cache);
            byte[] previous = File.ReadAllBytes(cache);
            using var cancel = new CancellationTokenSource();
            try
            {
                _ = TuneIndex.Load(root, db, null, _ => cancel.Cancel(), cancel.Token, cache);
                return false;
            }
            catch (OperationCanceledException)
            {
                return File.ReadAllBytes(cache).SequenceEqual(previous);
            }
        });

        r.Check("small foreign STIL selections use the same hashes as a complete folder without building all foreign paths", () =>
        {
            var (root, files) = Fixtures.ShortTuneCollection(fixture, "select", ["A.sid", "B.sid"], 1, "0:11",
                i => Tune(i == 0 ? "Alpha" : "Bravo"));
            var (other, _) = Fixtures.ShortTuneCollection(fixture, "select-other", ["A.sid", "Copy.sid"], 1, "0:22",
                i => Tune(i == 0 ? "Other" : "Bravo"));
            File.WriteAllText(Stil(other), "/MUSICIANS/T/A.sid\nCOMMENT: Other\n/MUSICIANS/T/Copy.sid\nCOMMENT: Bravo\n");
            foreach (int count in new[] { 1, 8, 32, 100, 128 })
            {
                string[] listing = [.. Enumerable.Range(0, count).Select(i => files[1 - i % 2])];
                var rows = FolderDetails.Read(listing, other, default, listing[0]).SelectMany(batch => batch).ToArray();
                if (rows.Length != count || rows.Where((row, i) => row.HasStil != (i % 2 == 0)
                    || row.Length != TimeSpan.FromSeconds(11)).Any()
                    || (count == 1 && HvscDatabaseIndex.PathListIsBuilt(Lengths(other))))
                    return false;
            }
            return true;
        });

        r.Check("an unlisted file does not allocate every path and duration of its neighbours", () =>
        {
            string db = Path.Combine(fixture, "unlisted.md5");
            const string missing = "/T/Loose.sid";
            using (var file = new StreamWriter(db, false, Encoding.Latin1))
            {
                for (int i = 0; i < 2048; i++)
                    file.WriteLine($"; /T/Row{i}.sid\n{i:x32}=0:11");
                file.WriteLine("; /T/Ää.sid\n00000000000000000000000000000999=0:11");
            }
            if (!HvscDatabaseIndex.DeclaresPath(db, "/t/äÄ.SID") || HvscDatabaseIndex.DeclaresPath(db, missing))
                return false;
            long before = GC.GetAllocatedBytesForCurrentThread();
            bool found = HvscDatabaseIndex.DeclaresPath(db, missing);
            long allocated = GC.GetAllocatedBytesForCurrentThread() - before;
            Console.WriteLine($"          checking for an unknown file among 2049 neighbours allocated {allocated:N0} bytes");
            return !found && allocated < 64 * 1024;
        });

        r.Check("a displaced file takes its own duration and STIL text, including after reopening the index", () =>
        {
            var (root, files) = Fixtures.ShortTuneCollection(fixture, "swap-text", ["A.sid", "B.sid"], 1, "0:11",
                i => Tune(i == 0 ? "Alpha" : "Bravo"));
            string db = Lengths(root), stil = Stil(root), cache = Path.Combine(root, "index.bin");
            string[] lines = File.ReadAllLines(db);
            lines[^1] = lines[^1].Replace("0:11", "0:22", StringComparison.Ordinal);
            File.WriteAllLines(db, lines);
            File.WriteAllText(stil, "/MUSICIANS/T/A.sid\nCOMMENT: Apple\n/MUSICIANS/T/B.sid\nCOMMENT: Berry\n");
            byte[] alpha = File.ReadAllBytes(files[0]);
            File.Copy(files[1], files[0], overwrite: true);
            File.WriteAllBytes(files[1], alpha);
            HvscTuneMetadata Active() => HvscTuneMetadata.Load(files[0], SidTuneInfo.Empty, root);
            TuneDetails CurrentRow() => FolderDetails.Read(files, root, default, files[0]).Single()[0];
            bool Search()
            {
                TuneIndex index = TuneIndex.Load(root, db, stil, null, default, cache);
                return index.Find("title:bravo stil:berry", 2).Shown.Single().Path == "/MUSICIANS/T/A.sid"
                    && index.Find("title:alpha stil:apple", 2).Shown.Single().Path == "/MUSICIANS/T/B.sid"
                    && index.Find("title:bravo stil:apple", 2).Total == 0;
            }
            if (Active().Stil?.EntryLines.Last() != "COMMENT: Berry" || CurrentRow().Length != TimeSpan.FromSeconds(22)
                || !Search() || !Search())
                return false;
            File.WriteAllBytes(files[0], Tune("Chico"));
            var unknown = Active();
            if (unknown.Stil is not null || unknown.SongLengths is not null || CurrentRow() is not { Length: null, HasStil: false }
                || TuneIndex.Load(root, db, stil, null, default, cache).Find("title:chico stil:apple", 2).Total != 0)
                return false;

            // STIL alone remains useful where no catalogue can disprove a path.
            File.Delete(db);
            return Active().Stil?.EntryLines.Last() == "COMMENT: Apple" && CurrentRow().HasStil;
        });

        r.Check("a loose current file gets duration and STIL in a large folder", () =>
        {
            var (root, files) = Fixtures.ShortTuneCollection(fixture, "external", ["A.sid"], 1, "0:11");
            File.WriteAllText(Stil(root), "/MUSICIANS/T/A.sid\nCOMMENT: Apple\n");
            string loose = Path.Combine(Directory.CreateDirectory(Path.Combine(fixture, "outside")).FullName, "copy.sid");
            File.Copy(files[0], loose);
            string[] listing = [.. Enumerable.Repeat(files[0], 100), loose];
            TuneDetails row = FolderDetails.Read(listing, root, default, loose).Last().Single();
            TuneDetails other = FolderDetails.Read([loose], root, default, files[0]).Single().Single();
            TuneDetails active = FolderDetails.Read([loose], root, default, loose).Single().Single();
            return row.HasStil && row.Length == TimeSpan.FromSeconds(11)
                && other is { HasStil: false, Length: null }
                && active.HasStil && active.Length == row.Length;
        });

        r.Check("warm cache shares repeated routine ids, short UTF-8 credits and long fields", () =>
        {
            var (root, files) = Fixtures.ShortTuneCollection(fixture, "routine-pool", ["A.sid", "B.sid"], 1, "0:11");
            string cache = Path.Combine(root, "index.bin"), db = Lengths(root);
            string longText = new('Ö', 200);
            var known = files.Select(file =>
            {
                var tune = TuneIndex.ParseTune("/MUSICIANS/T/" + Path.GetFileName(file), File.ReadAllBytes(file));
                return tune with { Author = "Jörg", Released = longText, Facts = tune.Facts! with { Routine = "Test_1" } };
            }).ToDictionary(t => t.Path);
            TuneIndex.Save(root, db, known, cache);
            var rows = TuneIndex.Load(root, db, null, null, default, cache).Find("", 2).Shown;
            return rows.Count == 2 && rows[0].Author == "Jörg" && rows[0].Released == longText
                && rows[0].Facts?.Routine == "Test_1" && ReferenceEquals(rows[0].Facts?.Routine, rows[1].Facts?.Routine)
                && ReferenceEquals(rows[0].Author, rows[1].Author) && ReferenceEquals(rows[0].Released, rows[1].Released);
        });

        r.Check("a large listing pairs a second STIL catalogue by hash before falling back to individual file reads", () =>
        {
            var (root, files) = Fixtures.ShortTuneCollection(fixture, "bulk-stil", ["A.sid", "B.sid"], 1, "0:11",
                i => Tune(i == 0 ? "Alpha" : "Bravo"));
            var (other, _) = Fixtures.ShortTuneCollection(fixture, "bulk-other", ["A.sid", "Copy.sid"], 1, "0:22",
                i => Tune(i == 0 ? "Other" : "Bravo"));
            File.WriteAllText(Stil(other), "/MUSICIANS/T/A.sid\nCOMMENT: Other\n/MUSICIANS/T/Copy.sid\nCOMMENT: Bravo\n");
            string[] listing = [.. Enumerable.Range(0, 128).Select(i => files[i % 2])];
            var rows = FolderDetails.Read(listing, other, default).SelectMany(batch => batch).ToArray();
            if (rows.Length != listing.Length || rows.Where((row, i) => row.HasStil != (i % 2 == 1)
                || row.Length != TimeSpan.FromSeconds(11)).Any())
                return false;
            File.Delete(Lengths(root));
            File.WriteAllText(Stil(root), "/MUSICIANS/T/A.sid\nCOMMENT: Local\n");
            return FolderDetails.Read(listing, other, default).SelectMany(batch => batch)
                .Select((row, i) => i % 2 == 0 ? row.HasStil && row.Length is null
                    : !row.HasStil && row.Length == TimeSpan.FromSeconds(22)).All(ok => ok);
        });

        r.Check("a new STIL key is visible before a stale old key is queried", () =>
        {
            var (root, files) = Fixtures.ShortTuneCollection(fixture, "stil-replaced", ["A.sid", "B.sid"], 1, "0:11");
            string stil = Stil(root);
            const string a = "/MUSICIANS/T/A.sid", b = "/MUSICIANS/T/B.sid";
            File.WriteAllText(stil, $"{a}\nCOMMENT: First\n");
            DateTime stamp = File.GetLastWriteTimeUtc(stil);
            if (!HvscDatabaseIndex.HasStilEntry(stil, a))
                return false;
            File.WriteAllText(stil, $"{b}\nCOMMENT: After\n");
            File.SetLastWriteTimeUtc(stil, stamp);
            if (HvscDatabaseIndex.FindStilEntry(stil, b).LastOrDefault() != "COMMENT: After")
                return false;
            File.WriteAllText(stil, $"{a}\nCOMMENT: First\n");
            File.SetLastWriteTimeUtc(stil, stamp);
            var rows = FolderDetails.Read(files, root, default).Single();
            return rows[0].HasStil && !rows[1].HasStil && !HvscDatabaseIndex.HasStilEntry(stil, b);
        }, "same length and timestamp, tested through the player and through folder indicators");

        r.Check("an extra comment preserves a path until the next data line or section", () =>
        {
            var (root, files) = Fixtures.ShortTuneCollection(fixture, "comments", ["A.sid", "B.sid"], 1, "0:11");
            string db = Lengths(root);
            string hashA = Convert.ToHexStringLower(MD5.HashData(File.ReadAllBytes(files[0])));
            string hashB = Convert.ToHexStringLower(MD5.HashData(File.ReadAllBytes(files[1])));
            const string a = "/MUSICIANS/T/A.sid", b = "/MUSICIANS/T/B.sid";
            File.WriteAllText(db, $"; {a}\n; updated\n\n ; another note\n{hashA}=0:11\n; {b}\n[Section]\n{hashB}=0:22\n");
            return HvscDatabaseIndex.FindSongLengthLine(db, [hashA])?.HvscPath == a
                && HvscDatabaseIndex.FindSongLengthLine(db, [hashB]) is { HvscPath: null }
                && HvscDatabaseIndex.SongLengthsIn(db, "/MUSICIANS/T/").Single().Path == a
                && HvscDatabaseIndex.SongLengthsIn(File.ReadAllBytes(db)).Single().Path == a;
        });

        r.Check("folders recover length and STIL for renamed copies, and the active file's length after a swap", () =>
        {
            var (root, files) = Fixtures.ShortTuneCollection(fixture, "names", ["A.sid", "B.sid"], 1, "0:11");
            string db = Lengths(root), renamed = Path.Combine(Path.GetDirectoryName(files[0])!, "Copy.sid");
            string[] lines = File.ReadAllLines(db);
            lines[^1] = lines[^1].Replace("0:11", "0:22", StringComparison.Ordinal);
            File.WriteAllLines(db, lines);
            File.WriteAllText(Stil(root), "/MUSICIANS/T/A.sid\nCOMMENT: Copied\n");
            File.Copy(files[0], renamed);
            File.Copy(files[1], files[0], overwrite: true);
            var rows = FolderDetails.Read([renamed, files[0]], root, default, files[0]).Single();
            return rows[0].HasStil && rows[0].Length == TimeSpan.FromSeconds(11)
                && rows[1].Length == TimeSpan.FromSeconds(22);
        });

        r.Check("the index reuses paths, authors and credits without merging distinct spellings", () =>
        {
            var (root, _) = Fixtures.ShortTuneCollection(fixture, "shared-text", ["A.sid", "B.sid", "C.sid"], 1, "0:11", i =>
            {
                byte[] data = Tune("Sample");
                Encoding.Latin1.GetBytes(i == 2 ? "MÜLLER" : "Müller").CopyTo(data, 0x36);
                Encoding.Latin1.GetBytes("1985 Test").CopyTo(data, 0x56);
                return data;
            });
            string db = Lengths(root), cache = Path.Combine(root, "shared.bin");
            var paths = HvscDatabaseIndex.GetPathList(db);
            TuneIndex Load() => TuneIndex.Load(root, db, null, null, default, cache);
            bool Shared(TuneIndex index)
            {
                var rows = index.Find("", 3).Shown;
                return rows.Count == 3 && rows.Select((row, i) => ReferenceEquals(row.Path, paths[i])).All(shared => shared)
                    && ReferenceEquals(rows[0].Author, rows[1].Author) && rows[2].Author == "MÜLLER"
                    && ReferenceEquals(rows[0].Released, rows[2].Released) && rows[0].Author == "Müller"
                    && Enumerable.Range(0, 8).AsParallel().All(_ => index.Find("author:muller year:1985", 3).Total == 3);
            }
            TuneIndex cold = Load();
            if (!Shared(cold) || !Shared(Load()))
                return false;
            TuneIndex.Save(root, db, cold.Find("", 1).Shown.ToDictionary(t => t.Path), cache);
            MarkLegacy(cache);
            return Shared(Load()) && Shared(Load());
        }, "cold build, warm read, partial legacy checkpoint, accents and concurrent searches");

        r.Check("warm paths compare the complete UTF-8 bytes including multi-byte lengths and long names", () =>
        {
            string root = Directory.CreateDirectory(Path.Combine(fixture, "cache-paths")).FullName;
            string db = Path.Combine(root, "Songlengths.md5"), cache = Path.Combine(root, "index.bin");
            string[] names = ["/Á.sid", "/" + new string('Ä', 70) + ".sid", "/" + new string('Ü', 300) + ".sid"];
            File.WriteAllLines(db, names.Select(path => $"; {path}\na=0:11"), Encoding.Latin1);
            var known = names.ToDictionary(path => path, path => TuneIndex.ParseTune(path, Tune("Kept")));
            TuneIndex.Save(root, db, known, cache);
            var paths = HvscDatabaseIndex.GetPathList(db);
            var rows = TuneIndex.Load(root, db, null, null, default, cache).Find("", names.Length).Shown;
            return rows.Count == names.Length && rows.Select((row, i) => row.Title == "Kept"
                && row.Path == names[i] && ReferenceEquals(row.Path, paths[i])).All(valid => valid);
        }, "no SID files exist, so a failed path comparison would lose the cached titles");

        r.Check("a shuffled catalogue cannot return a neighbour's lengths or STIL under an old offset", () =>
        {
            var (root, files) = Fixtures.ShortTuneCollection(fixture, "reshuffled", ["A.sid", "B.sid"], 1, "0:11");
            string db = Lengths(root), stil = Stil(root);
            string hashA = Convert.ToHexStringLower(MD5.HashData(File.ReadAllBytes(files[0])));
            string hashB = Convert.ToHexStringLower(MD5.HashData(File.ReadAllBytes(files[1])));
            const string a = "/MUSICIANS/T/A.sid", b = "/MUSICIANS/T/B.sid";
            string rowA = $"; {a}\r\n\r\n{hashA}=0:11\n", rowB = $"; {b}\r\n\r\n{hashB}=0:22\n";
            const string textA = a + "\nCOMMENT: A\n", textB = b + "\nCOMMENT: B\n";
            bool CorrectLength() => HvscDatabaseIndex.FindSongLengthLine(db, [hashB, hashA]) is { } hit
                && hit.Line == hashA + "=0:11" && hit.HvscPath == a;
            bool CorrectStil() => HvscDatabaseIndex.FindStilEntry(stil, a).SequenceEqual([a, "COMMENT: A"]);
            File.WriteAllText(db, rowA + rowB);
            File.WriteAllText(stil, textA + textB);
            DateTime oldDb = File.GetLastWriteTimeUtc(db), oldStil = File.GetLastWriteTimeUtc(stil);
            if (!CorrectLength() || !CorrectStil())
                return false;
            File.WriteAllText(db, rowB + rowA);
            File.SetLastWriteTimeUtc(db, oldDb);
            if (HvscDatabaseIndex.FindSongLengthLine(db, [hashA]) is not { } found
                || found.Line != hashA + "=0:11" || found.HvscPath != a || !CorrectStil())
                return false;
            File.WriteAllText(stil, textB + textA);
            File.SetLastWriteTimeUtc(stil, oldStil);
            if (!CorrectStil())
                return false;

            // Replace the file while enumerating keys. Results use one file version.
            _ = HvscDatabaseIndex.FindSongLengthLine(db, [hashA]);
            IEnumerable<string> Keys()
            {
                File.WriteAllText(db, rowA + rowB + "; replaced\n");
                yield return hashA;
            }
            return HvscDatabaseIndex.FindSongLengthLine(db, Keys())?.HvscPath == a && CorrectLength();
        }, "same length and timestamp, non-adjacent comment, two wanted hashes and a replacement during lookup");

        r.Check("a stale offset is discarded if the key no longer exists", () =>
        {
            var (root, files) = Fixtures.ShortTuneCollection(fixture, "vanished", ["A.sid"], 1, "0:11");
            string db = Lengths(root), stil = Stil(root);
            string hash = Convert.ToHexStringLower(MD5.HashData(File.ReadAllBytes(files[0])));
            const string path = "/MUSICIANS/T/A.sid";
            File.WriteAllText(stil, path + "\nCOMMENT: A\n");
            if (HvscDatabaseIndex.FindSongLengthLine(db, [hash]) is null)
                return false;
            DateTime stamp = File.GetLastWriteTimeUtc(db);
            File.WriteAllText(db, File.ReadAllText(db).Replace(hash, new string('b', 32), StringComparison.Ordinal));
            File.SetLastWriteTimeUtc(db, stamp);
            if (HvscDatabaseIndex.FindSongLengthLine(db, [hash]) is not null || !HvscDatabaseIndex.HasStilEntry(stil, path))
                return false;
            stamp = File.GetLastWriteTimeUtc(stil);
            File.WriteAllText(stil, "/MUSICIANS/T/B.sid\nCOMMENT: B\n");
            File.SetLastWriteTimeUtc(stil, stamp);
            return HvscDatabaseIndex.FindStilEntry(stil, path).Count == 0;
        });

        r.Check("tabs separate durations and zero or malformed entries keep an unknown slot", () =>
        {
            var (root, files) = Fixtures.ShortTuneCollection(fixture, "tabs", ["Slots.sid"], 4, "0:11");
            string db = Lengths(root);
            File.WriteAllText(db, File.ReadAllText(db).Replace("0:11 0:11 0:11 0:11", "0:00\t\t0:02\tbad 0:00.001", StringComparison.Ordinal));
            var meta = HvscTuneMetadata.Load(files[0], SidTuneInfo.Empty, root);
            return meta.SongLengths?.Lengths.SequenceEqual([null, TimeSpan.FromSeconds(2), null, TimeSpan.FromMilliseconds(1)]) == true
                && meta.GetLengthSummary(1).Contains("no entry", StringComparison.Ordinal)
                && FolderDetails.Read(files, root, default).Single().Single().Length is null
                && SongLengthDatabase.ValidLengths("0:11\t0:22") && !SongLengthDatabase.ValidLengths("0:11\t0:00");
        });

        r.Check("unsupported PSID and RSID versions stay retryable in the index", () =>
        {
            var (root, files) = Fixtures.ShortTuneCollection(fixture, "versions",
                ["Zero.sid", "Six.sid", "Max.sid", "Rsid.sid"], 1, "0:11", i =>
                {
                    byte[] file = Tune("Obsolete");
                    file[5] = i switch { 0 => 0, 1 => 6, 2 => 255, _ => 1 };
                    if (i == 3)
                        file[0] = (byte)'R';
                    return file;
                });
            string cache = Path.Combine(root, "index.bin");
            TuneIndex Load() => TuneIndex.Load(root, Lengths(root), null, null, default, cache);
            if (files.Any(f => SidHeader.Read(f) is not null)
                || FolderDetails.Read(files, root, default).Single().Any(t => t.Songs != 0 || t.Title.Length != 0)
                || Load().Find("", 4).Shown.Any(t => !t.ReadFailed || t.Facts is not null || t.Title.Length != 0))
                return false;
            foreach (string file in files)
                File.WriteAllBytes(file, Tune("Repaired"));
            return Load().Find("title:repaired load:$1000", 4).Total == files.Length
                && SidHeader.Parse(Fixtures.Psid(1, 1, 0x1000, version: 1)[..0x76]) is { Version: 1 }
                && SidHeader.Parse(Fixtures.Psid(1, 1, 0, magic: "RSID", version: 5)) is { Version: 5 };
        });

        r.Check("UTF-8 and Latin-1 headers share the player's decoding, including after a v3 index migration", () =>
        {
            var (root, files) = Fixtures.ShortTuneCollection(fixture, "encoding",
                ["Utf.sid", "Latin.sid", "Invalid.sid", "Cached.sid"], 1, "0:11", i =>
                {
                    byte[] tune = Fixtures.SilentPsid(1);
                    Encoding encoding = i == 0 ? Encoding.UTF8 : Encoding.Latin1;
                    encoding.GetBytes("Überraschung").CopyTo(tune, 0x16);
                    encoding.GetBytes("Müller").CopyTo(tune, 0x36);
                    return tune;
                });
            string cache = Path.Combine(root, "index.bin"), db = Lengths(root);
            TuneIndex Load() => TuneIndex.Load(root, db, null, null, default, cache);
            const string query = "title:Überraschung author:Müller";
            if (Load().Find(query, 4).Total != 4 ||
                FolderDetails.Read(files, root, default).Single().Any(t => t.Title != "Überraschung" || t.Author != "Müller"))
                return false;
            var known = Load().Find("", 4).Shown;
            known[0] = known[0] with { Title = "Ã.berraschung", Author = "MÃ¼ller" };
            known[2] = known[2] with { Title = "Stale", Author = "", Facts = known[2].Facts! with { Version = 6 } };
            known[3] = known[3] with { Title = "Kept", Author = "" };
            TuneIndex.Save(root, db, known.ToDictionary(t => t.Path), cache);
            MarkLegacy(cache);
            File.Delete(files[3]);
            TuneIndex migrated = Load();
            if (migrated.Find(query, 4).Total != 3 || migrated.Find("title:kept", 4).Shown.Single().ReadFailed)
                return false;
            File.Delete(files[0]);
            var reopened = Load().Find(query, 4);
            return reopened.Total == 3 && reopened.Shown.All(t => !t.ReadFailed && t.Facts?.Version == 2);
        }, "retry only suspect entries, recover repaired versions and keep the migrated non-ASCII text on the next open");

        r.Check("an all-ASCII v3 index upgrades once without reading the SIDs again", () =>
        {
            var (root, files) = Fixtures.ShortTuneCollection(fixture, "legacy-ascii", ["Alpha.sid"], 1, "0:11", _ => Tune("Alpha"));
            string cache = Path.Combine(root, "index.bin");
            TuneIndex Load() => TuneIndex.Load(root, Lengths(root), null, null, default, cache);
            _ = Load();
            MarkLegacy(cache);
            File.Delete(files[0]);
            var hit = Load().Find("title:alpha", 1).Shown.Single();
            using var reader = new BinaryReader(File.OpenRead(cache));
            return !hit.ReadFailed && reader.ReadString().StartsWith("4|", StringComparison.Ordinal);
        });

        r.Check("v3 migration recognizes UTF-8 even after display sanitization and trimming", () =>
        {
            // An ordinary accented Latin-1 character before a letter is not a
            // UTF-8 sequence. Reloads stay limited to plausible candidates.
            if (TuneIndex.MayContainUtf8("Müller") || TuneIndex.MayContainUtf8("L'été chaud"))
                return false;
            foreach (string original in new[] { "Über", "à", "Å", "€", "🎵", "x\u0308" })
            {
                string decoded = Encoding.Latin1.GetString(Encoding.UTF8.GetBytes(original));
                string displayed = SidMe.Text.SidCharset.ForDisplay(decoded).Trim();
                if (!TuneIndex.MayContainUtf8(displayed))
                    return false;
            }
            return true;
        });

        r.Check("a failed length or STIL read is reported and the same search can retry", () =>
        {
            var (root, files) = Fixtures.ShortTuneCollection(fixture, "locked", ["Name.sid"], 1, "0:11", _ => Tune("Alpha"));
            string db = Lengths(root), stil = Stil(root);
            using var search = new HvscSearch(root, db, stil);
            // An unavailable file on all platforms, including privileged Unix test runners.
            File.Move(db, db + ".offline");
            search.Prepare().GetAwaiter().GetResult();
            var unavailable = search.Find("Alpha", 2);
            if (unavailable.Refresh || unavailable.Total != 0 || search.Count != 0 || !unavailable.Note.Contains("Songlengths.md5", StringComparison.Ordinal))
                return false;
            File.Move(db + ".offline", db);
            search.Prepare().GetAwaiter().GetResult();
            var partial = search.Find("Alpha", 2);
            if (partial.Refresh || partial.Total != 1 || search.Count != 1 || !partial.Note.Contains("STIL.txt", StringComparison.Ordinal))
                return false;

            File.Delete(files[0]);
            File.WriteAllText(stil, "/MUSICIANS/T/Name.sid\nCOMMENT: Found\n");
            Task[] retries = [.. Enumerable.Range(0, 8).AsParallel().Select(_ => search.Prepare())];
            Task.WaitAll(retries);
            var full = search.Find("title:alpha stil:found", 2);
            return retries.All(t => ReferenceEquals(t, retries[0])) && full is { Total: 1, Refresh: false, Note.Length: 0 }
                && !full.Shown.Single().ReadFailed;
        }, "one shared retry uses the previous header even after the tune is removed");

        r.Check("the fast key builder preserves words, boundaries, accents and punctuation", () =>
        {
            string[] samples = ["", " ", "A'B", "'-c", "a.b_2", "''", "Björk", "A\u0308", "Müller", "ß", "#A\r\nZ",
                new('X', 249), new('Y', 250), new('Z', 251), new('T', 10_000)];
            return samples.AsParallel().All(first => samples.All(second =>
                TuneIndex.FieldKey(first, second) == TuneIndex.Key($"{first} {second}")));
        });

        r.Check("short ASCII fields allocate just the normalized search keys", () =>
        {
            static long Allocated(bool fast)
            {
                long before = GC.GetAllocatedBytesForCurrentThread();
                for (int i = 0; i < 2048; i++)
                {
                    string key = fast ? TuneIndex.FieldKey("Title's", "A_File") : TuneIndex.Key("Title's A_File");
                    if (key != " titles a file ")
                        return -1;
                }
                return GC.GetAllocatedBytesForCurrentThread() - before;
            }
            _ = Allocated(true);
            _ = Allocated(false);
            long fast = Allocated(true), previous = Allocated(false);
            Console.WriteLine($"          2048 ASCII fields: {fast:N0} bytes, general normalization: {previous:N0}");
            return fast > 0 && fast * 2 < previous;
        }, "less than half the allocations even before counting the former title/filename concatenation");
    }
}
