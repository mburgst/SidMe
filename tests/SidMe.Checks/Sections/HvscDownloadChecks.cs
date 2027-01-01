using System.Net;
using System.Security.Cryptography;
using System.Text;
using SidMe.App;
using SidMe.Checks.Harness;
using SidMe.Config;
using SidMe.Hvsc;

namespace SidMe.Checks.Sections;

/// <summary>Downloading, unpacking and updating the collection, without the network.</summary>
internal static class HvscDownloadChecks
{
    /// <summary>
    /// Two tunes and three documents, packed by 7-Zip the way the HVSC's own archive
    /// is: PPMd for the texts, and for the tunes the x86 filter with one compressed
    /// and three stored inputs, which 7-Zip's C decoder does not know by itself.
    /// </summary>
    private static readonly byte[] Archive = Convert.FromBase64String(
        "N3q8ryccAASIcQgciwMAAAAAAAAjAAAAAAAAAF8KBuIAIALRiJAAkFYUUsLv2ESfMq1ZHDoqnq2qKJKEkJssCWTLPOyjFZlSXX1tvYRawvv9uN" +
        "JNzbRQHDLoaKxbP35KAMoakimtnNYkPELN32doPMb1SQOnVfQvnPTJooSOq5w7mOuDs0OCLg0yGkXz//0MoEL8IFN8/0suhk5ak4ozHlCYJVlw" +
        "Br6qsftfa+M9+Ffgv+YFhuij8gAAKBTFNIGcvWNZ17AC2fLj0K/LEf/cncMQ4MKq18CfbWQ81VrSeFcA7XPfOn/dmWZerZCA4c/TRMTRgbjylp" +
        "8aaW1f8p9eo1uQM17qVSAQfMihIfKS55SbMDGDk0CQwY9zHWfAJ1/vry9oLl4FT6phr6XjBoxALG9h6ykIlllXb1yj04SbXCJKPTHXl1oX9Sky" +
        "s9g36nmTR+42KoQLBgKvYtQyGZKisq/A75riiLWCPfjFhTCuBnY8eNqCjclUQd/2aoM+ygbFqzayZrDFmhQ9Ssa9kXsYtLeNGuNv73DkeZkreT" +
        "hSC2IzE7L7Nw7ReQa6Nw3QgD1Hc5kIRZquMT5zUK/y+9br1trFBKtkxXYaa7uX1OQVVTL8cCKHhIG2US796sx9/9GngBfvRweY2hT8sJ2NoNbQ" +
        "FYFj13pIs2gZ9ZAgTFfepQwqLF2IIFJWqfloSmA0oWepi8cFbMomk7hIT2zxf+gIcvvUBIX5lJIbhpoli6IycE8lkX8xvUgiI2qHHbA1zXJuEb" +
        "uJHL/udNEzX4HNvRGYt74jHGYhbVdgJO8Q0SZiQ0SpmQU1MscfaFtsFu/s4KRJUiL1Dzdj+WiiwKB7ZFBG1Ec3mPg0jij4v61EKvjBwAsYVW8A" +
        "AAAAAAAAAACBMweujphxpYniWRw++PFVeWRoFLj3AIS+ZzrECQPNeTZUbX0qHuYpTvQXFOYonBmTrTinsDEt34Nvjkgukw/ITGfDKpMu0eKuXU" +
        "kOAK9Cnyb395qKfEiECjCBufC2KxQ9+W68EOxCvC6FsT5qas4jFuO7j2p2Ub6waSq3KQ6rvSsyxq+DLPAwaBfv68g0p8ADbK0HwSHt31TNwSbR" +
        "EIrSLoymXoqv9FUKXcKrEcdJ1vu7ywg+lOk+E2j0YG3rirurh/hf+iqt/zDFYnQ+jAlt0shVi4V6BJzuUtQfVx+CM2cRqkcVttigTnwPjTjEu0" +
        "fwb5mgLGCFeohvGgRaX7P6OukQOVQoH/YLzOr+aAAAFwaCegEJgREABwsBAAEjAwEBBV0AEAAADIJ+CgE3NUMSAAA=");

    private const string Answer = """{"version":86,"update":{"requiredVersion":85,"url":"https://hvsc.test/HVSC_Update_86.7z"},"complete":{"url":"https://hvsc.test/HVSC_86-all-of-them.7z"}}""";

    public static void Run(CheckRunner r, TestEnv env)
    {
        if (!r.Section("HVSC download", Needs.Player))
            return;

        string folder = Directory.CreateTempSubdirectory("sidfp-download-").FullName;
        try
        {
            RunIn(r, env, folder);
        }
        finally
        {
            try { Directory.Delete(folder, recursive: true); } catch (IOException) { }
        }
    }

