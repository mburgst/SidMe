using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using SidMe.App;
using SidMe.Checks.Harness;
using SidMe.Config;
using SidMe.Gui;
using SidMe.Media;

namespace SidMe.Checks.Sections;

/// <summary>
/// The graphical player's window, driven by its keys and its view model on Avalonia's
/// headless platform, so it runs without a display. The session behind it is real.
/// </summary>
internal static class GuiChecks
{
    /// <summary>What <see cref="HeadlessUnitTestSession"/> starts: the real application, without a screen.</summary>
    private sealed class HeadlessApp
    {
        public static AppBuilder BuildAvaloniaApp() => AppBuilder.Configure<GuiApp>()
            .WithInterFont().UseHeadless(new AvaloniaHeadlessPlatformOptions());
    }

    public static void Run(CheckRunner r, TestEnv env)
    {
        if (!r.Section("Graphical player", Needs.Player))
            return;

        using HeadlessUnitTestSession headless = HeadlessUnitTestSession.StartNew(typeof(HeadlessApp));

        LibraryChecks.Window(r, env, headless);
        NavigationChecks.Window(r, env, headless);

        void Check(string title, Func<bool> body, string expected) =>
            r.Check(title, () => headless.Dispatch(body, CancellationToken.None).GetAwaiter().GetResult(), expected);

        (string root, string[] tunes) = Fixtures.ShortTuneCollection(env.Scratch, "gui", ["A.sid", "B.sid"], songs: 2, length: "0:30");

        (PlayerViewModel Player, MainWindow Window) Open(StartRequest start)
        {
            var session = new PlayerSession(new SidPlayer(env.Roms), new AppConfiguration { HvscRootFolder = root }, env.Roms);
            var player = new PlayerViewModel(session, "Hello.", null);
            var window = new MainWindow(player, start);
            window.Show();
            return (player, window);
        }

        void Press(MainWindow window, PhysicalKey key) => window.KeyPressQwerty(key, RawInputModifiers.None);

        Check("without a collection the HVSC view and D offer the download, and Escape declines", () =>
        {
            using var session = new PlayerSession(new SidPlayer(env.Roms), new AppConfiguration { HvscRootFolder = null }, env.Roms);
            var window = new MainWindow(new PlayerViewModel(session, "Hello.", null), new StartRequest.Nothing());
            window.Show();
            Press(window, PhysicalKey.D);
            bool asked = window.HvscQuestion.IsVisible;
            Press(window, PhysicalKey.Escape);
            bool declined = !window.HvscQuestion.IsVisible && !session.HvscDownload.Running;
            Press(window, PhysicalKey.G);
            bool again = window.HvscQuestion.IsVisible;
            window.Close();
            return asked && declined && again;
        }, "the question both times, and no download before its button is pressed");

        Check("the window opens on the tune it is given, and its keys run the same commands as the terminal's", () =>
        {
            (PlayerViewModel player, MainWindow window) = Open(new StartRequest.PlayFile(tunes[0], 0));
            using PlayerSession session = player.Session;
            bool opened = player.IsPlaying && player.Song == "1 / 2" && Path.GetFileName(session.CurrentFile) == "A.sid"
                && player.Library.Entries.Count(entry => !entry.IsFolder) == 2
                && player.Library.Entries.Single(entry => entry.IsCurrent).Name == "A.sid";
            Press(window, PhysicalKey.N);
            bool subtune = player.Song == "2 / 2";
            Press(window, PhysicalKey.Space);
            bool paused = !player.IsPlaying && !session.Player.IsPlaying;
            Press(window, PhysicalKey.PageDown);
            bool next = Path.GetFileName(session.CurrentFile) == "B.sid" && player.IsPlaying
                && player.Library.Entries.Single(entry => entry.IsCurrent).Name == "B.sid";
            Press(window, PhysicalKey.A);
            bool advance = !player.AutoAdvance && !session.AutoAdvance;
            Console.WriteLine($"          {player.Status}");
            window.Close();
            return opened && subtune && paused && next && advance;
        }, "A.sid playing and marked in its folder; N, Space, PgDn and A each did their part");

        Check("the window honours local transport actions newer than media callbacks", () =>
        {
            (PlayerViewModel player, MainWindow window) = Open(new StartRequest.PlayFile(tunes[0], 1));
            using PlayerSession session = player.Session;
            bool At(string action, int expected, bool playing)
            {
                if (session.CurrentFile == tunes[expected] && player.IsPlaying == playing &&
                    session.Player.IsPlaying == playing)
                    return true;
                Console.WriteLine($"          {action}: expected {Path.GetFileName(tunes[expected])} playing={playing}, " +
                    $"got {session.CurrentFile} UI={player.IsPlaying} device={session.Player.IsPlaying} " +
                    $"pending={session.HasPendingFiles}, status={player.Status}");
                return false;
            }
            try
            {
                Action<MediaCommand>? send = null;
                player.UseMediaKeys(press => { send = press; return null; });
                foreach (Key key in new[] { Key.S, Key.Space })
                {
                    player.Play(tunes[0]);
                    if (!At($"before Next then {key}", 0, true))
                        return false;
                    send!(MediaCommand.Next);
                    // Headless KeyPressQwerty pumps the dispatcher. A due 100 ms
                    // playback tick could consume Next *before* the shortcut.
                    // Raise the real routed event synchronously, then tick below.
                    var down = new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = key };
                    window.RaiseEvent(down);
                    if (!down.Handled)
                        throw new InvalidOperationException($"Window did not handle {key} after media Next.");
                    if (!At($"Next then {key}, before tick", 0, false))
                        return false;
                    player.Tick();
                    if (!At($"Next then {key}, after tick", 0, false))
                        return false;
                    send(MediaCommand.Next);
                    player.Tick();
                    if (!At($"{key} then Next", 1, true))
                        return false;
                }
                foreach (MediaCommand command in new[] { MediaCommand.Next, MediaCommand.Pause, MediaCommand.Stop })
                {
                    send!(command);
                    window.OpenDropped([tunes[0], tunes[1]]);
                    if (!At($"{command} then drop, before tick", 0, true))
                        return false;
                    player.Tick();
                    if (!At($"{command} then drop, after tick", 0, true))
                        return false;
                    send(MediaCommand.Next);
                    player.VolumeDown();
                    player.Tick();
                    if (!At($"Next then volume after {command} and drop", 1, true))
                        return false;
                }
                return true;
            }
            finally { window.Close(); }
        }, "S, Space and drops supersede older keys. A later Next still works, including across volume changes");

