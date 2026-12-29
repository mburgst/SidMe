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
    internal static void Lists(CheckRunner r, TestEnv env)
    {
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