    private static void RunIn(CheckRunner r, TestEnv env, string folder)
    {
        string archive = Path.Combine(folder, "ärchive.7z");
        File.WriteAllBytes(archive, Archive);

        r.Check("an archive packed like the HVSC's is unpacked, and a damaged or missing one refused", () =>
        {
            var files = new Dictionary<string, byte[]>();
            long read = 0;
            SevenZip.Unpack(archive, (path, data) => files.Add(path, data.ToArray()), position => read = position, default);

            string damaged = Path.Combine(folder, "damaged.7z");
            byte[] bytes = [.. Archive];
            bytes[400] ^= 0x55;
            File.WriteAllBytes(damaged, bytes);
            return files.Count == 5 && read > 0
                && files["C64Music/MUSICIANS/X/New.sid"] is { Length: 428 } tune && tune.AsSpan().StartsWith("PSID"u8)
                && Encoding.ASCII.GetString(files["C64Music/DOCUMENTS/STIL.txt"]).Contains("COMMENT: new", StringComparison.Ordinal)
                && Refuses(() => SevenZip.Unpack(damaged, (_, _) => { }, _ => { }, default))
                && Refuses(() => SevenZip.Unpack(Path.Combine(folder, "none.7z"), (_, _) => { }, _ => { }, default));
        }, "five files with their contents; InvalidDataException for the other two");

        r.Check("what the unpacking's receiver throws comes back as thrown", () =>
        {
            try
            {
                SevenZip.Unpack(archive, (_, _) => throw new NotSupportedException("mine"), _ => { }, default);
                return false;
            }
            catch (NotSupportedException ex)
            {
                return ex.Message == "mine";
            }
        }, "the same exception, through the native decoder");

        r.Check("an update writes what changed, removes what HVSC removed and leaves the user's files", () =>
        {
            string root = Path.Combine(folder, "update", "C64Music");
            byte[] same = Encoding.ASCII.GetBytes("same"), old = Encoding.ASCII.GetBytes("old"), other = Encoding.ASCII.GetBytes("changed by the user");
            Put(root, "MUSICIANS/A/Same.sid", same);
            Put(root, "MUSICIANS/A/Changed.sid", old);
            Put(root, "MUSICIANS/Gone/Gone.sid", old);
            Put(root, "MUSICIANS/A/Edited.sid", other);
            Put(root, "MUSICIANS/A/Mine.sid", old);
            Put(root, "MUSICIANS/A/respelt.sid", same);
            Put(root, "DOCUMENTS/HVSC.txt", Encoding.ASCII.GetBytes("Release 85"));
            Put(root, "DOCUMENTS/Songlengths.md5", SongLengths(("A/Same.sid", same), ("A/Changed.sid", old), ("Gone/Gone.sid", old), ("A/Edited.sid", old), ("A/respelt.sid", same)));
            DateTime stamp = File.GetLastWriteTimeUtc(Path.Combine(root, "MUSICIANS", "A", "Same.sid"));

            byte[] fresh = Encoding.ASCII.GetBytes("new");
            HvscInstaller.Result result = new HvscInstaller(root).Install(file =>
            {
                file("C64Music/DOCUMENTS/HVSC.txt", Encoding.ASCII.GetBytes("Release 86"));
                file("C64Music/DOCUMENTS/Songlengths.md5", SongLengths(("A/Same.sid", same), ("A/Changed.sid", fresh), ("B/New.sid", fresh), ("A/Respelt.sid", same)));
                file("C64Music/MUSICIANS/A/Same.sid", same);
                file("C64Music/MUSICIANS/A/Changed.sid", fresh);
                file("C64Music/MUSICIANS/B/New.sid", fresh);
                file("C64Music/MUSICIANS/A/Respelt.sid", same);
            }, default);

            string[] tunes = [.. Directory.EnumerateFiles(Path.Combine(root, "MUSICIANS", "A")).Select(file => Path.GetFileName(file)!).Order(StringComparer.Ordinal)];
            Console.WriteLine($"          {result}, {string.Join(' ', tunes)}");
            return tunes.SequenceEqual(["Changed.sid", "Edited.sid", "Mine.sid", "Respelt.sid", "Same.sid"])
                && File.ReadAllText(Path.Combine(root, "MUSICIANS", "A", "Changed.sid")) == "new"
                && File.Exists(Path.Combine(root, "MUSICIANS", "B", "New.sid"))
                && !Directory.Exists(Path.Combine(root, "MUSICIANS", "Gone"))
                && File.GetLastWriteTimeUtc(Path.Combine(root, "MUSICIANS", "A", "Same.sid")) == stamp
                && HvscRelease.Installed(root) == 86;
        }, "Same untouched, Changed and New written, Gone gone with its folder, Edited and Mine kept, respelt.sid now Respelt.sid");

        r.Check("case-only renames work in a partial collection without a MUSICIANS folder", () =>
        {
            byte[] sid = Fixtures.SilentPsid(1);
            byte[] Catalogue(string name) => Encoding.Latin1.GetBytes(
                $"[Database]\n; /DEMOS/A/{name}.sid\n{Convert.ToHexStringLower(MD5.HashData(sid))}=0:00.125\n");
            foreach (string state in new[] { "same", "missing", "already-renamed", "changed" })
            {
                string root = Path.Combine(folder, "case", state);
                Put(root, "DOCUMENTS/HVSC.txt", "Release 85"u8.ToArray());
                Put(root, "DOCUMENTS/Songlengths.md5", Catalogue("demo"));
                if (state != "missing")
                    Put(root, state == "already-renamed" ? "DEMOS/A/Demo.sid" : "DEMOS/A/demo.sid",
                        state == "changed" ? Fixtures.SilentPsid(2) : sid);
                bool separate = state == "changed" && !File.Exists(Path.Combine(root, "DEMOS/A/Demo.sid"));
                new HvscInstaller(root).Install(file =>
                {
                    file("C64Music/DEMOS/A/Demo.sid", sid);
                    file("C64Music/DOCUMENTS/HVSC.txt", "Release 86"u8);
                    file("C64Music/DOCUMENTS/Songlengths.md5", Catalogue("Demo"));
                }, default, expectedVersion: 86);
                string[] files = [.. Directory.GetFiles(Path.Combine(root, "DEMOS/A"))];
                if (HvscRelease.Installed(root) != 86 || files.Length != (separate ? 2 : 1)
                    || !files.Any(file => Path.GetFileName(file) == "Demo.sid" && File.ReadAllBytes(file).SequenceEqual(sid))
                    || (separate && !File.ReadAllBytes(Path.Combine(root, "DEMOS/A/demo.sid")).SequenceEqual(Fixtures.SilentPsid(2))))
                    return false;
            }
            return true;
        }, "the delivered Demo.sid exists, and a local edit under a distinct path is kept");

        r.Check("an update restores a same-size local change and indexes the bytes it installed", () =>
        {
            string root = Path.Combine(folder, "repair", "C64Music");
            byte[] original = Fixtures.SilentPsid(1);
            "Original"u8.CopyTo(original.AsSpan(0x16));
            byte[] edited = [.. original];
            "Modified"u8.CopyTo(edited.AsSpan(0x16));
            const string path = "MUSICIANS/A/Same.sid";
            byte[] database = SongLengths(("A/Same.sid", original));
            Put(root, path, edited);
            Put(root, "DOCUMENTS/HVSC.txt", "Release 85"u8.ToArray());
            Put(root, "DOCUMENTS/Songlengths.md5", database);
            var installer = new HvscInstaller(root);
            HvscInstaller.Result result = installer.Install(file =>
            {
                file("C64Music/" + path, original);
                file("C64Music/DOCUMENTS/HVSC.txt", "Release 86"u8);
                file("C64Music/DOCUMENTS/Songlengths.md5", database);
            }, default, expectedVersion: 86);
            return result is { Written: 2, Removed: 0 }
                && File.ReadAllBytes(Path.Combine(root, path)).SequenceEqual(original)
                && installer.Headers["/" + path].Title == "Original";
        }, "the unchanged catalogue does not mask an edit on disk");

        r.Check("a bad catalogue or release is refused before a single collection file is written or removed", () =>
        {
            string root = Path.Combine(folder, "rejected", "C64Music");
            byte[] old = Fixtures.SilentPsid(1), replacement = Fixtures.SilentPsid(2);
            byte[] before = SongLengths(("A/Keep.sid", old), ("A/Change.sid", old), ("A/Gone.sid", old));
            Put(root, "MUSICIANS/A/Keep.sid", old);
            Put(root, "MUSICIANS/A/Change.sid", old);
            Put(root, "MUSICIANS/A/Gone.sid", old);
            Put(root, "DOCUMENTS/HVSC.txt", "Release 85"u8.ToArray());
            Put(root, "DOCUMENTS/Songlengths.md5", before);
            byte[] valid = SongLengths(("A/Keep.sid", old), ("A/Change.sid", replacement), ("B/New.sid", replacement));

            bool Unchanged(byte[] catalogue, string release = "Release 86", bool duplicate = false)
            {
                bool refused = Refuses(() => new HvscInstaller(root).Install(file =>
                {
                    // A change and an addition before the decoder delivers the documents.
                    file("C64Music/MUSICIANS/A/Change.sid", replacement);
                    file("C64Music/MUSICIANS/B/New.sid", replacement);
                    file("C64Music/MUSICIANS/A/Keep.sid", old);
                    if (duplicate)
                        file("C64Music/MUSICIANS/A/Keep.sid", old);
                    file("C64Music/DOCUMENTS/HVSC.txt", Encoding.Latin1.GetBytes(release));
                    file("C64Music/DOCUMENTS/Songlengths.md5", catalogue);
                }, default, expectedVersion: 86));
                return refused && HvscRelease.Installed(root) == 85
                    && File.ReadAllBytes(Path.Combine(root, "DOCUMENTS/Songlengths.md5")).SequenceEqual(before)
                    && !Directory.Exists(Path.Combine(root, "MUSICIANS/B"))
                    && new[] { "Keep.sid", "Change.sid", "Gone.sid" }.All(name =>
                        File.ReadAllBytes(Path.Combine(root, "MUSICIANS/A", name)).SequenceEqual(old));
            }

            bool BadLengths(string values) =>
                Unchanged(Encoding.Latin1.GetBytes(Encoding.Latin1.GetString(valid).Replace("=1:00", "=" + values)));
            return new[] { "oops", "   ", "0:00", "1:60", "1:10 1:02.1234", "0:20.1 oops", "9999999999999999:15" }.All(BadLengths)
                && Unchanged([]) && Unchanged(SongLengths())
                && Unchanged(SongLengths(("A/Change.sid", replacement), ("B/New.sid", replacement)))
                && Unchanged(SongLengths(("A/Keep.sid", old), ("A/Change.sid", old), ("B/New.sid", replacement)))
                && Unchanged(SongLengths(("A/Keep.sid", old), ("A/Change.sid", replacement), ("B/Other.sid", replacement)))
                && Unchanged([.. valid, .. "; /MUSICIANS/A/Truncated.sid"u8])
                && Unchanged(valid, duplicate: true) && Unchanged(valid, "Release 87") && Unchanged(valid, "unknown");
        }, "empty, missing, mismatched, truncated and duplicate entries or wrong release leave all old files alone");

        r.Check("an update cut short still counts as the old release", () =>
        {
            string root = Path.Combine(folder, "cut", "C64Music");
            Put(root, "DOCUMENTS/HVSC.txt", Encoding.ASCII.GetBytes("Release 85"));
            using var cancel = new CancellationTokenSource();
            try
            {
                new HvscInstaller(root).Install(file =>
                {
                    file("C64Music/DOCUMENTS/HVSC.txt", Encoding.ASCII.GetBytes("Release 86"));
                    file("C64Music/MUSICIANS/A/New.sid", [1]);
                    cancel.Cancel();
                }, cancel.Token);
                return false;
            }
            catch (OperationCanceledException)
            {
                return HvscRelease.Installed(root) == 85 && !File.Exists(Path.Combine(root, "MUSICIANS/A/New.sid"));
            }
        }, "OperationCanceledException, and HVSC.txt says 85, so the next update completes it");

        r.Check("a path out of the collection and an archive of something else are refused", () =>
        {
            string root = Path.Combine(folder, "strange", "C64Music");
            return Refuses(() => new HvscInstaller(root).Install(file => file("C64Music/../../escaped.sid", [1]), default))
                && Refuses(() => new HvscInstaller(root).Install(file => file("C64Music/MUSICIANS/A.sid", [1]), default))
                && !File.Exists(Path.Combine(folder, "escaped.sid")) && !Directory.Exists(root);
        }, "InvalidDataException for both, nothing written outside");

        r.Check("an update never follows a linked folder to replace or remove a tune", () =>
        {
            var links = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "MUSICIANS/A", "MUSICIANS/B/File.sid" };
            HvscInstaller.RejectLinkedTargets(["MUSICIANS/AB/File.sid"], links);
            if (!Refuses(() => HvscInstaller.RejectLinkedTargets(["MUSICIANS/a/Nested/File.sid"], links))
                || !Refuses(() => HvscInstaller.RejectLinkedTargets(["MUSICIANS/B/File.sid"], links)))
                return false;

            string root = Path.Combine(folder, "links", "C64Music");
            string outside = Path.Combine(folder, "elsewhere");
            string link = Path.Combine(root, "MUSICIANS", "A");
            Directory.CreateDirectory(Path.GetDirectoryName(link)!);
            byte[] original = Fixtures.SilentPsid(), replacement = Fixtures.SilentPsid(1);
            Put(outside, "File.sid", original);
            Put(root, "DOCUMENTS/HVSC.txt", "Release 85"u8.ToArray());
            Put(root, "DOCUMENTS/Songlengths.md5", SongLengths(("A/File.sid", original)));
            try
            {
                Directory.CreateSymbolicLink(link, outside);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or PlatformNotSupportedException)
            {
                Console.WriteLine("          folder links unavailable here, checked the link decisions only");
                return true;
            }

            try
            {
                bool Rejected(string path) => Refuses(() => new HvscInstaller(root).Install(file =>
                {
                    file("C64Music/DOCUMENTS/HVSC.txt", "Release 86"u8);
                    file("C64Music/DOCUMENTS/Songlengths.md5", SongLengths((path, replacement)));
                    file("C64Music/MUSICIANS/" + path, replacement);
                }, default));
                return Rejected("A/File.sid") && Rejected("B/Other.sid")
                    && File.ReadAllBytes(Path.Combine(outside, "File.sid")).SequenceEqual(original)
                    && !Directory.Exists(Path.Combine(root, "MUSICIANS", "B"))
                    && HvscRelease.Installed(root) == 85;
            }
            finally
            {
                Directory.Delete(link);
            }
        }, "linked files and folders are refused before changing the collection");