        Check("the play order control preserves Stop and a local toggle cancels a pending drop", () =>
        {
            (PlayerViewModel player, MainWindow window) = Open(new StartRequest.PlayFile(tunes[0], 1));
            using PlayerSession session = player.Session;
            try
            {
                Action<MediaCommand>? send = null;
                player.UseMediaKeys(press => { send = press; return null; });
                foreach (bool cycle in new[] { true, false })
                {
                    player.Play(tunes[0]);
                    send!(MediaCommand.Stop);
                    if (cycle)
                        player.CyclePlayOrder();
                    else
                        player.PlayOrder = PlayerViewModel.PlayOrderChoices[0];
                    player.Tick();
                    if (session.CurrentFile != tunes[0] || session.Player.IsPlaying || player.IsPlaying)
                        return false;
                }
                window.OpenDropped([.. Enumerable.Range(1, 20).Select(i => Path.Combine(root, $"gone{i}.sid")), tunes[1]]);
                if (!session.HasPendingFiles)
                    return false;
                player.TogglePlay();
                player.Tick();
                return !session.HasPendingFiles && !player.IsPlaying && !session.Player.IsPlaying && session.CurrentFile == tunes[0];
            }
            finally { window.Close(); }
        }, "changing order does not lose Stop, and Play/Pause does not replay A while a drop is pending");

        Check("a file change closes the old subtune list and ignores its late selection", () =>
        {
            (PlayerViewModel player, MainWindow window) = Open(new StartRequest.PlayFile(tunes[0], 0));
            using PlayerSession session = player.Session;
            try
            {
                ListBox? songs = null;
                using var watch = Control.LoadedEvent.AddClassHandler<ListBox>((list, _) =>
                {
                    if (list.ItemsSource is IReadOnlyList<string> items && items.SequenceEqual(player.SongList()))
                        songs = list;
                });
                void PickSong()
                {
                    window.FindControl<Button>("SongButton")!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    Avalonia.Threading.Dispatcher.UIThread.RunJobs();
                }
                PickSong();
                if (songs is not { } old || !old.IsAttachedToVisualTree())
                    return false;
                player.NextFile();
                Avalonia.Threading.Dispatcher.UIThread.RunJobs();
                old.SelectedIndex = 1;
                if (old.IsAttachedToVisualTree() || session.CurrentFile != tunes[1] || session.Player.CurrentInfo.CurrentSong != 1)
                    return false;
                PickSong();
                if (songs is null || songs == old)
                    return false;
                songs.SelectedIndex = 1;
                return session.Player.CurrentInfo.CurrentSong == 2;
            }
            finally { window.Close(); }
        }, "an old popup cannot change the new tune, but a fresh popup still works");

        Check("a song change cancels a pending slider seek", () =>
        {
            (PlayerViewModel player, MainWindow window) = Open(new StartRequest.PlayFile(tunes[0], 0));
            using PlayerSession session = player.Session;
            try
            {
                player.IsScrubbing = true;
                player.NextSubtune();
                if (player.IsScrubbing)
                    return false;
                player.IsScrubbing = true;
                player.NextFile();
                return !player.IsScrubbing && session.CurrentFile == tunes[1] && !session.Player.CacheInfo.PlayingFromCache;
            }
            finally { window.Close(); }
        }, "releasing the old drag cannot seek in a different song");

        Check("startup protection offers no retry when closing the window", () =>
        {
            using var session = new PlayerSession(new SidPlayer(env.Roms), new AppConfiguration(), env.Roms, configWritable: false);
            var player = new PlayerViewModel(session, null, null);
            var window = new MainWindow(player, new StartRequest.Nothing());
            window.Show();
            player.VolumeDown();
            window.Close();
            bool warned = window.QuitQuestion.IsVisible && !window.RetrySave.IsVisible;
            window.QuitAnyway.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
            return warned && !window.IsVisible;
        }, "the window offers only stay and quit for permanent protection");

        Check("closing reports late settings damage and retry writes pending changes after repair", () =>
        {
            string? previous = Environment.GetEnvironmentVariable(AppConfigStore.ConfigDirectoryVariable);
            string dir = Directory.CreateDirectory(Path.Combine(env.Scratch, "gui-quit")).FullName;
            Environment.SetEnvironmentVariable(AppConfigStore.ConfigDirectoryVariable, dir);
            try
            {
                (PlayerViewModel player, MainWindow window) = Open(new StartRequest.Nothing());
                using PlayerSession session = player.Session;
                player.VolumeDown();
                File.WriteAllText(AppConfigStore.ConfigPath, "{broken");
                window.Close();
                bool warned = window.IsVisible && window.QuitQuestion.IsVisible && window.RetrySave.IsVisible
                    && File.ReadAllText(AppConfigStore.ConfigPath) == "{broken";
                Press(window, PhysicalKey.Escape);
                bool stayed = window.IsVisible && !window.QuitQuestion.IsVisible;
                window.Close();
                File.WriteAllText(AppConfigStore.ConfigPath, "{}");
                if (window.IsVisible)
                    window.RetrySave.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
                return warned && stayed && !window.IsVisible && AppConfigStore.Load().Config.Volume == session.Volume;
            }
            finally { Environment.SetEnvironmentVariable(AppConfigStore.ConfigDirectoryVariable, previous); }
        }, "the window waits for a decision, Escape stays and Retry saves the volume before closing");

