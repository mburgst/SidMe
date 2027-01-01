using System.Security.Cryptography;
using SidMe.Checks.Harness;
using SidMe.Hvsc;
using SidMe.Model;

namespace SidMe.Checks.Sections;

/// <summary>Source selection and agreement between the player, folder and title index.</summary>
internal static partial class HvscDocumentChecks
{
    private static string Lengths(string root) => Path.Combine(root, "DOCUMENTS", "Songlengths.md5");
    private static string Stil(string root) => Path.Combine(root, "DOCUMENTS", "STIL.txt");
    private static string Name(string stem) => $"/MUSICIANS/T/{stem}.sid";
    private static string Row(string file, string stem, int duration = 11) =>
        $"; {Name(stem)}\n{Convert.ToHexString(MD5.HashData(File.ReadAllBytes(file)))}=0:{duration}\n";
    private static string Comment(string stem, string text) => $"{Name(stem)}\nCOMMENT: {text}\n";

    public static void Run(CheckRunner r, string fixture)
    {
        RunIdentities(r, fixture);
        RunListings(r, fixture);

        r.Check("a foreign length lookup cannot redirect a local STIL entry", () =>
        {
            var (root, files) = Fixtures.ShortTuneCollection(fixture, "local-text", ["A.sid", "B.sid"], 1, "0:11");
            var (other, _) = Fixtures.ShortTuneCollection(fixture, "external-lengths", ["B.sid"], 1, "0:22");
            string db = Lengths(other), stil = Stil(root), cache = Path.Combine(root, "local.bin");
            File.Delete(Lengths(root));
            File.WriteAllText(stil, Comment("A", "Apple") + Comment("B", "Berry"));
            foreach (bool found in new[] { true, false })
            {
                File.WriteAllText(db, Row(files[1], "A") + (found ? Row(files[0], "B", 22) : ""));
                var meta = HvscTuneMetadata.Load(files[0], SidTuneInfo.Empty, other);
                if (meta.Stil?.EntryLines.Last() != "COMMENT: Apple"
                    || meta.GetCurrentSongLength(1) != (found ? TimeSpan.FromSeconds(22) : (TimeSpan?)null)
                    || !FolderDetails.Read([files[0]], other, default).Single().Single().HasStil)
                    return false;
                foreach (bool scan in new[] { true, false })
                {
                    var index = TuneIndex.Load(root, db, stil, null, default, cache, scan);
                    if (index.Find("stil:apple", 2).Shown.Single().Path != Name("A")
                        || index.Find("stil:berry", 2).Shown.Any(t => t.Path == Name("A")))
                        return false;
                }
            }
            return true;
        });

        r.Check("the player and search prioritise the same application catalogue when only STIL is missing", () =>
        {
            var (root, files) = Fixtures.ShortTuneCollection(fixture, "app-documents", ["A.sid"], 1, "0:11");
            // Simulate the available documents without changing any file beside the test executable.
            string app = AppContext.BaseDirectory;
            string high = Path.Combine(app, "databases", "Songlengths.md5");
            string low = Path.Combine(app, "documents", "Songlengths.md5");
            string text = Path.Combine(app, "documents", "STIL.txt");
            HashSet<string> available = [Lengths(root), high, low, text];
            foreach (string? expected in new string?[] { high, low, null })
            {
                var origin = HvscCollection.Resolve(files[0], root, available.Contains);
                if (origin.StilPath != text || origin.StilLengthsPath != expected
                    || HvscCollection.StilCatalogue(root, Lengths(root), text, available.Contains) != expected)
                    return false;
                if (expected is not null)
                    available.Remove(expected);
            }
            return true;
        });

        r.Check("a unique STIL spelling cannot revive a comment belonging to a different file key", () =>
        {
            var (root, files) = Fixtures.ShortTuneCollection(fixture, "alias-conflict",
                ["A.sid", "B.sid", "C.sid"], 1, "0:11");
            string db = Lengths(root), stil = Stil(root), cache = Path.Combine(root, "case.bin");
            string alias = HvscCollection.FilePath(root, Name("a"));
            if (!File.Exists(alias))
                File.Copy(files[0], alias);
            File.Copy(files[0], files[2], overwrite: true);
            string lower = Row(files[0], "a", 22), copy = Row(files[2], "C", 33);
            foreach (string suffix in new[] { lower + copy, copy + lower })
            foreach (bool separate in new[] { false, true })
            {
                File.WriteAllText(db, Row(files[1], "A") + suffix);
                File.WriteAllText(stil, Comment("A", "Apple") + Comment("C", "Cherry")
                    + (separate ? Comment("a", "Berry") : ""));
                HvscDatabaseIndex.Invalidate();
                var player = HvscTuneMetadata.Load(files[0], SidTuneInfo.Empty, root);
                if (player.Stil?.EntryLines.LastOrDefault() != (separate ? "COMMENT: Berry" : null)
                    || player.GetCurrentSongLength(1) != TimeSpan.FromSeconds(22)
                    || FolderDetails.Read([files[0]], root, default).Single().Single().HasStil != separate)
                    return false;
                foreach (bool scan in new[] { true, false })
                {
                    var index = TuneIndex.Load(root, db, stil, null, default, cache, scan);
                    var berry = index.Find("stil:berry", 4);
                    if (index.Find("stil:apple", 4).Total != 0 || berry.Total != (separate ? 2 : 0)
                        || index.Find("stil:cherry", 4).Shown.Single().Path != Name("C"))
                        return false;
                }
            }
            return true;
        });

        r.Check("a repeated exact path with conflicting keys shows its verified foreign STIL only once after restart", () =>
        {
            var (root, files) = Fixtures.ShortTuneCollection(fixture, "duplicate-files", ["A.sid", "B.sid"], 1, "0:11");
            var (other, _) = Fixtures.ShortTuneCollection(fixture, "duplicate-docs", ["X.sid"], 1, "0:22");
            string db = Lengths(root), stil = Stil(other), cache = Path.Combine(root, "duplicate.bin");
            File.WriteAllText(Lengths(other), Row(files[0], "X") + Row(files[1], "Y"));
            File.WriteAllText(stil, Comment("X", "Apple") + Comment("Y", "Berry"));
            string a = Row(files[0], "A"), b = Row(files[1], "A");
            foreach (string declarations in new[] { a + b, b + a, a + a, "; " + Name("A") + "\nbad=0:11\n" + a })
            {
                File.WriteAllText(db, declarations);
                if (HvscTuneMetadata.Load(files[0], SidTuneInfo.Empty, other).Stil?.EntryLines.Last() != "COMMENT: Apple")
                    return false;
                foreach (bool scan in new[] { true, false })
                {
                    HvscDatabaseIndex.Invalidate();
                    var index = TuneIndex.Load(root, db, stil, null, default, cache, scan);
                    if (index.Count != 1 || index.Find("", 2).Total != 1 || index.Find("stil:apple", 2).Total != 1
                        || index.Find("stil:berry", 2).Total != 0 || index.RetryStil(root, db, stil, default).Count != 1
                        || HvscDatabaseIndex.GetPathList(db).Find("", 2).Total != 1)
                        return false;
                }
            }
            return true;
        });

        r.Check("reused folder documents detect changes between pages even with equal size and time", () =>
        {
            var (root, files) = Fixtures.ShortTuneCollection(fixture, "paged-documents",
                [.. Enumerable.Range(0, 101).Select(i => $"File{i:000}.sid")], 1, "0:22");
            string db = Lengths(root), stil = Stil(root);
            string rows = string.Concat(files.Skip(1).Select((file, i) => Row(file, $"File{i + 1:000}", 22)));
            foreach (bool active in new[] { true, false })
            foreach (bool withLengths in new[] { true, false })
            {
                if (withLengths)
                    File.WriteAllText(db, rows);
                else
                    File.Delete(db);
                File.WriteAllText(stil, Comment("File100", "Earth"));
                DateTime textTime = File.GetLastWriteTimeUtc(stil), dbTime = File.GetLastWriteTimeUtc(db);
                using var pages = FolderDetails.Read(files, root, default, active ? files[^1] : null, wholeFolder: true).GetEnumerator();
                if (!pages.MoveNext() || pages.Current.Count != 100)
                    return false;
                if (withLengths)
                {
                    File.WriteAllText(db, rows.Replace("0:22", "0:33", StringComparison.Ordinal));
                    File.SetLastWriteTimeUtc(db, dbTime);
                }
                File.WriteAllText(stil, Comment("File000", "Earth"));
                File.SetLastWriteTimeUtc(stil, textTime);
                if (!pages.MoveNext() || pages.Current.Single().HasStil
                    || pages.Current.Single().Length != (withLengths ? TimeSpan.FromSeconds(33) : (TimeSpan?)null))
                    return false;
            }
            return true;
        });

        r.Check("an invalid digest cannot supply the active row's duration or invalidate an unrelated local text", () =>
        {
            var (root, files) = Fixtures.ShortTuneCollection(fixture, "bad-declaration", ["A.sid"], 1, "0:11");
            File.WriteAllText(Lengths(root), $"; {Name("A")}\nbad=0:11\n");
            File.WriteAllText(Stil(root), Comment("A", "Apple"));
            var player = HvscTuneMetadata.Load(files[0], SidTuneInfo.Empty, root);
            return player.GetCurrentSongLength(1) is null && player.Stil?.EntryLines.Last() == "COMMENT: Apple"
                && FolderDetails.Read(files, root, default, files[0]).Single().Single() is { Length: null, HasStil: true };
        });
    }
}