        r.Check("only a sound answer of the HVSC site is taken", () =>
            HvscRelease.Parse(Answer) is { Version: 86, Archive.AbsolutePath: "/HVSC_86-all-of-them.7z" }
            && new[] { "", "<html>", "[]", "{}", Answer.Replace("https:", "http:", StringComparison.Ordinal), Answer.Replace(".7z", ".exe", StringComparison.Ordinal), Answer.Replace("86,", "\"86\",", StringComparison.Ordinal) }
                .All(answer => Refuses(() => HvscRelease.Parse(answer))),
            "release 86 with its https .7z; no answer, another page, http and another file type are refused");

        r.Check("the session downloads the collection and uses it, and then finds it up to date", () =>
        {
            using var session = Session(env, new Site(Archive));
            DateTime began = DateTime.UtcNow.AddSeconds(-2);
            string place = Path.Combine(folder, "session");
            Directory.CreateDirectory(place);
            bool asked = session.NeedsHvscFolder;
            session.UpdateHvsc(place);
            string first = Await(session);
            // The index is there before anyone searches, for this very collection.
            string index = Path.Combine(AppConfigStore.ConfigDirectory, "hvsc-index.bin");
            bool indexed = File.Exists(index) && File.GetLastWriteTimeUtc(index) >= began;
            bool searches = indexed && session.HvscSongLengthsPath is not null && session.Views.Root == Path.Combine(place, "C64Music");
            session.UpdateHvsc();
            string second = Await(session);
            Console.WriteLine($"          {first} / {second}");
            return asked && searches && !session.NeedsHvscFolder && session.HvscGeneration == 2
                && first.StartsWith("HVSC 86 is in", StringComparison.Ordinal) && second.Contains("nothing to update", StringComparison.Ordinal)
                && File.Exists(Path.Combine(place, "C64Music", "MUSICIANS", "X", "New.sid"))
                && Directory.GetFiles(AppConfigStore.ConfigDirectory, "hvsc-download*").Length == 0;
        }, "the root is set, the tunes are there and in the search index already, the archive is gone, and the second time there is nothing to do");