        Check("the editors skip occupied SID addresses and a normalized no-op keeps the export, comparison and position", () =>
        {
            (PlayerViewModel player, MainWindow window) = Open(new StartRequest.Nothing());
            using PlayerSession session = player.Session;
            try
            {
                player.Run(() => session.Reopen(tunes[0], 1));
                SettingsViewModel settings = player.Settings;
                SettingRow second = settings.Rows.Single(row => row.Label == "2nd SID address");
                SettingRow third = settings.Rows.Single(row => row.Label == "3rd SID address");
                second.Next();
                settings.Apply();
                third.Next();
                if (third.Value != "$D440")
                    return false;
                third.Previous();
                if (settings.IsChanged)
                    return false;
                second.Previous();
                third.Next();
                second.Next();
                if (second.Value != "$D440" || third.Value != "$D420")
                    return false;
                settings.Revert();
                string path = Path.Combine(env.Scratch, "unchanged-export.wav");
                session.Player.StartCacheRender(TimeSpan.FromMinutes(3), path);
                if (!SpinWait.SpinUntil(() => session.Player.CacheInfo.Rendered.TotalMilliseconds >= 250, TimeSpan.FromSeconds(20)))
                    return false;
                player.SeekTo(0.125);
                var other = session.Player.Settings with { Filter6581Curve = 0.25 };
                session.CompareWith(other);
                long generation = session.RenderGeneration;
                if (session.ExportInProgress is null)
                    return false;
                settings.Edited = session.Player.Settings with { ThirdSidAddress = 0xd420 };
                settings.Apply();
                settings.Apply();
                return !settings.IsChanged && settings.Edited.ThirdSidAddress == 0
                    && session.Compared == other && session.ExportInProgress is not null
                    && session.Player.CurrentTime == TimeSpan.FromMilliseconds(125) && session.RenderGeneration == generation;
            }
            finally
            {
                session.Player.CancelCacheRender();
                window.Close();
            }
        }, "both directions skip the occupied address, repeated Apply leaves the paused 125 ms cursor and the running WAV intact");

        Check("E on the Emulation tab compares the draft and X ends it while A renders", () =>
        {
            (PlayerViewModel player, MainWindow window) = Open(new StartRequest.PlayFile(tunes[0], 0));
            using PlayerSession session = player.Session;
            Press(window, PhysicalKey.C);
            var original = session.Player.Settings;
            var draft = original with { Filter6581Curve = 0.9 };
            player.Settings.Edited = draft;
            Press(window, PhysicalKey.E);
            bool comparing = session.Compared == draft && session.Player.Settings == original && session.Player.CacheInfo.Rendering;
            Press(window, PhysicalKey.X);
            bool ended = session.Compared is null && session.Player.CacheInfo.Rendering && player.Settings.Edited == draft;
            window.Close();
            return comparing && ended;
        }, "B uses the uncommitted filter curve, A and the draft both survive X");

        Check("the comparison button can cancel a pending return to A", () =>
        {
            (PlayerViewModel player, MainWindow window) = Open(new StartRequest.Nothing());
            using PlayerSession session = player.Session;
            try
            {
                session.Reopen(tunes[0], 1);
                session.ToggleCompare();
                session.CancelCacheRender();
                TimeSpan position = session.Player.CacheInfo.Rendered + TimeSpan.FromSeconds(4);
                if (!SpinWait.SpinUntil(() =>
                    {
                        session.Poll();
                        var other = session.Player.CompareInfo;
                        return other.HeardOther && other.Rendered > position;
                    }, TimeSpan.FromSeconds(60)))
                    return false;
                session.Seek(position);
                player.ToggleCompare();
                if (!session.IsReturnPending || player.Compare != "Stay with B")
                    return false;
                player.ToggleCompare();
                return !session.IsReturnPending && session.Player.CompareInfo.HeardOther && player.Compare == "Back to A";
            }
            finally { window.Close(); }
        }, "while B plays, a second click cancels the queued return and the label changes back");

        Check("letters typed in the filter stay text, and the filter narrows the folder", () =>
        {
            (PlayerViewModel player, MainWindow window) = Open(new StartRequest.BrowseFolder(Path.GetDirectoryName(tunes[0])!));
            using PlayerSession session = player.Session;
            window.FindControl<TextBox>("FilterBox")!.Focus();
            window.KeyTextInput("b.");
            Press(window, PhysicalKey.A);
            bool filtered = player.Library.Entries.Count == 1 && player.Library.Entries[0].Name == "B.sid" && session.AutoAdvance;
            Press(window, PhysicalKey.Enter);
            Press(window, PhysicalKey.Enter);
            bool played = session.CurrentFile is string file && Path.GetFileName(file) == "B.sid";
            window.Close();
            return filtered && played;
        }, "only B.sid left, auto-advance untouched, Enter goes to the list and plays it");

        Check("dropped files play as a playlist, and the tune's memory range is worked out from its header", () =>
        {
            (PlayerViewModel player, MainWindow window) = Open(new StartRequest.Nothing());
            using PlayerSession session = player.Session;
            player.PlayDropped([tunes[1], tunes[0]]);
            bool first = Path.GetFileName(session.CurrentFile) == "B.sid" && session.Playlist.Count == 2;
            player.NextFile();
            bool second = Path.GetFileName(session.CurrentFile) == "A.sid" && session.Playlist.Count == 2;
            bool memory = player.Memory is { Start: 0x1000, End: 0x103F, Init: 0x1000, Play: 0x1003 }
                && player.Memory.Draw(32) == "..#............................."
                && player.Memory.DrawLabelled() == "...#..........................BASIC.....IO.KERNAL" && SidMe.Model.MemoryMap.Scale.IndexOf("$A000") == 30;
            Console.WriteLine($"          {player.Memory?.Describe()}  {player.Memory?.Draw(32)}");
            player.PlayDropped([Path.GetDirectoryName(tunes[0])!]);
            bool folder = session.Playlist.Count == 0 && Path.GetFileName(session.CurrentFile) == "A.sid";
            string[] parsed = [.. DroppedPaths.Parse(@"'/a b/c.sid' /d\ e.sid", windows: false), .. DroppedPaths.Parse("\"C:\\a b\\c.sid\" D:\\d.sid", windows: true)];
            window.Close();
            return first && second && memory && folder && parsed.SequenceEqual(["/a b/c.sid", "/d e.sid", @"C:\a b\c.sid", @"D:\d.sid"]);
        }, "B then A as dropped, $1000-$103F, one folder plays as a folder, quoted and escaped paths read");

