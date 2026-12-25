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
                return HvscRelease.Installed(root) == 85;
            }
        }, "OperationCanceledException, and HVSC.txt says 85, so the next update completes it");

        r.Check("a path out of the collection and an archive of something else are refused", () =>
        {
            string root = Path.Combine(folder, "strange", "C64Music");
            return Refuses(() => new HvscInstaller(root).Install(file => file("C64Music/../../escaped.sid", [1]), default))
                && Refuses(() => new HvscInstaller(root).Install(file => file("C64Music/MUSICIANS/A.sid", [1]), default))
                && !File.Exists(Path.Combine(folder, "escaped.sid"));
        }, "InvalidDataException for both, nothing written outside");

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

        r.Check("a download that fails or is cancelled says so and leaves no archive", () =>
        {
            using var broken = Session(env, new Site(Archive[..500], announced: Archive.Length));
            broken.UpdateHvsc(folder);
            string failure = Await(broken);
            using var slow = Session(env, new Site(null));
            slow.UpdateHvsc(folder);
            bool running = slow.UpdateHvsc(folder).Contains("is running", StringComparison.Ordinal);
            slow.CancelRender();
            string cancelled = Await(slow);
            Console.WriteLine($"          {failure} / {cancelled}");
            return running && failure.StartsWith("The HVSC download failed", StringComparison.Ordinal)
                && cancelled.StartsWith("HVSC download cancelled", StringComparison.Ordinal)
                && slow.NeedsHvscFolder
                && Directory.GetFiles(AppConfigStore.ConfigDirectory, "hvsc-download*").Length == 0;
        }, "an error for the first, a plain message after X for the second");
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