        r.Check("a completed download respects a later manual selection, including clearing the folder", () =>
        {
            string other = Directory.CreateDirectory(Path.Combine(folder, "other")).FullName;
            foreach (string? choice in new string?[] { other, "", null })
            {
                using var session = Session(env, new Site(Archive));
                string place = Directory.CreateDirectory(Path.Combine(folder, Path.GetRandomFileName())).FullName;
                session.UpdateHvsc(place);
                session.SetHvscRoot(choice);
                string result = Await(session);
                string installed = Path.Combine(place, "C64Music");
                string? expected = choice is null ? installed : choice == "" ? null : choice;
                if (!result.StartsWith("HVSC 86 is in", StringComparison.Ordinal) || session.Views.Root != expected
                    || AppConfigStore.Load().Config.HvscRootFolder != expected
                    || HvscRelease.Installed(installed) != 86)
                    return false;
            }
            return true;
        }, "the archive lands in A, B or the cleared selection stays active, cancelling the picker still selects A");

        r.Check("checking a current release preserves another player's collection or explicit clear across path spellings", () =>
        {
            var (root, _) = Fixtures.ShortTuneCollection(folder, "existing", ["One.sid"], 1, "0:30");
            File.WriteAllText(Path.Combine(root, "DOCUMENTS", "HVSC.txt"), "Release 86\n");
            var (other, _) = Fixtures.ShortTuneCollection(folder, "replacement", ["Two.sid"], 1, "0:30");
            string remembered = Directory.CreateDirectory(Path.Combine(other, "last")).FullName;
            string previous = Environment.CurrentDirectory;
            try
            {
                Environment.CurrentDirectory = folder;
                foreach (string spelling in new[] { "existing", Path.Combine(folder, ".", "existing"), root })
                foreach (bool clear in new[] { false, true })
                foreach (bool startFirst in new[] { false, true })
                {
                    AppConfigStore.Save(new AppConfiguration { HvscRootFolder = spelling, PlayOrder = PlayOrders.ShuffleHvsc });
                    using var first = new PlayerSession(new SidPlayer(env.Roms), AppConfigStore.Load().Config, env.Roms)
                    {
                        HvscDownload = new HvscDownload(() => new HttpClient(new Site(Archive))),
                    };
                    if (startFirst) first.UpdateHvsc();
                    using var second = new PlayerSession(new SidPlayer(env.Roms), AppConfigStore.Load().Config, env.Roms);
                    second.SetHvscRoot(clear ? "" : other);
                    if (!clear)
                    {
                        second.SetPlayOrder(PlayOrders.FolderLoop);
                        second.Views.Switch(true);
                        second.Views.Opened(remembered);
                        if (second.TrySaveConfig() is not null) return false;
                    }
                    if (!startFirst) first.UpdateHvsc();
                    string message = Await(first);
                    using var next = new PlayerSession(new SidPlayer(env.Roms), AppConfigStore.Load().Config, env.Roms);
                    if (!message.Contains("nothing to update", StringComparison.Ordinal)
                        || !message.Contains("saved collection", StringComparison.Ordinal)
                        || first.Config.HvscRootFolder != spelling || first.Views.Root != Path.GetFullPath(spelling)
                        || next.Config.HvscRootFolder != (clear ? null : other)
                        || next.Config.PlayOrder != (clear ? PlayOrders.Folder : PlayOrders.FolderLoop)
                        || next.Views.Switch(true) != (clear ? null : remembered))
                        return false;
                }
                return true;
            }
            finally { Environment.CurrentDirectory = previous; }
        });