        Check("reconnected playlist spellings keep one row per tune and respect the current view", () =>
        {
            foreach (string view in new[] { "filter", "selection", "folder" })
            {
                var (player, window) = Open(new StartRequest.Nothing());
                using PlayerSession session = player.Session;
                try
                {
                    string dir = Directory.CreateDirectory(Path.Combine(env.Scratch, "gui-reconnect-" + view)).FullName;
                    string b = Path.Combine(dir, "Song.sid"), alias = Path.Combine(dir, "song.sid");
                    window.OpenDropped([tunes[0], b, alias, tunes[1]]);
                    var library = player.Library;
                    if (library.Entries.Count != 4)
                        return false;
                    if (view == "filter")
                        library.Filter = "song";
                    else if (view == "selection")
                        library.Selected = library.Entries[^1];
                    else
                        library.Open(Path.GetDirectoryName(tunes[0])!);
                    var before = library.Entries;
                    var selected = library.Selected;
                    File.Copy(tunes[1], b);
                    bool separate = !File.Exists(alias);
                    if (separate)
                        File.Copy(tunes[1], alias);
                    player.NextFile();
                    player.Tick();
                    if (session.CurrentFile != b || session.Playlist.Count != (separate ? 4 : 3))
                        return false;
                    if (view == "folder")
                    {
                        if (!ReferenceEquals(before, library.Entries))
                            return false;
                        continue;
                    }
                    if (library.Entries.Count(entry => entry.IsCurrent) != 1)
                        return false;
                    if (view == "filter" && (library.Filter != "song" || library.Entries.Count != (separate ? 2 : 1)))
                        return false;
                    if (view == "selection" && (library.Selected != selected ||
                        !library.Entries.Select(entry => entry.Path).SequenceEqual(session.Playlist)))
                        return false;
                }
                finally { window.Close(); }
            }
            return true;
        }, "the visible playlist follows the queue, preserving filters, manual selections and unrelated folders");

        Check("S and Stop cancel a first drop before a tune is loaded", () =>
        {
            var (player, window) = Open(new StartRequest.Nothing());
            using PlayerSession session = player.Session;
            string[] drop = [.. Enumerable.Range(1, 60).Select(i => Path.Combine(root, $"gone{i}.sid")), tunes[0]];
            try
            {
                foreach (bool keyboard in new[] { false, true })
                {
                    window.OpenDropped(drop);
                    if (session.HasTune || !session.HasPendingFiles)
                        return false;
                    if (keyboard)
                        Press(window, PhysicalKey.S);
                    else
                        player.Stop();
                    for (int i = 0; i < 4; i++)
                        player.Tick();
                    if (session.HasPendingFiles || session.HasTune || session.Player.IsPlaying || session.DropGeneration != 0)
                        return false;
                }
                return true;
            }
            finally { window.Close(); }
        }, "a queued initial file cannot start after Stop, even on a silent device");

        Check("a rejected drop preserves the active tab and the filtered folder", () =>
        {
            (PlayerViewModel player, MainWindow window) = Open(new StartRequest.BrowseFolder(Path.GetDirectoryName(tunes[0])!));
            using PlayerSession session = player.Session;
            var tabs = window.FindControl<TabControl>("LibraryTabs")!;
            player.Library.Filter = "b.sid";
            player.Library.Selected = player.Library.Entries.Single();
            var kept = player.Library.Selected;
            tabs.SelectedIndex = 2;
            bool Unchanged() => tabs.SelectedIndex == 2 && player.Library.Filter == "b.sid"
                && player.Library.Selected == kept && player.Library.Entries.Single() == kept;
            window.OpenDropped([Directory.CreateDirectory(Path.Combine(env.Scratch, "empty-drop")).FullName]);
            bool empty = Unchanged();
            window.OpenDropped([Path.Combine(env.Scratch, "absent.sid")]);
            bool rejected = player.IsError && Unchanged();
            window.OpenDropped(tunes);
            bool accepted = tabs.SelectedIndex == 0 && player.Library.Filter.Length == 0 && session.Playlist.SequenceEqual(tunes);
            window.Close();
            return empty && rejected && accepted;
        }, "both an empty folder and a missing tune keep the view; a successful drop opens the playlist");

        Check("V marks a favourite, and one played from the list goes on through the list", () =>
        {
            (PlayerViewModel player, MainWindow window) = Open(new StartRequest.PlayFile(tunes[0], 0));
            using PlayerSession session = player.Session;
            foreach (LibraryTune tune in session.Library.Favourites.ToList())
                session.Library.ToggleFavourite(tune);
            Press(window, PhysicalKey.V);
            bool marked = player.IsFavourite && player.Library.Favourites.Count == 1 && player.Library.Recent[0].Path == Path.GetFullPath(tunes[0]);
            player.Library.Activate(player.Library.Favourites[0]);
            bool list = session.Playlist.Count == 1;
            Press(window, PhysicalKey.V);
            bool unmarked = !player.IsFavourite && player.Library.Favourites.Count == 0;
            window.Close();
            return marked && list && unmarked;
        }, "the star on and off again, the tune on top of the recent ones, the favourites as the playlist");

        Check("a favourite edit retains unchanged rows, selection and the playing mark across another writer's changes", () =>
        {
            var (_, files) = Fixtures.ShortTuneCollection(env.Scratch, "gui-star-rows", ["One.sid", "Two.sid", "Three.sid"], 1, "0:30");
            LibraryTune[] stars = [.. files.Select(file => new LibraryTune(file, Path.GetFileName(file), "Composer"))];
            var other = new UserLibrary();
            var (player, window) = Open(new StartRequest.Nothing());
            using PlayerSession session = player.Session;
            try
            {
                foreach (var tune in stars)
                    other.SetFavourite(tune, true);
                player.Play(files[2]);
                var view = player.Library;
                view.RefreshLists(files[2]);
                var before = view.Favourites;
                var playing = before[^1];
                view.SelectedFavourite = playing;
                other.SetFavourite(stars[1], false);
                view.RefreshLists(files[2]);
                if (before.Count != view.Favourites.Count + 1 || view.Favourites[^1] != playing
                    || view.Favourites[^2] != before[^3] || view.SelectedFavourite != playing || !playing.IsCurrent)
                    return false;
                other.SetFavourite(stars[0], false);
                other.SetFavourite(stars[0] with { Title = "Updated", Author = "New credit" }, true);
                view.RefreshLists(files[2]);
                if (view.SelectedFavourite != playing || view.Favourites[^2] != playing
                    || view.Favourites[^1] is not { Name: "Updated", Detail: "New credit" })
                    return false;
                other.SetFavourite(stars[2], false);
                view.RefreshLists(files[2]);
                return view.SelectedFavourite is null && view.Favourites.All(row => !row.IsCurrent);
            }
            finally
            {
                window.Close();
                foreach (var tune in stars)
                    other.SetFavourite(tune, false);
            }
        }, "one removal reuses both sides, a reorder preserves the current row and an edited credit is refreshed");

