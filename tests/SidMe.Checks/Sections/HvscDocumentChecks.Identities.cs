using SidMe.Checks.Harness;
using SidMe.Hvsc;
using SidMe.Model;

namespace SidMe.Checks.Sections;

internal static partial class HvscDocumentChecks
{
    private static void RunIdentities(CheckRunner r, string fixture)
    {
        r.Check("a case-folded STIL header must agree with the source catalogue in both listing sizes and the search", () =>
        {
            var (root, files) = Fixtures.ShortTuneCollection(fixture, "case-join", ["ABC.sid", "Other.sid"], 1, "0:11");
            var (other, _) = Fixtures.ShortTuneCollection(fixture, "case-join-source", ["X.sid"], 1, "0:22");
            string db = Lengths(root), cache = Path.Combine(root, "match.bin");
            foreach (bool foreign in new[] { true, false })
            {
                string source = foreign ? other : root;
                string upper = foreign ? "XYZ" : "ABC", lower = foreign ? "xyz" : "abc", mixed = foreign ? "Xyz" : "Abc";
                string alpha = Row(files[0], upper), bravo = Row(files[1], lower, 22);
                foreach (var (rows, comments, expected) in new (string, string, string?)[]
                {
                    (alpha + bravo, Comment(lower, "Berry"), null),
                    (bravo + alpha, Comment(mixed, "Plum"), null),
                    (alpha + bravo, Comment(upper, "Apple") + Comment(lower, "Berry"), "Apple"),
                    (alpha + Row(files[0], lower), Comment(mixed, "Plum"), "Plum"),
                    (alpha, Comment(lower, "Berry"), "Berry")
                })
                {
                    File.WriteAllText(Lengths(source), rows);
                    File.WriteAllText(Stil(source), comments);
                    HvscDatabaseIndex.Invalidate();
                    var player = HvscTuneMetadata.Load(files[0], SidTuneInfo.Empty, source);
                    if (player.Stil?.EntryLines.LastOrDefault() != (expected is null ? null : "COMMENT: " + expected)
                        || player.GetCurrentSongLength(1) != TimeSpan.FromSeconds(11))
                        return false;
                    foreach (int count in new[] { 8, 9 })
                    {
                        string[] list = [.. Enumerable.Repeat(files[0], count)];
                        if (FolderDetails.Read(list, source, default, files[0]).Single()
                            .Any(row => row.HasStil != (expected is not null) || row.Length != TimeSpan.FromSeconds(11)))
                            return false;
                    }
                    foreach (bool scan in new[] { true, false })
                    {
                        var index = TuneIndex.Load(root, db, Stil(source), null, default, cache, scan);
                        if (index.StilError is not null || !index.Find("", 4).Shown.Any(t => t.Path == Name("ABC") && !t.ReadFailed))
                            return false;
                        foreach (string word in new[] { "Apple", "Berry", "Plum" })
                            if (index.Find("stil:" + word, 4).Shown.Any(t => t.Path == Name("ABC")) != (word == expected))
                                return false;
                    }
                }
            }
            return true;
        });

        r.Check("when both documents are foreign, identical copies use the first named identity even with the same path", () =>
        {
            var (root, files) = Fixtures.ShortTuneCollection(fixture, Path.Combine("foreign-both", "C64Music"),
                ["First.sid", "Second.sid"], 1, "0:11");
            var (other, _) = Fixtures.ShortTuneCollection(fixture, "foreign-both-source", ["X.sid"], 1, "0:22");
            File.Delete(Lengths(root));
            File.Copy(files[0], files[1], overwrite: true);
            File.WriteAllText(Lengths(other), Row(files[0], "First", 22) + Row(files[1], "Second", 33));
            string cache = Path.Combine(root, "match.bin");
            foreach (bool first in new[] { true, false })
            {
                File.WriteAllText(Stil(other), (first ? Comment("First", "Apple") : "") + Comment("Second", "Berry"));
                HvscDatabaseIndex.Invalidate();
                var player = HvscTuneMetadata.Load(files[1], SidTuneInfo.Empty, other);
                if (player.Stil?.EntryLines.LastOrDefault() != (first ? "COMMENT: Apple" : null)
                    || player.GetCurrentSongLength(1) != TimeSpan.FromSeconds(22))
                    return false;
                foreach (int count in new[] { 8, 9 })
                    if (FolderDetails.Read([.. Enumerable.Repeat(files[1], count)], other, default, files[1]).Single()
                        .Any(row => row.HasStil != first || row.Length != TimeSpan.FromSeconds(22)))
                        return false;
                foreach (bool scan in new[] { true, false })
                {
                    var index = TuneIndex.Load(root, Lengths(other), Stil(other), null, default, cache, scan);
                    if (index.StilError is not null || index.Find("stil:apple", 2).Total != (first ? 2 : 0)
                        || index.Find("stil:berry", 2).Total != 0)
                        return false;
                }
            }
            return true;
        });

        r.Check("a malformed duration key cannot override a valid declaration or give a passive row an unverified length", () =>
        {
            var (root, files) = Fixtures.ShortTuneCollection(fixture, "invalid-alias", ["A.sid", "B.sid"], 1, "0:11");
            File.WriteAllText(Stil(root), Comment("A", "Apple"));
            foreach (var (extra, seconds, shown) in new (string, int?, bool)[]
            {
                ("", null, true), (Row(files[1], "a"), null, false), (Row(files[1], "A"), null, false),
                (Row(files[0], "a", 22), 22, true), (Row(files[0], "A", 33), 33, true)
            })
            {
                File.WriteAllText(Lengths(root), $"; {Name("A")}\nbad=0:44\n" + extra);
                HvscDatabaseIndex.Invalidate();
                TimeSpan? expected = seconds is int n ? TimeSpan.FromSeconds(n) : null;
                var player = HvscTuneMetadata.Load(files[0], SidTuneInfo.Empty, root);
                if (player.GetCurrentSongLength(1) != expected || (player.Stil is not null) != shown)
                    return false;
                foreach (string active in files)
                {
                    var row = FolderDetails.Read(files, root, default, active).Single()[0];
                    if (row.Length != expected || row.HasStil != shown)
                        return false;
                }
            }
            return true;
        });

        r.Check("exact path duplicates count once before and after indexing and consume only one retry slot", () =>
        {
            foreach (int count in new[] { 1, 2, 32, 33 })
            {
                var (root, files) = Fixtures.ShortTuneCollection(fixture, "repeated-missing-" + count, ["A.sid"], 1, "0:11");
                string row = Row(files[0], "A"), offline = files[0] + ".offline";
                File.WriteAllText(Lengths(root), string.Concat(Enumerable.Repeat(row, count)));
                File.WriteAllText(Stil(root), Comment("A", "Apple"));
                File.Move(files[0], offline);
                using var search = new HvscSearch(root, Lengths(root), Stil(root), rebuild: true);
                if (search.Count != 1 || search.Find("", 40).Total != 1)
                    return false;
                search.Prepare().GetAwaiter().GetResult();
                var missing = search.Find("", 40);
                if (search.Count != 1 || missing.Total != 1 || !missing.Shown.Single().ReadFailed
                    || !missing.Note.Contains("unavailable SID files: 1,", StringComparison.Ordinal))
                    return false;
                File.Move(offline, files[0]);
                search.Prepare().GetAwaiter().GetResult();
                if (search.Find("stil:apple", 40) is not { Total: 1, Note.Length: 0 })
                    return false;
            }
            return true;
        });

        r.Check("case-only STIL differences reuse the folder's declarations across pages", () =>
        {
            string[] names = [.. Enumerable.Range(0, 200).Select(i => "Case" + i)];
            var (root, files) = Fixtures.ShortTuneCollection(fixture, "folded-folder",
                [.. names.Select(n => n + ".sid")], 1, "0:11");
            long Cost(bool folded)
            {
                File.WriteAllText(Stil(root), string.Concat(names.Select(n => Comment(folded ? n.ToLowerInvariant() : n, "Apple"))));
                HvscDatabaseIndex.Invalidate();
                long best = long.MaxValue;
                // Include every reading worker, skipping the initial setup.
                for (int pass = 0; pass <= 4; pass++)
                {
                    long before = GC.GetTotalAllocatedBytes(precise: true);
                    int valid = FolderDetails.Read(files, root, default, wholeFolder: true).SelectMany(rows => rows)
                        .Count(row => row.HasStil && row.Length == TimeSpan.FromSeconds(11));
                    if (valid != names.Length || HvscDatabaseIndex.PathListIsBuilt(Lengths(root)))
                        return -1;
                    if (pass > 0)
                        best = Math.Min(best, GC.GetTotalAllocatedBytes(precise: true) - before);
                }
                return best;
            }
            long exact = Cost(false), aliases = Cost(true);
            Console.WriteLine($"          folder listing, exact {exact:N0} bytes, changed case {aliases:N0} bytes");
            return exact > 0 && aliases > 0 && aliases < exact + 96 * 1024;
        }, "200 aliases allocate less than 96 KiB extra across all workers, with all durations and comments intact");
    }
}