        r.Check("an offline root at poll time cannot overwrite another player's newer choice", () =>
        {
            var (root, _) = Fixtures.ShortTuneCollection(folder, "unplug", ["One.sid"], 1, "0:30");
            File.WriteAllText(Path.Combine(root, "DOCUMENTS", "HVSC.txt"), "Release 86\n");
            var (other, _) = Fixtures.ShortTuneCollection(folder, "other-drive", ["Two.sid"], 1, "0:30");
            string previous = Environment.CurrentDirectory;
            try
            {
                Environment.CurrentDirectory = folder;
                foreach (string spelling in new[] { "unplug", Path.Combine(folder, ".", "unplug"), root, root + Path.DirectorySeparatorChar })
                foreach (string choice in new[] { other, "" })
                {
                    AppConfigStore.Save(new AppConfiguration { HvscRootFolder = spelling, PlayOrder = PlayOrders.ShuffleHvsc });
                    using var first = new PlayerSession(new SidPlayer(env.Roms), AppConfigStore.Load().Config, env.Roms)
                    {
                        HvscDownload = new HvscDownload(() => new HttpClient(new Site(Archive))),
                    };
                    first.UpdateHvsc();
                    if (!SpinWait.SpinUntil(() => first.HvscDownload.Completed, TimeSpan.FromSeconds(15)))
                        return false;
                    using var second = new PlayerSession(new SidPlayer(env.Roms), AppConfigStore.Load().Config, env.Roms);
                    second.SetHvscRoot(choice);
                    Directory.Move(root, root + "-away");
                    try
                    {
                        string result = Await(first);
                        string? saved = AppConfigStore.Load().Config.HvscRootFolder;
                        if (!result.Contains("nothing to update", StringComparison.Ordinal)
                            || first.Config.HvscRootFolder != Path.TrimEndingDirectorySeparator(spelling)
                            || saved != (choice == "" ? null : other))
                            throw new InvalidOperationException($"Checked '{spelling}', selected '{choice}',"
                                + $" active '{first.Config.HvscRootFolder}', saved '{saved}': {result}");
                    }
                    finally { Directory.Move(root + "-away", root); }
                }
                return true;
            }
            finally { Environment.CurrentDirectory = previous; }
        });