        Check("an open favourite menu keeps the action it offered across another session's edit", () =>
        {
            var (_, files) = Fixtures.ShortTuneCollection(env.Scratch, "gui-favourite-menu", ["One.sid"], 1, "0:30");
            var tune = new LibraryTune(files[0], "One", "Other session");
            var other = new UserLibrary();
            foreach (bool desired in new[] { true, false })
            {
                other.SetFavourite(tune, !desired);
                (PlayerViewModel player, MainWindow window) = Open(new StartRequest.PlayFile(tune.Path, 0));
                using PlayerSession session = player.Session;
                try
                {
                    Dispatcher.UIThread.RunJobs();
                    window.UpdateLayout();
                    var list = window.FindControl<ListBox>("FolderList")!;
                    var row = player.Library.Entries.Single(entry => entry.Path == tune.Path);
                    var target = list.ContainerFromIndex(player.Library.Entries.ToList().IndexOf(row))!;
                    MenuItem? menu = null;
                    using var watch = Control.LoadedEvent.AddClassHandler<MenuItem>((item, _) =>
                    {
                        if (item.Header is string action && action.EndsWith("favourites", StringComparison.Ordinal))
                            menu = item;
                    });
                    var point = target.TranslatePoint(new Point(18, 9), window)!.Value;
                    window.MouseMove(point);
                    window.MouseDown(point, MouseButton.Right);
                    window.MouseUp(point, MouseButton.Right);
                    Dispatcher.UIThread.RunJobs();
                    if (menu is null || menu.Header as string != (desired ? "Add to favourites" : "Remove from favourites"))
                        return false;
                    other.SetFavourite(tune, desired);
                    player.Run(() => null); // a slow refresh while the menu stays open
                    if (!menu.IsAttachedToVisualTree() || player.IsFavourite != desired ||
                        player.Library.Favourites.Any(entry => entry.Path == tune.Path) != desired)
                        return false;
                    menu.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
                    if (player.IsError || player.IsFavourite != desired || new UserLibrary().IsFavourite(tune.Path) != desired)
                        return false;
                }
                finally { window.Close(); }
            }
            return true;
        }, "Add stays added and Remove stays removed, with the star and the list in agreement");

        Check("two open players see the same star, and the folder marks only the actual file", () =>
        {
            string dir = Directory.CreateDirectory(Path.Combine(env.Scratch, "gui-library-case")).FullName;
            string upper = Path.Combine(dir, "Letter.sid"), lower = Path.Combine(dir, "letter.sid");
            File.WriteAllBytes(upper, Fixtures.SilentPsid());
            bool separate = !File.Exists(lower);
            if (separate)
                File.WriteAllBytes(lower, Fixtures.SilentPsid());
            using var session = new PlayerSession(new SidPlayer(env.Roms), new AppConfiguration(), env.Roms);
            var player = new PlayerViewModel(session, "Hello.", null);
            player.Library.ShowInFolder(lower);
            player.Library.MarkPlaying(lower);
            if (player.Library.Selected is not LibraryEntry selected || selected.Path != (separate ? lower : upper)
                || player.Library.Entries.Single(entry => entry.IsCurrent).Path != selected.Path)
                return false;
            var other = new UserLibrary();
            var tune = new LibraryTune(upper, "", "");
            if (!other.ToggleFavourite(tune))
                return false;
            player.Library.RefreshLists();
            bool shown = player.Library.Favourites.Any(entry => entry.Path == upper && entry.Name == "Letter.sid");
            other.ToggleFavourite(tune);
            player.Library.RefreshLists();
            return shown && player.Library.Favourites.All(entry => entry.Path != upper);
        }, "the exact case is selected on sensitive volumes and external favourites appear and disappear");

        r.Check("playlist details refresh in order across two collections and a filter entered during loading", () =>
            headless.Dispatch(async () =>
            {
                (string first, string[] a) = Fixtures.ShortTuneCollection(env.Scratch, "gui-playlist-a", ["Part.sid"], 1, "0:03");
                (_, string[] b) = Fixtures.ShortTuneCollection(env.Scratch, "gui-playlist-b", ["Part.sid"], 1, "0:30", _ =>
                {
                    byte[] data = Fixtures.SilentPsid(1);
                    "Second collection"u8.CopyTo(data.AsSpan(0x36));
                    return data;
                });
                using var session = new PlayerSession(new SidPlayer(env.Roms), new AppConfiguration { HvscRootFolder = first }, env.Roms);
                var player = new PlayerViewModel(session, "Hello.", null);
                LibraryViewModel library = player.Library;
                library.ShowPlaylist([a[0], b[0]]);
                library.Filter = "second";
                for (int i = 0; i < 200 && library.Entries.Count != 1; i++)
                    await Task.Delay(20);
                if (library.Entries.Count != 1 || library.Entries[0].Path != b[0] || library.Entries[0].Facts != "0:30")
                    return false;
                library.Filter = "";
                if (library.Entries[0].Path != a[0] || library.Entries[0].Facts != "0:03")
                    return false;
                string database = Path.Combine(first, "DOCUMENTS", "Songlengths.md5");
                File.WriteAllText(database, File.ReadAllText(database).Replace("0:03", "0:08", StringComparison.Ordinal));
                File.SetLastWriteTimeUtc(database, DateTime.UtcNow.AddSeconds(3));
                player.SetHvscRoot(first);
                for (int i = 0; i < 200 && library.Entries[0].Facts != "0:08"; i++)
                    await Task.Delay(20);
                return library.Entries.Count == 2 && library.Entries[0].Facts == "0:08" && library.Entries[1].Facts == "0:30";
            }, CancellationToken.None).GetAwaiter().GetResult(),
            "a late author matches the filter, both Part.sid rows keep their own duration and rescanning refreshes the playlist");

