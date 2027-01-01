using SidMe.Checks.Harness;
using SidMe.Hvsc;
using SidMe.Model;

namespace SidMe.Checks.Sections;

internal static partial class HvscDocumentChecks
{
    private static void RunListings(CheckRunner r, string fixture)
    {
        r.Check("outside a collection only the active copy needs a lookup, even above eight files", () =>
        {
            var (root, files) = Fixtures.ShortTuneCollection(fixture, "loose-documents", ["A.sid"], 1, "0:11");
            File.WriteAllText(Stil(root), Comment("A", "Apple"));
            string folder = Directory.CreateDirectory(Path.Combine(fixture, "loose-files")).FullName;
            string[] copies = [.. Enumerable.Range(0, 100).Select(i => Path.Combine(folder, $"Copy{i}.sid"))];
            foreach (string file in copies)
                File.Copy(files[0], file);
            foreach (int count in new[] { 8, 9, 100 })
            foreach (bool active in new[] { false, true })
            {
                HvscDatabaseIndex.Invalidate();
                var rows = FolderDetails.Read(copies[..count], root, default, active ? copies[count - 1] : null).Single();
                if (HvscDatabaseIndex.PathListIsBuilt(Lengths(root))
                    || rows.Take(count - 1).Any(t => t.HasStil || t.Length is not null)
                    || rows[^1].HasStil != active || rows[^1].Length != (active ? TimeSpan.FromSeconds(11) : (TimeSpan?)null))
                    return false;
            }
            return true;
        });

        r.Check("conflicting repeats disallow an indirect STIL header in both row orders and both listing sizes", () =>
        {
            var (root, files) = Fixtures.ShortTuneCollection(fixture, Path.Combine("repeated-keys", "C64Music"),
                ["ABC.sid", "Other.sid"], 1, "0:11");
            var (other, _) = Fixtures.ShortTuneCollection(fixture, "repeated-keys-source", ["X.sid"], 1, "0:22");
            string good = Row(files[0], "ABC"), wrong = Row(files[1], "ABC", 22);
            string cache = Path.Combine(root, "match.bin");
            foreach (string source in new[] { root, other })
            {
                if (source != root)
                {
                    File.Delete(Lengths(root));
                    File.Delete(Stil(root));
                }
                foreach (string declarations in new[] { good + wrong, wrong + good })
                foreach (bool exact in new[] { false, true })
                {
                    File.WriteAllText(Lengths(source), declarations);
                    File.WriteAllText(Stil(source), Comment(exact ? "ABC" : "Abc", "Apple"));
                    HvscDatabaseIndex.Invalidate();
                    var player = HvscTuneMetadata.Load(files[0], SidTuneInfo.Empty, source);
                    if ((player.Stil is not null) != exact || player.GetCurrentSongLength(1) != TimeSpan.FromSeconds(11))
                        return false;
                    foreach (int count in new[] { 8, 9 })
                        if (FolderDetails.Read([.. Enumerable.Repeat(files[0], count)], source, default, files[0]).Single()
                            .Any(row => row.HasStil != exact || row.Length != TimeSpan.FromSeconds(11)))
                            return false;
                    foreach (bool scan in new[] { true, false })
                    {
                        var index = TuneIndex.Load(root, Lengths(source), Stil(source), null, default, cache, scan);
                        if (index.StilError is not null || index.Find("stil:apple", 2).Total != (exact ? 1 : 0))
                            return false;
                    }
                }
            }
            return true;
        });

        r.Check("repeating a unique spelling does not select a different copy's duration or comment", () =>
        {
            var (root, files) = Fixtures.ShortTuneCollection(fixture, "repeated-alias", ["ABC.sid", "F1.sid"], 1, "0:11");
            File.Copy(files[0], files[1], overwrite: true);
            string first = Row(files[1], "F1", 55), alias = Row(files[0], "abc", 33);
            string another = Row(files[0], "aBc", 22), exact = Row(files[0], "ABC", 11);
            foreach (var (rows, length, word) in new[]
            {
                (first + alias, 33, "Apple"), (first + alias + alias, 33, "Apple"),
                (alias + alias + first, 33, "Apple"), (first + alias + another + alias, 55, "Plum"),
                (first + alias + another + exact, 11, "Pear")
            })
            {
                File.WriteAllText(Lengths(root), rows);
                File.WriteAllText(Stil(root), Comment("F1", "Plum") + Comment("abc", "Apple")
                    + (length == 11 ? Comment("ABC", "Pear") : ""));
                HvscDatabaseIndex.Invalidate();
                var player = HvscTuneMetadata.Load(files[0], SidTuneInfo.Empty, root);
                var row = FolderDetails.Read(files, root, default, files[0]).Single()[0];
                if (player.Stil?.EntryLines.LastOrDefault() != "COMMENT: " + word
                    || player.GetCurrentSongLength(1) != TimeSpan.FromSeconds(length)
                    || !row.HasStil || row.Length != TimeSpan.FromSeconds(length))
                    return false;
            }
            return true;
        });

        r.Check("a nearly complete folder and its playlist reuse the catalogue after two full pages", () =>
        {
            var (root, files) = Fixtures.ShortTuneCollection(fixture, "dense-pages",
                [.. Enumerable.Range(0, 400).Select(i => $"Tune{i}.sid")], 1, "0:11");
            string catalogue = File.ReadAllText(Lengths(root));
            long Cost(bool wholeFolder, bool extra)
            {
                File.WriteAllText(Lengths(root), catalogue + (extra ? Row(files[0], "NotInList") : ""));
                HvscDatabaseIndex.Invalidate();
                long best = long.MaxValue;
                for (int pass = 0; pass <= 2; pass++)
                {
                    using var pages = FolderDetails.Read(files, root, default, wholeFolder: wholeFolder).GetEnumerator();
                    long before = 0;
                    for (int i = 0; i < 4; i++)
                    {
                        if (i == 2)
                            before = GC.GetTotalAllocatedBytes(precise: true);
                        if (!pages.MoveNext() || pages.Current.Count != 100
                            || pages.Current.Any(row => row.Length != TimeSpan.FromSeconds(11)))
                            return -1;
                    }
                    if (pass > 0)
                        best = Math.Min(best, GC.GetTotalAllocatedBytes(precise: true) - before);
                }
                return best;
            }
            long full = Cost(true, false), partial = Cost(true, true), playlist = Cost(false, false);
            Console.WriteLine($"          folder pages 3 and 4, full {full:N0} bytes, partial {partial:N0}, playlist {playlist:N0}");
            return full > 0 && partial > 0 && playlist > 0 && Math.Max(partial, playlist) < full + 96 * 1024;
        }, "later pages allocate less than 96 KiB extra across all workers relative to a whole folder");
    }
}