        r.Check("a current release check keeps the requested catalogue scan in either order", () =>
        {
            foreach (bool checkFirst in new[] { false, true })
            foreach (string phase in new[] { "before", "reading", "failed", "finished" })
            {
                var (root, files) = Fixtures.ShortTuneCollection(folder, $"pending-{checkFirst}-{phase}", ["One.sid"], 1, "0:30", _ =>
                {
                    byte[] data = Fixtures.SilentPsid(1);
                    "Original"u8.CopyTo(data.AsSpan(0x16));
                    return data;
                });
                File.WriteAllText(Path.Combine(root, "DOCUMENTS", "HVSC.txt"), "Release 86\n");
                using var session = Session(env, new Site(Archive));
                string Title()
                {
                    var search = session.Search!;
                    search.Prepare().GetAwaiter().GetResult();
                    return search.Find("", 5).Shown.Single().Title;
                }
                session.SetHvscRoot(root);
                if (Title() != "Original") return false;
                var edited = File.ReadAllBytes(files[0]);
                "Repaired"u8.CopyTo(edited.AsSpan(0x16));
                File.WriteAllBytes(files[0], edited);
                if (checkFirst) session.UpdateHvsc();
                session.SetHvscRoot(root);
                if (!checkFirst) session.UpdateHvsc();
                if (!SpinWait.SpinUntil(() => session.HvscDownload.Completed, TimeSpan.FromSeconds(15)))
                    return false;
                string db = Path.Combine(root, "DOCUMENTS", "Songlengths.md5");
                string cache = Path.Combine(AppConfigStore.ConfigDirectory, "hvsc-index.bin");
                HvscSearch? active = null;
                if (phase == "failed")
                {
                    using var blocked = File.Open(db, FileMode.Open, FileAccess.Read, FileShare.None);
                    active = session.Search!;
                    active.Prepare().GetAwaiter().GetResult();
                    if (!active.RebuildPending)
                        return false;
                }
                if (phase == "finished" && Title() != "Repaired")
                    return false;
                using (var gate = phase == "reading"
                    ? File.Open(cache + ".lock", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None) : null)
                {
                    if (gate is not null)
                        active = session.Search!;
                    if (!Await(session).Contains("nothing to update", StringComparison.Ordinal))
                        return false;
                }
                if ((active is not null && session.Search != active) || Title() != "Repaired"
                    || TuneIndex.Load(root, db, null, null, default).Find("title:repaired", 1).Total != 1)
                    return false;
            }
            return true;
        });