        Check("a play order that needs a collection is refused without one, and the list shows the one that holds", () =>
        {
            using var session = new PlayerSession(new SidPlayer(env.Roms), new AppConfiguration { HvscRootFolder = null }, env.Roms);
            var player = new PlayerViewModel(session, "Hello.", null);
            int told = 0;
            player.PropertyChanged += (_, e) => told += e.PropertyName == nameof(player.PlayOrder) ? 1 : 0;
            player.PlayOrder = PlayerViewModel.PlayOrderChoices.Single(choice => choice.Order == PlayOrders.ShuffleHvsc);
            Console.WriteLine($"          {player.Status}");
            return session.HvscSongLengthsPath is null && session.Search is null
                && session.Config.PlayOrder == PlayOrders.Folder && player.PlayOrder.Order == PlayOrders.Folder && told > 0;
        }, "still the folder order, and the list told to show it");

        Check("the position and render bars use the exact duration of a short effect", () =>
        {
            using var session = new PlayerSession(new SidPlayer(env.Roms),
                new AppConfiguration { AutoAdvance = false, HvscRootFolder = null }, env.Roms);
            var player = new PlayerViewModel(session, "Hello.", null);
            var window = new MainWindow(player, new StartRequest.Nothing());
            window.Show();
            try
            {
                var slider = window.FindControl<Slider>("PositionSlider")!;
                foreach (int ms in new[] { 1, 50, 250, 999, 1000 })
                {
                    var (_, files) = Fixtures.ShortTuneCollection(env.Scratch, $"short-{ms}", ["A.sid"], 1,
                        $"0:{ms / 1000:00}.{ms % 1000:000}");
                    player.Run(() => session.Reopen(files[0], 1));
                    if (!Fixtures.WaitWhileRendering(session.Player, TimeSpan.FromSeconds(30)).Complete)
                        return false;
                    player.Run(() => null);
                    if (slider.Maximum != ms / 1000.0 || player.Rendered != slider.Maximum)
                        return false;
                    if (ms == 250)
                    {
                        player.SeekTo(slider.Maximum / 2);
                        if (session.Player.CurrentTime.TotalMilliseconds != 125 || player.Time != "00:00.125 / 00:00.250"
                            || player.SongList()[0] != "1   0.25 s")
                            return false;
                    }
                }
                string unknown = Path.Combine(env.Scratch, "unknown-duration.sid");
                File.WriteAllBytes(unknown, Fixtures.SilentPsid());
                player.Run(() => session.Reopen(unknown, 1));
                return session.CurrentSongLength is null && slider.Maximum == 180;
            }
            finally { window.Close(); }
        }, "1–1000 ms, 125 ms at the midpoint of 250 ms, the normal fallback when duration is unknown");

        Check("the volume, play order and position controls reach the session, and its changes reach them", () =>
        {
            (PlayerViewModel player, MainWindow window) = Open(new StartRequest.PlayFile(tunes[0], 0));
            using PlayerSession session = player.Session;
            player.Volume = 60;
            bool down = Math.Abs(session.Volume - 0.6f) < 0.001 && player.Volume == 60;
            session.AdjustVolume(+2);
            player.PlayOrder = PlayerViewModel.PlayOrderChoices[2];
            bool order = session.Config.PlayOrder == PlayOrders.ShuffleFolder && player.Volume == 70;
            Fixtures.WaitWhileRendering(session.Player, TimeSpan.FromSeconds(60));
            player.SeekTo(20);
            double at = session.Player.CurrentTime.TotalSeconds;
            Console.WriteLine($"          volume {player.Volume} %, {session.Config.PlayOrder}, sought to {at:0.0} s, length {player.Length:0} s");
            window.Close();
            return down && order && player.PlaysFromCache && at is >= 19.5 and < 22 && player.Length == 30;
        }, "60 % and then 70 %, shuffled folder, about 20 s into the 30 s song, from the cache");