        r.Check("a current release check adopts another player's completed rescan only for this catalogue", () =>
        {
            var (root, files) = Fixtures.ShortTuneCollection(folder, "shared-rescan", ["One.sid"], 1, "0:30", _ =>
            {
                byte[] data = Fixtures.SilentPsid(1);
                "Original"u8.CopyTo(data.AsSpan(0x16));
                return data;
            });
            File.WriteAllText(Path.Combine(root, "DOCUMENTS", "HVSC.txt"), "Release 86\n");
            string db = Path.Combine(root, "DOCUMENTS", "Songlengths.md5");
            using var session = Session(env, new Site(Archive));
            session.SetHvscRoot(root);
            FoundTune First()
            {
                var search = session.Search!;
                search.Prepare().GetAwaiter().GetResult();
                return search.Find("", 1).Shown.Single();
            }
            if (First().Title != "Original") return false;
            var edited = File.ReadAllBytes(files[0]);
            "Repaired"u8.CopyTo(edited.AsSpan(0x16));
            File.WriteAllBytes(files[0], edited);
            _ = TuneIndex.Load(root, db, null, null, default, rebuild: true);
            session.UpdateHvsc();
            if (!Await(session).Contains("nothing to update", StringComparison.Ordinal)) return false;
            var updated = First();
            if (updated.Title != "Repaired") return false;
            var (other, _) = Fixtures.ShortTuneCollection(folder, "unrelated", ["Two.sid"], 1, "0:33");
            _ = TuneIndex.Load(other, Path.Combine(other, "DOCUMENTS", "Songlengths.md5"), null, null, default, rebuild: true);
            File.Move(files[0], files[0] + ".offline");
            session.UpdateHvsc();
            return Await(session).Contains("nothing to update", StringComparison.Ordinal)
                && ReferenceEquals(updated, First());
        });

        r.Check("the session follows new, moved and removed STIL files in the selected folder", () =>
        {
            var (root, _) = Fixtures.ShortTuneCollection(folder, "live-documents", ["One.sid"], 1, "0:30");
            using var session = Session(env, new Site(Archive));
            session.SetHvscRoot(root);
            int Search(string query)
            {
                HvscSearch search = session.Search!;
                search.Prepare().GetAwaiter().GetResult();
                return search.Find(query, 2).Total;
            }
            if (Search("stil:cherry") != 0)
                return false;
            string beside = Path.Combine(root, "STIL.txt");
            string docs = Path.Combine(root, "DOCUMENTS", "STIL.txt");
            File.WriteAllText(beside, "/MUSICIANS/T/One.sid\nCOMMENT: Cherry\n");
            if (Search("stil:cherry") != 1)
                return false;
            File.WriteAllText(docs, "/MUSICIANS/T/One.sid\nCOMMENT: Apple\n");
            if (Search("stil:apple") != 1 || Search("stil:cherry") != 0)
                return false;
            File.Delete(docs);
            File.Delete(beside);
            return Search("stil:apple") == 0;
        });