        Check("the playing row uses the loaded identity even when a folder batch arrives late", () =>
        {
            var (collection, files) = Fixtures.ShortTuneCollection(env.Scratch, "gui-swapped", ["Alpha.sid", "Beta.sid"], 2, "0:01");
            string docs = Path.Combine(collection, "DOCUMENTS");
            string database = Path.Combine(docs, "Songlengths.md5");
            string text = File.ReadAllText(database);
            int last = text.LastIndexOf("0:01 0:01", StringComparison.Ordinal);
            File.WriteAllText(database, text[..last] + "0:02 0:03\n");
            File.WriteAllText(Path.Combine(docs, "STIL.txt"), "/MUSICIANS/T/Beta.sid\nCOMMENT: Only Beta has this entry.\n\n");
            byte[] alpha = File.ReadAllBytes(files[0]);
            File.WriteAllBytes(files[0], File.ReadAllBytes(files[1]));
            File.WriteAllBytes(files[1], alpha);

            using var session = new PlayerSession(new SidPlayer(env.Roms),
                new AppConfiguration { HvscRootFolder = collection, AutoAdvance = true, Volume = 0 }, env.Roms);
            var player = new PlayerViewModel(session, "Hello.", null);
            LibraryViewModel library = player.Library;
            library.Open(Path.GetDirectoryName(files[0])!);
            LibraryEntry first = library.Entries.Single(entry => entry.Path == files[0]);
            LibraryEntry second = library.Entries.Single(entry => entry.Path == files[1]);
            library.Activate(first); // before the posted folder results can run
            player.Stop();
            if (!SpinWait.SpinUntil(() =>
                {
                    Dispatcher.UIThread.RunJobs();
                    return second.Facts.Length > 0;
                }, TimeSpan.FromSeconds(10)) || !first.IsCurrent || first.Facts != "0:02  2 songs  STIL")
                return false;
            player.NextSubtune();
            if (session.CurrentSongLength != TimeSpan.FromSeconds(3) || first.Facts != "0:02  2 songs  STIL")
                return false;
            player.NextFile();
            if (!second.IsCurrent || second.Facts != "0:01  2 songs")
                return false;

            // Repeat in a fresh list and move off Alpha before the very
            // first folder batch arrives. The third row signals its arrival.
            string folder = Path.GetDirectoryName(files[0])!;
            File.WriteAllBytes(Path.Combine(folder, "Third.sid"), Fixtures.SilentPsid(3));
            library.Open(folder);
            first = library.Entries.Single(entry => entry.Path == files[0]);
            second = library.Entries.Single(entry => entry.Path == files[1]);
            LibraryEntry third = library.Entries.Single(entry => entry.Name == "Third.sid");
            library.Activate(first);
            player.NextFile();
            player.Stop();
            if (!SpinWait.SpinUntil(() =>
                {
                    Dispatcher.UIThread.RunJobs();
                    return third.Facts.Length > 0;
                }, TimeSpan.FromSeconds(10)) || first.IsCurrent || !second.IsCurrent ||
                first.Facts != "0:02  2 songs  STIL" || second.Facts != "0:01  2 songs")
                return false;

            string[] copies = [Path.Combine(env.Scratch, "First-copy.sid"), Path.Combine(env.Scratch, "Second-copy.sid")];
            File.Copy(files[1], copies[0]);
            File.Copy(files[0], copies[1]);
            if (!player.PlayDropped(copies))
                return false;
            player.Stop();
            library.ShowPlaylist(copies);
            for (int song = 1; song <= 2; song++)
            {
                if (!Fixtures.WaitWhileRendering(session.Player, TimeSpan.FromSeconds(30)).Complete)
                    return false;
                player.SeekTo(.975);
                if (!session.Player.IsPlaying)
                    player.TogglePlay();
                if (!SpinWait.SpinUntil(() => !session.Player.IsPlaying, TimeSpan.FromSeconds(5)))
                    return false;
                player.Tick();
            }
            Dispatcher.UIThread.RunJobs();
            return session.CurrentFile == copies[1] && library.Entries[1].IsCurrent &&
                library.Entries[1].Facts == "0:02  2 songs  STIL";
        }, "click and PgDn correct swapped rows, a subtune keeps the start duration and auto-advance identifies an external copy");

        r.Check("switching collections preserves the Files folder and replaces the search results", () =>
            headless.Dispatch(async () =>
            {
                string outside = Directory.CreateDirectory(Path.Combine(env.Scratch, "gui-files")).FullName;
                (string other, string[] replacement) = Fixtures.ShortTuneCollection(env.Scratch, "gui-other", ["New.sid"], 1, "0:20");
                using var session = new PlayerSession(new SidPlayer(env.Roms), new AppConfiguration { HvscRootFolder = root }, env.Roms);
                var player = new PlayerViewModel(session, "Hello.", null);
                LibraryViewModel library = player.Library;
                library.Open(outside);
                library.Show(hvsc: true);
                library.Open(Path.GetDirectoryName(tunes[0])!);
                library.Query = "musicians";
                for (int i = 0; i < 100 && library.Found.Count != 2; i++)
                    await Task.Delay(20);
                if (!library.IsHvsc || library.Found.Count != 2)
                    return false;
                // Start another request for A immediately before choosing B.
                library.Query = "musicians t";
                player.SetHvscRoot(other);
                bool selected = library.IsHvsc && library.Folder == other && library.PathText == "/"
                    && session.Config.FilesFolder == outside && library.Found.All(e => e.Path == replacement[0]);
                for (int i = 0; i < 100 && library.Found.Count == 0; i++)
                    await Task.Delay(20);
                bool fresh = library.Found.Count == 1 && library.Found[0].Path == replacement[0];
                player.SetHvscRoot("");
                return selected && fresh && library.IsFiles && library.Folder == outside && library.Found.Count == 0;
            }, CancellationToken.None).GetAwaiter().GetResult(),
            "B opens in the HVSC view, even late results from A stay out and clearing the root returns to Files");

        r.Check("the browser's two views keep their folders, and a tune in the collection shows its length in both", () =>
            headless.Dispatch(async () =>
            {
                string outside = Path.Combine(env.Scratch, "outside");
                Directory.CreateDirectory(outside);
                File.Copy(tunes[0], Path.Combine(outside, "Copy.sid"), overwrite: true);
                (PlayerViewModel player, MainWindow window) = Open(new StartRequest.PlayFile(tunes[0], 0));
                using PlayerSession session = player.Session;
                LibraryViewModel library = player.Library;

                async Task<string> Facts(string name)
                {
                    LibraryEntry? entry = null;
                    for (int i = 0; i < 100 && string.IsNullOrEmpty(entry?.Facts); i++)
                    {
                        await Task.Delay(20);
                        entry = library.Entries.FirstOrDefault(e => e.Name == name);
                    }
                    return entry?.Facts ?? "none";
                }

                string files = await Facts("A.sid");
                library.PathText = outside;
                library.OpenTyped();
                string copy = await Facts("Copy.sid");
                Press(window, PhysicalKey.G);
                bool inside = library.IsHvsc && library.PathText == "/MUSICIANS/T";
                string hvsc = await Facts("A.sid");
                library.Up();
                library.Up();
                library.Up();
                bool top = library.IsHvsc && library.PathText == "/";
                library.PathText = "/MUSICIANS";
                library.OpenTyped();
                bool typed = library.PathText == "/MUSICIANS";
                Press(window, PhysicalKey.G);
                bool back = library.IsFiles && library.PathText == outside;
                Press(window, PhysicalKey.G);
                bool kept = library.PathText == "/MUSICIANS";
                Console.WriteLine($"          files '{files}', copy outside '{copy}', HVSC '{hvsc}'; {(inside, top, typed, back, kept)}");
                window.Close();
                return files == "0:30  2 songs" && copy == "2 songs" && hvsc == files && inside && top && typed && back && kept;
            }, CancellationToken.None).GetAwaiter().GetResult(),
            "0:30 inside the collection from either view, no length outside; G returns to where each view was");