        r.Check("the session discards old searches and can rebuild an unchanged catalogue on demand", () =>
        {
            (string root, string[] tunes) = Fixtures.ShortTuneCollection(folder, "reselect", ["One.sid"], 1, "0:30");
            using var session = Session(env, new Site(Archive));
            HvscSearch Search()
            {
                HvscSearch search = session.Search!;
                search.Prepare().GetAwaiter().GetResult();
                return search;
            }
            session.SetHvscRoot(root);
            HvscSearch first = Search();
            session.SetHvscRoot(null);
            if (first.Count != 1 || first != session.Search)
                return false;
            session.SetHvscRoot("");
            if (session.Search is not null)
                return false;
            Fixtures.ShortTuneCollection(folder, "reselect", ["One.sid", "Two.sid"], 1, "0:30");
            session.SetHvscRoot(root);
            HvscSearch second = Search();
            if (first == second || second.Count != 2)
                return false;
            byte[] edited = File.ReadAllBytes(tunes[0]);
            "Repaired"u8.CopyTo(edited.AsSpan(0x16));
            File.WriteAllBytes(tunes[0], edited);
            session.SetHvscRoot(root);
            HvscSearch third = Search();
            return second != third && third.Find("title:repaired", 10).Total == 1;
        }, "cancelling keeps the search, clearing resets it, reselecting picks up a same-size title edit");

        r.Check("a download that fails or is cancelled says so and leaves no archive", () =>
        {
            using var broken = Session(env, new Site(Archive[..500], announced: Archive.Length));
            broken.UpdateHvsc(folder);
            string failure = Await(broken);
            using var slow = Session(env, new Site(null));
            string tune = Path.Combine(folder, "cancel.sid");
            File.WriteAllBytes(tune, Fixtures.SilentPsid());
            slow.Reopen(tune, 1);
            slow.UpdateHvsc(folder);
            bool running = slow.UpdateHvsc(folder).Contains("is running", StringComparison.Ordinal);
            bool rendering = slow.Player.CacheInfo.Rendering;
            string action = slow.CancelRender();
            bool keptRender = rendering && action.Contains("HVSC download", StringComparison.Ordinal) && slow.Player.CacheInfo.Rendering;
            string cancelled = Await(slow);
            Console.WriteLine($"          {failure} / {cancelled}");
            return running && keptRender && failure.StartsWith("The HVSC download failed", StringComparison.Ordinal)
                && cancelled.StartsWith("HVSC download cancelled", StringComparison.Ordinal)
                && slow.NeedsHvscFolder
                && Directory.GetFiles(AppConfigStore.ConfigDirectory, "hvsc-download*").Length == 0;
        }, "an error for the first, X cancels the second and leaves the automatic cache render running");
    }

    private static PlayerSession Session(TestEnv env, Site site) =>
        new(new SidPlayer(env.Roms), new AppConfiguration { HvscRootFolder = null }, env.Roms)
        {
            HvscDownload = new HvscDownload(() => new HttpClient(site, disposeHandler: false)),
        };

    private static string Await(PlayerSession session)
    {
        for (int i = 0; i < 1000; i++)
        {
            try
            {
                if (session.Poll() is string message)
                    return message;
            }
            catch (InvalidOperationException ex)
            {
                return ex.Message;
            }
            Thread.Sleep(20);
        }
        return "nothing in 20 s";
    }

    private static bool Refuses(Action action)
    {
        try
        {
            action();
            return false;
        }
        catch (InvalidDataException)
        {
            return true;
        }
    }

    private static void Put(string root, string path, byte[] data)
    {
        string file = Path.Combine(root, path);
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        File.WriteAllBytes(file, data);
    }

    private static byte[] SongLengths(params (string Path, byte[] Data)[] tunes) =>
        Encoding.Latin1.GetBytes("[Database]\n" + string.Concat(tunes.Select(tune => $"; /MUSICIANS/{tune.Path}\n{Convert.ToHexStringLower(MD5.HashData(tune.Data))}=1:00\n")));

    /// <summary>The HVSC's servers.</summary>
    /// <param name="archive">What the download brings, null for an answer that never comes.</param>
    /// <param name="announced">The length the server claims.</param>
    private sealed class Site(byte[]? archive, int announced = 0) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancel)
        {
            if (request.RequestUri == HvscRelease.Announcement)
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(Answer) };
            if (archive is null)
                await Task.Delay(Timeout.Infinite, cancel);
            var content = new StreamContent(new MemoryStream(archive!));
            content.Headers.ContentLength = announced > 0 ? announced : archive!.Length;
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = content };
        }
    }
}