        Check("the folder list keeps its place: Backspace lands on the folder left, and J finds the playing tune again", () =>
        {
            (PlayerViewModel player, MainWindow window) = Open(new StartRequest.PlayFile(tunes[1], 0));
            using PlayerSession session = player.Session;
            LibraryViewModel library = player.Library;
            ListBox list = window.FindControl<ListBox>("FolderList")!;
            void Settle() => Avalonia.Threading.Dispatcher.UIThread.RunJobs();
            string On() => (window.FocusManager?.GetFocusedElement() as ListBoxItem)?.DataContext is LibraryEntry entry ? entry.Name : "nothing";

            Settle();
            bool start = library.Selected?.Name == "B.sid";
            Press(window, PhysicalKey.J);
            Settle();
            string playing = On();
            Press(window, PhysicalKey.Backspace);
            Settle();
            string left = On();
            Press(window, PhysicalKey.Enter);
            Settle();
            string back = On();
            library.Filter = "A.sid";
            window.FindControl<TextBox>("FilterBox")!.Focus();
            Press(window, PhysicalKey.Escape);
            Settle();
            bool cleared = library.Filter.Length == 0 && library.Entries.Count == 2 && list.IsKeyboardFocusWithin;
            library.Selected = library.Entries.Single(entry => entry.IsCurrent);
            player.PreviousFile();
            bool follows = library.Selected?.Name == "A.sid";
            Console.WriteLine($"          start {start}, J on {playing}, Backspace on {left}, Enter on {back}, cleared {cleared}, follows {follows}");
            window.Close();
            return start && playing == "B.sid" && left == "T" && back == "B.sid" && cleared && follows;
        }, "the keys stay in the list: B.sid, its folder T, B.sid; Escape clears the filter; the choice goes along with the player");

        Check("any tune becomes a favourite without playing it, the songs are listed with lengths, and the window keeps its size", () =>
        {
            (PlayerViewModel player, MainWindow window) = Open(new StartRequest.PlayFile(tunes[0], 0));
            using PlayerSession session = player.Session;
            player.SetFavourite(tunes[1], true);
            bool favourite = session.Library.IsFavourite(tunes[1]) && Path.GetFileName(session.CurrentFile) == "A.sid";
            player.SetFavourite(tunes[1], false);
            bool songs = player.SongList().SequenceEqual(["1   0:30", "2   0:30"]);
            player.SelectSubtune(2);
            bool picked = player.Song == "2 / 2" && window.Title == player.WindowTitle && window.Title!.EndsWith("SidMe", StringComparison.Ordinal);
            window.Width = 1200;
            window.Height = 800;
            Avalonia.Threading.Dispatcher.UIThread.RunJobs();
            window.Close();
            bool size = session.Config is { WindowWidth: 1200, WindowHeight: 800, LibraryWidth: > 200, WindowMaximized: false };
            Console.WriteLine($"          {(favourite, songs, picked, size)} {session.Config.WindowWidth} x {session.Config.WindowHeight}, library {session.Config.LibraryWidth}");
            return favourite && !session.Library.IsFavourite(tunes[1]) && songs && picked && size;
        }, "marked and unmarked while A.sid plays, 0:30 for both songs, the second picked, 1200 x 800 kept");

        Check("the voice buttons mute and bring back, and the next tune has all voices", () =>
        {
            (PlayerViewModel player, MainWindow window) = Open(new StartRequest.PlayFile(tunes[0], 0));
            using PlayerSession session = player.Session;
            bool four = player.Voices.Count == 4 && player.Voices.All(voice => voice.IsOn);
            player.ToggleVoice(player.Voices[1].Voice);
            bool muted = !player.Voices[1].IsOn && player.AnyMuted && player.State.Contains("muted: voice 2", StringComparison.Ordinal);
            player.SoloVoice(player.Voices[0].Voice);
            bool solo = player.Voices[0].IsOn && player.Voices.Count(voice => voice.IsOn) == 1;
            Press(window, PhysicalKey.N);
            bool kept = player.Voices.Count(voice => voice.IsOn) == 1;
            Press(window, PhysicalKey.U);
            bool all = !player.AnyMuted;
            player.ToggleVoice(player.Voices[2].Voice);
            Press(window, PhysicalKey.PageDown);
            bool fresh = player.Voices.All(voice => voice.IsOn);
            Console.WriteLine($"          {(four, muted, solo, kept, all, fresh)}");
            window.Close();
            return four && muted && solo && kept && all && fresh;
        }, "one muted, one alone, kept by the next subtune, U and the next file turn all on");

        Check("emulation settings change nothing before Apply, and Revert takes them back", () =>
        {
            (PlayerViewModel player, MainWindow window) = Open(new StartRequest.Nothing());
            using PlayerSession session = player.Session;
            SettingsViewModel settings = player.Settings;
            settings.Rows[0].Next();
            bool pending = settings.IsChanged && session.Player.Settings.EmulationEngine == 0;
            settings.Revert();
            bool reverted = !settings.IsChanged;
            settings.Rows[0].Next();
            settings.Apply();
            window.Close();
            return settings.Rows.Count == ConfigOptions.All.Count && pending && reverted
                && !settings.IsChanged && session.Player.Settings.EmulationEngine == 1;
        }, "one row per option; pending, reverted, then applied");

        r.Check("the HVSC search finds a tune by its words and plays it", () =>
            headless.Dispatch(async () =>
            {
                (PlayerViewModel player, MainWindow window) = Open(new StartRequest.Nothing());
                using PlayerSession session = player.Session;
                player.Library.Query = "b";
                for (int i = 0; i < 100 && player.Library.Found.Count == 0; i++)
                    await Task.Delay(50);
                Console.WriteLine($"          {player.Library.Hits}: {string.Join(", ", player.Library.Found.Select(entry => entry.Name + " " + Path.GetFileName(entry.Path)))}");
                LibraryEntry? hit = player.Library.Found.FirstOrDefault(entry => Path.GetFileName(entry.Path) == "B.sid");
                if (hit is not null)
                    player.Library.Activate(hit);
                window.Close();
                return hit is not null && Path.GetFileName(session.CurrentFile) == "B.sid";
            }, CancellationToken.None).GetAwaiter().GetResult(), "B.sid found through Songlengths.md5 and loaded");
    }
}
