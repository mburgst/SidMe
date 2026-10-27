using System.Runtime.InteropServices;
using System.Text.Json;
using SidFpNet10Player.App;
using SidFpNet10Player.Checks.Harness;
using SidFpNet10Player.Config;
using SidFpNet10Player.Hvsc;
using SidFpNet10Player.Interop;
using SidFpNet10Player.Model;
using SidFpNet10Player.Text;
using SidFpNet10Player.Tui;

namespace SidFpNet10Player.Checks.Sections;

/// <summary>The app logic that needs no console: naming, messages, pickers, the session.</summary>
internal static class AppChecks
{
    public static void RunAppLogic(CheckRunner r, TestEnv env)
    {
        if (!r.Section("App logic", Needs.None))
            return;

        r.Check("a cache file name falls back to the tune name when the MD5 is the '-' sentinel", () =>
        {
            // The interop layer turns an empty native string into "-", so a test for
            // emptiness never fired and every tune without an MD5 shared one cache file.
            string folder = Path.Combine(Path.GetTempPath(), "cache");
            SidTuneInfo noMd5 = SidTuneInfo.Empty with { CurrentSong = 2 };
            SidTuneInfo withMd5 = SidTuneInfo.Empty with { Md5 = "0123456789abcdef0123456789abcdef", CurrentSong = 0 };
            return CacheFiles.WavPathFor("/music/Some Tune.sid", noMd5, folder) == Path.Combine(folder, "Some Tune_song2.wav")
                && CacheFiles.WavPathFor("/music/Some Tune.sid", withMd5, folder) == Path.Combine(folder, "0123456789abcdef0123456789abcdef_song1.wav")
                && !SongLengthDatabase.IsMd5("-") && !SongLengthDatabase.IsMd5("");
        }, "the file name stands in for the '-' sentinel, a real hash is used as is, subtune 0 counts as 1");

        r.Check("a render that ends on its own is reported once, naming the WAV when there is one", () =>
        {
            AudioCacheInfo rendering = AudioCacheInfo.Empty with { Enabled = true, Rendering = true };
            var watcher = new CacheRenderWatcher();

            watcher.Reset(rendering);
            string? memory = watcher.Observe(rendering with { Rendering = false, Complete = true }, out Exception? e1);
            string? again = watcher.Observe(rendering with { Rendering = false, Complete = true }, out _);

            watcher.Reset(rendering with { WavPath = "/tmp/x.wav" });
            string? wav = watcher.Observe(rendering with { Rendering = false, Complete = true, WavPath = "/tmp/x.wav" }, out _);

            watcher.Reset(rendering);
            string? failed = watcher.Observe(rendering with { Rendering = false, LastResult = -96, LastError = "disk full" }, out Exception? e2);

            watcher.Reset(rendering);
            string? cancelled = watcher.Observe(rendering with { Rendering = false, LastResult = 1 }, out _);

            // Exporting a cache that is already complete keeps it complete whatever
            // happens to the file, so a failed or cancelled export must not read as written.
            watcher.Reset(rendering with { Complete = true });
            string? exportFailed = watcher.Observe(rendering with { Rendering = false, Complete = true, LastResult = -96, LastError = "disk full" }, out Exception? e3);
            watcher.Reset(rendering with { Complete = true });
            string? exportCancelled = watcher.Observe(rendering with { Rendering = false, Complete = true, LastResult = 1 }, out _);

            return memory is not null && memory.StartsWith("PCM/WAV render complete", StringComparison.Ordinal) && e1 is null
                && again is null
                && wav is not null && wav.StartsWith("WAV written: /tmp/x.wav", StringComparison.Ordinal)
                && failed is null && e2?.Message == "disk full"
                && cancelled == "PCM/WAV render cancelled."
                && exportFailed is null && e3?.Message == "disk full"
                && exportCancelled == "PCM/WAV render cancelled.";
        }, "complete, complete-with-WAV, failed and cancelled each produce their message once, exports of a complete cache included");

        r.Check("dialog text wraps at spaces, splits words longer than a line, and expands tabs", () =>
        {
            List<string> wrapped = SidFpNet10Player.Tui.TextDialog.WrapLines(["alpha beta gamma", "", "x\tyyyyyyyyyyyy", "a\tb"], 11);
            return wrapped.SequenceEqual(["alpha beta", "gamma", "", "x", "yyyyyyyyyyy", "y", "a    b"]);
        }, "[alpha beta] [gamma] [] [x] [yyyyyyyyyyy] [y] [a    b]: a tab is four spaces");

        r.Check("the SID and folder pickers keep their different keys", () =>
        {
            var sid = FileBrowser.BrowseMode.Sid();
            var folder = FileBrowser.BrowseMode.Folder("t", allowClear: true);
            var noClear = FileBrowser.BrowseMode.Folder("t", allowClear: false);
            string here = Path.GetTempPath();
            var dir = new FileBrowser.Entry(FileBrowser.EntryKind.Directory, "d", Path.Combine(here, "d"));
            var notice = new FileBrowser.Entry(FileBrowser.EntryKind.Notice, "<cannot read>", here);
            var ok = new FileBrowser.Entry(FileBrowser.EntryKind.UseCurrent, "use", here);
            var clear = new FileBrowser.Entry(FileBrowser.EntryKind.Clear, "clear", string.Empty);

            static FileBrowser.BrowseAction A(ConsoleKey k, FileBrowser.Entry e, FileBrowser.BrowseMode m, string c) => FileBrowser.Activate(k, e, m, c);
            var stay = new FileBrowser.BrowseAction(FileBrowser.ActionKind.Stay);

            return A(ConsoleKey.Spacebar, dir, sid, here) == stay
                && A(ConsoleKey.S, dir, sid, here) == stay
                && A(ConsoleKey.C, dir, sid, here) == stay
                && A(ConsoleKey.C, dir, noClear, here) == stay
                && A(ConsoleKey.C, dir, folder, here) == new FileBrowser.BrowseAction(FileBrowser.ActionKind.Return, string.Empty)
                && A(ConsoleKey.Enter, dir, folder, here) == new FileBrowser.BrowseAction(FileBrowser.ActionKind.Navigate, dir.Path)
                && A(ConsoleKey.Spacebar, dir, folder, here) == new FileBrowser.BrowseAction(FileBrowser.ActionKind.Return, dir.Path)
                && A(ConsoleKey.Enter, ok, folder, here) == new FileBrowser.BrowseAction(FileBrowser.ActionKind.Return, here)
                && A(ConsoleKey.Enter, clear, folder, here) == new FileBrowser.BrowseAction(FileBrowser.ActionKind.Return, string.Empty)
                && A(ConsoleKey.Spacebar, notice, folder, here) == stay
                && A(ConsoleKey.Enter, notice, sid, here) == stay
                && A(ConsoleKey.Escape, dir, sid, here) == new FileBrowser.BrowseAction(FileBrowser.ActionKind.Return, null);
        }, "Space, S and C only in folder mode (C only when clearing is allowed); an unreadable-folder notice does nothing");

        r.Check("the SID browser lists .sid files in any letter case", () =>
        {
            // Two exact-case globs missed "Tune.Sid" on case-sensitive file systems.
            string dir = Directory.CreateTempSubdirectory("sidfp-browse-").FullName;
            try
            {
                foreach (string name in new[] { "a.sid", "b.SID", "c.Sid", "d.txt" })
                    File.WriteAllBytes(Path.Combine(dir, name), []);

                var listed = FileBrowser.BuildEntries(dir, FileBrowser.BrowseMode.Sid())
                    .Where(e => e.Kind == FileBrowser.EntryKind.Sid)
                    .Select(e => e.Text)
                    .ToList();
                return listed.SequenceEqual(["a.sid", "b.SID", "c.Sid"]);
            }
            finally
            {
                try { Directory.Delete(dir, recursive: true); } catch { /* best effort */ }
            }
        }, "a.sid, b.SID and c.Sid are listed once each, d.txt is not");

        r.Check("ROMs are found in any letter case, in priority order, and only at their exact size", () =>
        {
            // The old list probed exact spellings, so "Kernal.bin" was missed on Linux.
            string dir = Path.Combine(env.Scratch, "roms");
            Directory.CreateDirectory(dir);
            File.WriteAllBytes(Path.Combine(dir, "Kernal.bin"), new byte[8192]);
            File.WriteAllBytes(Path.Combine(dir, "KERNAL-901227-03.BIN"), Enumerable.Repeat((byte)1, 8192).ToArray());
            File.WriteAllBytes(Path.Combine(dir, "basic.ROM"), new byte[8191]);
            File.WriteAllBytes(Path.Combine(dir, "Chargen"), new byte[4096]);

            RomSet set = RomLocator.Locate(dir);
            bool ok = set.Kernal is { Length: 8192 } kernal && kernal[0] == 1   // the higher-priority name wins
                && set.Basic is null                                            // one byte short is not a ROM
                && set.Chargen is { Length: 4096 }
                && set.SourceDirectory == dir;

            // Where names differ only by case they are two files. A bad copy must not
            // hide the good one, whichever the directory lists first.
            if (ok && !OperatingSystem.IsWindows() && !OperatingSystem.IsMacOS())
            {
                string dupes = Path.Combine(env.Scratch, "roms-case");
                Directory.CreateDirectory(dupes);
                File.WriteAllBytes(Path.Combine(dupes, "kernal.bin"), new byte[8191]);
                File.WriteAllBytes(Path.Combine(dupes, "KERNAL.BIN"), Enumerable.Repeat((byte)2, 8192).ToArray());
                ok = RomLocator.Locate(dupes).Kernal is { Length: 8192 } good && good[0] == 2;
            }
            return ok;
        }, "KERNAL-901227-03.BIN beats Kernal.bin, an 8191-byte basic is ignored, Chargen is found");

        r.Check("the browser starts in the first folder that exists", () =>
        {
            string temp = Path.GetTempPath();
            return Paths.FirstExistingDirectory(null, "  ", Path.Combine(temp, "no-such-dir-" + Environment.ProcessId), temp) == temp
                && Paths.FirstExistingDirectory() == Environment.CurrentDirectory;
        }, "blank and missing candidates are skipped, and the current directory is the last resort");

        r.Check("every key hint and config note fits its width, and every hint still ends with Q quit", () =>
        {
            // The old short hint was 84 characters, so at 80 columns it ended in a
            // bare "Q"; the config notes ran to 118 and lost their endings.
            string[] hints = MainScreen.KeyHints;
            string[] notes = [ConfigScreen.HelpLine, ConfigScreen.ReloadNote, ConfigScreen.SidLiteNote, ConfigScreen.ReSidFpNote, ConfigScreen.DefaultsNote];
            foreach (string text in hints.Concat(notes))
                Console.WriteLine($"          {text.Length,3}  {text}");

            return hints.Zip(hints.Skip(1)).All(pair => pair.First.Length > pair.Second.Length)
                && hints.All(hint => hint.EndsWith("Q quit", StringComparison.Ordinal))
                && hints[^1].Length <= 79
                && notes.All(note => note.Length <= 79);
        }, "hints widest first, each ending in \"Q quit\", the narrowest and every note at most 79 characters");

        r.Check("text is measured in terminal columns, so a row of wide characters cannot wrap", () =>
            TextColumns.Width("abc") == 3 && TextColumns.Width("日本語") == 6
            && TextColumns.Width("e\u0301") == 1 && TextColumns.Width("\U0001F3B5") == 2
            && TextColumns.Clip("日本語abc", 5) == "日本"
            && TextColumns.Clip("ab\U0001F3B5cd", 3) == "ab"
            && TextColumns.Clip("abc", 10) == "abc"
            && TextColumns.Width("a­b") == 3
            && TextDialog.WrapLines(["日本語 日本語 日本語 日本語"], 10).All(line => TextColumns.Width(line) <= 10),
            "wide characters count two, combining marks none, and neither clipping nor wrapping exceeds the width or splits a pair");

        r.Check("dim text stays visible on 8-colour terminals", () =>
            // .NET maps DarkGray to colour 8 modulo the terminal's colour count, so
            // where that is 8 it came out black on black.
            ConsoleTheme.ResolveDim("xterm", isWindows: false) == ConsoleColor.Gray
            && ConsoleTheme.ResolveDim("screen", isWindows: false) == ConsoleColor.Gray
            && ConsoleTheme.ResolveDim(null, isWindows: false) == ConsoleColor.Gray
            && ConsoleTheme.ResolveDim("xterm-256color", isWindows: false) == ConsoleColor.DarkGray
            && ConsoleTheme.ResolveDim("tmux-256color", isWindows: false) == ConsoleColor.DarkGray
            && ConsoleTheme.ResolveDim("xterm", isWindows: true) == ConsoleColor.DarkGray,
            "Gray for xterm, screen and an unset TERM; DarkGray for 256-colour terminals and on Windows");

        r.Check("a path pasted with shell quoting can be unquoted", () =>
            FileBrowser.ShellUnquote("'/home/u/My Music/x.sid'", isWindows: false) == "/home/u/My Music/x.sid"
            && FileBrowser.ShellUnquote("'/home/u/it'\\''s.sid'", isWindows: false) == "/home/u/it's.sid"
            && FileBrowser.ShellUnquote("/home/u/My\\ Music/x.sid", isWindows: false) == "/home/u/My Music/x.sid"
            && FileBrowser.ShellUnquote("\"C:\\Music\\x.sid\"", isWindows: true) == "C:\\Music\\x.sid"
            && FileBrowser.ShellUnquote("C:\\Music\\x.sid", isWindows: true) is null
            && FileBrowser.ShellUnquote("/plain/path.sid", isWindows: false) is null,
            "single quotes (with '\\'' inside), double quotes and backslash escapes, but no unescaping of Windows paths");

        r.Check("the Time row shows the HVSC length after the clock when there is one", () =>
            MainScreen.TimeText(TimeSpan.FromSeconds(83.45), TimeSpan.FromSeconds(225.594)) == "01:23.4 / 03:45.5"
            && MainScreen.TimeText(TimeSpan.FromSeconds(5), null) == "00:05.0",
            "\"01:23.4 / 03:45.5\" with a length, \"00:05.0\" without");

        r.Check("a typed path opens a folder in the SID picker, and one that is not accepted is named", () =>
        {
            // Both used to fall back to the listing without a word.
            string dir = Directory.CreateTempSubdirectory("sidfp-typed-").FullName;
            try
            {
                string tune = Path.Combine(dir, "a.sid");
                File.WriteAllBytes(tune, []);
                string missing = Path.Combine(dir, "nope.sid");
                var sid = FileBrowser.BrowseMode.Sid();
                var folder = FileBrowser.BrowseMode.Folder("t", allowClear: false);

                var fileInSid = FileBrowser.Typed(tune, sid);
                var dirInSid = FileBrowser.Typed(dir, sid);
                var dirInFolder = FileBrowser.Typed(dir, folder);
                var missingInSid = FileBrowser.Typed(missing, sid);
                var fileInFolder = FileBrowser.Typed(tune, folder);

                return fileInSid == (new FileBrowser.BrowseAction(FileBrowser.ActionKind.Return, tune), null)
                    && dirInSid == (new FileBrowser.BrowseAction(FileBrowser.ActionKind.Navigate, dir), null)
                    && dirInFolder == (new FileBrowser.BrowseAction(FileBrowser.ActionKind.Return, dir), null)
                    && missingInSid == (new FileBrowser.BrowseAction(FileBrowser.ActionKind.Stay), $"Not found: {missing}")
                    && fileInFolder == (new FileBrowser.BrowseAction(FileBrowser.ActionKind.Stay), $"That is a file, not a folder: {tune}");
            }
            finally
            {
                try { Directory.Delete(dir, recursive: true); } catch { /* best effort */ }
            }
        }, "a file loads, a folder opens in the SID picker and is picked in folder mode, the rest say why");
    }

    public static void RunPlayerSession(CheckRunner r, TestEnv env)
    {
        if (!r.Section("Player session", Needs.Player))
            return;

        r.Check("changing subtune or settings starts a fresh prerender, as loading does", () =>
        {
            // The bridge discards the cache on both. Only a load restarted it, so right
            // after N, P or C, cache mode and seeking failed on a cache that had been ready.
            using var session = new PlayerSession(new SidPlayer(env.Roms), new AppConfiguration(), env.Roms);
            session.LoadTune(env.TunePath);
            bool afterLoad = session.Player.CacheInfo.Enabled;

            session.StepSubtune(+1);
            bool afterSubtune = session.Player.CacheInfo.Enabled;

            session.ApplySettings(session.Player.Settings with { DigiBoost = !session.Player.Settings.DigiBoost });
            bool afterSettings = session.Player.CacheInfo.Enabled;

            session.Player.CancelCacheRender();
            return afterLoad && afterSubtune && afterSettings;
        }, "the cache reports enabled after a load, a subtune change and a settings change");

        r.Check("only commands that start, replace or cancel a render move the render generation", () =>
        {
            // The loop re-baselines its render watcher when this moves. Moving it for
            // every command swallowed a render that finished while a dialog was open.
            using var session = new PlayerSession(new SidPlayer(env.Roms), new AppConfiguration(), env.Roms);
            long g0 = session.RenderGeneration;
            session.LoadTune(env.TunePath);
            long g1 = session.RenderGeneration;
            session.TogglePlay();
            session.AdjustVolume(+1);
            session.ReprobeRoms();
            session.ApplySettings(null);
            long g2 = session.RenderGeneration;
            session.StepSubtune(+1);
            long g3 = session.RenderGeneration;
            bool running = session.Player.CacheInfo.Rendering;
            session.CancelRender();
            long g4 = session.RenderGeneration;
            string idle = session.CancelRender();
            long g5 = session.RenderGeneration;
            return g1 > g0 && g2 == g1 && g3 > g2
                && (running ? g4 > g3 : g4 == g3) && g5 == g4
                && idle == "No PCM cache render is running.";
        }, "load, subtune and a real cancel move it; play/pause, volume, ROM probe, an unchanged config and X with nothing running do not");

        r.Check("a failed settings save is reported without claiming the settings were saved", () =>
        {
            // Pointing the config directory at a file makes every save fail.
            string blocker = Path.Combine(Path.GetTempPath(), "sidfp-not-a-dir-" + Environment.ProcessId);
            File.WriteAllText(blocker, "");
            string? previous = Environment.GetEnvironmentVariable(AppConfigStore.ConfigDirectoryVariable);
            Environment.SetEnvironmentVariable(AppConfigStore.ConfigDirectoryVariable, blocker);
            try
            {
                using var session = new PlayerSession(new SidPlayer(env.Roms), new AppConfiguration(), env.Roms);
                string applied = session.ApplySettings(new SidPlaybackSettings { DigiBoost = true });
                string root = session.SetHvscRoot(Path.GetTempPath());
                Console.WriteLine($"          {applied}");
                Console.WriteLine($"          {root}");
                return applied.StartsWith("Settings applied. Settings not saved: ", StringComparison.Ordinal)
                    && root.StartsWith("HVSC root set: ", StringComparison.Ordinal)
                    && root.Contains(". Settings not saved: ", StringComparison.Ordinal)
                    && !applied.Contains("and saved", StringComparison.Ordinal);
            }
            finally
            {
                Environment.SetEnvironmentVariable(AppConfigStore.ConfigDirectoryVariable, previous);
                File.Delete(blocker);
            }
        }, "\"Settings applied. Settings not saved: ...\" and \"HVSC root set: X. Settings not saved: ...\"");

        r.Check("a load that fails leaves the tune that was playing loaded, playing and cached", () =>
        {
            // The managed side refuses a missing file without calling the bridge. A
            // file libsidplayfp cannot parse used to unload the tune that was playing,
            // stop it and discard its cache, all to report an error about another file.
            using var session = new PlayerSession(new SidPlayer(env.Roms), new AppConfiguration(), env.Roms);
            session.LoadTune(env.TunePath);
            try
            {
                session.LoadTune(Path.Combine(Path.GetTempPath(), "missing-" + Environment.ProcessId + ".sid"));
                return false;
            }
            catch (FileNotFoundException) { }

            bool keptAfterMissing = session.HasTune && session.CurrentFile == env.TunePath;

            foreach (byte[] hostile in new[] { "PSID"u8.ToArray(), Array.Empty<byte>() })
            {
                string path = Path.Combine(env.Scratch, "hostile-" + hostile.Length + ".sid");
                File.WriteAllBytes(path, hostile);
                try
                {
                    session.LoadTune(path);
                    return false;
                }
                catch (InvalidOperationException) { }
            }

            return keptAfterMissing && session.HasTune && session.CurrentFile == env.TunePath
                && session.Player.IsPlaying && session.Player.CacheInfo.Enabled;
        }, "a missing, a truncated and an empty file all leave the current tune loaded, described, playing and cached");

        r.Check("a settings.json that cannot be read at startup is never overwritten", () =>
        {
            // Startup promised to leave it alone, and the first command that saved
            // then wrote this session's defaults over the user's real settings.
            string dir = Directory.CreateTempSubdirectory("sidfp-unreadable-").FullName;
            string path = Path.Combine(dir, "settings.json");
            const string original = """{ "HvscRootFolder": null, "Playback": { "DigiBoost": true, "DacLeakage": 0.25 } }""";
            File.WriteAllText(path, original);
            string? previous = Environment.GetEnvironmentVariable(AppConfigStore.ConfigDirectoryVariable);
            Environment.SetEnvironmentVariable(AppConfigStore.ConfigDirectoryVariable, dir);
            try
            {
                PlayerSession session;
                string? status;
                if (OperatingSystem.IsWindows())
                {
                    using var lockIt = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.None);
                    (session, status, _) = Startup.Open();
                }
                else
                {
                    UnixFileMode mode = File.GetUnixFileMode(path);
                    File.SetUnixFileMode(path, UnixFileMode.None);
                    try
                    {
                        try
                        {
                            File.ReadAllText(path);
                            CheckRunner.Skip("file permissions do not stop this user reading (running as root?)");
                        }
                        catch (UnauthorizedAccessException) { }
                        (session, status, _) = Startup.Open();
                    }
                    finally
                    {
                        File.SetUnixFileMode(path, mode);
                    }
                }

                // Whatever held the file has let go of it by now.
                using (session)
                {
                    string loaded = session.LoadTune(env.TunePath);
                    string toggled = session.ToggleAutoAdvance();
                    Console.WriteLine($"          {status}");
                    Console.WriteLine($"          {loaded}");
                    return status?.Contains("could not be read", StringComparison.Ordinal) == true
                        && loaded.Contains("Settings not saved", StringComparison.Ordinal)
                        && toggled.Contains("Settings not saved", StringComparison.Ordinal)
                        && File.ReadAllText(path) == original
                        && !File.Exists(path + ".tmp");
                }
            }
            finally
            {
                Environment.SetEnvironmentVariable(AppConfigStore.ConfigDirectoryVariable, previous);
                try { Directory.Delete(dir, recursive: true); } catch { /* best effort */ }
            }
        }, "startup says it could not be read, every save says it was not saved, and the file is byte for byte unchanged");

        r.Check("M continues from the position being heard, and X with nothing rendering leaves the source alone", () =>
        {
            (string root, string[] tunes) = Fixtures.ShortTuneCollection(env.Scratch, "cache-source", ["A.sid"], songs: 1, length: "0:20");
            using var session = new PlayerSession(new SidPlayer(env.Roms), new AppConfiguration { HvscRootFolder = root, AutoAdvance = false }, env.Roms);
            session.LoadTune(tunes[0]);

            // A second into the tune, with the prerender comfortably past that point.
            // Waiting for the whole render instead made this depend on the machine:
            // on a slow one more had been heard by then than had been rendered.
            DateTime deadline = DateTime.UtcNow.AddSeconds(30);
            while (DateTime.UtcNow < deadline
                && (session.Player.CurrentTime < TimeSpan.FromSeconds(1)
                    || session.Player.CacheInfo.Rendered < session.Player.CurrentTime + TimeSpan.FromSeconds(2)))
            {
                Thread.Sleep(20);
            }
            AudioCacheInfo progress = session.Player.CacheInfo;
            if (progress.Rendered < session.Player.CurrentTime + TimeSpan.FromSeconds(1))
            {
                CheckRunner.Skip($"the prerender could not get ahead of playback on this machine "
                    + $"(rendered {progress.Rendered.TotalSeconds:0.0} s of {progress.Total.TotalSeconds:0.0} s, heard {session.Player.CurrentTime.TotalSeconds:0.0} s, result {progress.LastResult} {progress.LastError})");
            }

            // M used to restart the tune from the stale cache cursor, 0:00 after every load.
            TimeSpan heard = session.Player.CurrentTime;
            session.ToggleCacheSource();
            AudioCacheInfo inCache = session.Player.CacheInfo;

            // X used to switch back to live as well, and to claim a cancel. With the
            // render finished, nothing is running for it to cancel.
            if (!Fixtures.WaitWhileRendering(session.Player, TimeSpan.FromSeconds(60)).Complete)
                return false;
            long generation = session.RenderGeneration;
            string x = session.CancelRender();
            AudioCacheInfo afterX = session.Player.CacheInfo;

            string back = session.ToggleCacheSource();
            Console.WriteLine($"          heard {heard.TotalSeconds:0.00} s, the cache took over at {inCache.Position.TotalSeconds:0.00} s");
            return inCache.PlayingFromCache && (inCache.Position - heard).Duration() < TimeSpan.FromMilliseconds(400)
                && x == "No PCM cache render is running." && afterX.PlayingFromCache && session.RenderGeneration == generation
                && !session.Player.CacheInfo.PlayingFromCache && back.StartsWith("Playback source: live", StringComparison.Ordinal);
        }, "the cache takes over within 0.4 s of what was heard; X then changes nothing; M returns to live");

        r.Check("auto-advance moves on at the HVSC length: the next subtune, then the next file, then stops", () =>
        {
            (string root, string[] tunes) = Fixtures.ShortTuneCollection(env.Scratch, "advance", ["A.sid", "B.sid"], songs: 2, length: "0:01");
            using var session = new PlayerSession(new SidPlayer(env.Roms), new AppConfiguration { HvscRootFolder = root }, env.Roms);
            session.LoadTune(tunes[0]);
            session.SyncPlaybackState();

            // Four one-second songs; the margin is for a slow runner, where every
            // load and prerender start takes a while.
            List<string> events = PollFor(session, TimeSpan.FromSeconds(40), stopAfter: 4);
            events.ForEach(e => Console.WriteLine($"          {e}"));
            return events.Count == 4
                && events[0].Contains("Subtune 2 of 2", StringComparison.Ordinal)
                && events[1].Contains("B.sid", StringComparison.Ordinal)
                && events[2].Contains("Subtune 2 of 2", StringComparison.Ordinal)
                && events[3].Contains("last tune in the folder", StringComparison.Ordinal)
                && session.CurrentFile == tunes[1] && !session.Player.IsPlaying;
        }, "four events about a second apart: subtune 2, B.sid, its subtune 2, then a stop at the end of the folder");

        r.Check("with auto-advance off a song plays on past its HVSC length", () =>
        {
            (string root, string[] tunes) = Fixtures.ShortTuneCollection(env.Scratch, "no-advance", ["A.sid"], songs: 2, length: "0:01");
            using var session = new PlayerSession(new SidPlayer(env.Roms), new AppConfiguration { HvscRootFolder = root, AutoAdvance = false }, env.Roms);
            session.LoadTune(tunes[0]);
            session.SyncPlaybackState();

            List<string> events = PollFor(session, TimeSpan.FromSeconds(2), stopAfter: 1);
            return events.Count == 0 && session.Player.IsPlaying
                && session.Player.CurrentInfo.CurrentSong == 1
                && session.Player.CurrentTime > TimeSpan.FromSeconds(1.2);
        }, "no event, still playing subtune 1 well past its one-second length");

        r.Check("PgDn and PgUp step through the folder, wrap at the ends, and step over a file that will not load", () =>
        {
            (string root, string[] tunes) = Fixtures.ShortTuneCollection(env.Scratch, "stepping", ["A.sid", "B.sid", "C.sid"], songs: 1, length: "0:30");
            string folder = Path.GetDirectoryName(tunes[0])!;
            File.WriteAllBytes(Path.Combine(folder, "Bb.sid"), "PSID"u8.ToArray());   // sorts between B and C
            File.WriteAllBytes(Path.Combine(folder, "notes.txt"), []);

            using var session = new PlayerSession(new SidPlayer(env.Roms), new AppConfiguration { HvscRootFolder = root }, env.Roms);
            session.LoadTune(tunes[0]);
            session.StepFile(+1);
            bool b = session.CurrentFile == tunes[1];

            bool brokenRefused = false;
            try { session.StepFile(+1); }
            catch (InvalidOperationException) { brokenRefused = true; }
            bool stillB = session.CurrentFile == tunes[1] && session.Player.IsPlaying;

            session.StepFile(+1);
            bool c = session.CurrentFile == tunes[2];
            session.StepFile(+1);
            bool wrappedForward = session.CurrentFile == tunes[0];
            session.StepFile(-1);
            bool wrappedBack = session.CurrentFile == tunes[2];
            return b && brokenRefused && stillB && c && wrappedForward && wrappedBack;
        }, "A, B, the broken Bb refused with B still playing, C, then A and C again across the wrap");

        r.Check("a tune that crashes the emulated CPU while starting cannot be played on from the halted engine", () =>
        {
            // play() primed without marking the engine exhausted, so the next Space
            // primed again from a CPU that had halted, which "rendered" silence or a
            // stuck tone while the screen said Playing.
            string jam = Path.Combine(env.Scratch, "jam-at-init.sid");
            File.WriteAllBytes(jam, Fixtures.JamAtInitPsid());
            using var session = new PlayerSession(new SidPlayer(env.Roms), new AppConfiguration { HvscRootFolder = null }, env.Roms);
            string loaded = session.LoadTune(jam);
            string? retry = null;
            try
            {
                session.TogglePlay();
            }
            catch (InvalidOperationException ex)
            {
                retry = ex.Message;
            }

            Console.WriteLine($"          {loaded}");
            Console.WriteLine($"          {retry}");
            return loaded.Contains("could not start: Illegal instruction", StringComparison.Ordinal)
                && retry is not null && retry.Contains("Press S", StringComparison.Ordinal)
                && !session.Player.IsPlaying;
        }, "the load reports the illegal instruction, and Space then refuses with \"Press S\" instead of playing");

        r.Check("auto-advance steps over a tune that crashes partway through, as it does over one that will not load", () =>
        {
            (string root, string[] tunes) = Fixtures.ShortTuneCollection(env.Scratch, "crash-advance", ["A.sid", "B.sid"], songs: 1, length: "0:30",
                content: i => i == 0 ? Fixtures.JamPsid() : null);
            using var session = new PlayerSession(new SidPlayer(env.Roms), new AppConfiguration { HvscRootFolder = root }, env.Roms);
            session.LoadTune(tunes[0]);
            session.SyncPlaybackState();

            List<string> events = PollFor(session, TimeSpan.FromSeconds(20), stopAfter: 1);
            events.ForEach(e => Console.WriteLine($"          {e}"));
            return events.Count == 1
                && events[0].StartsWith("Playback stopped: Illegal instruction", StringComparison.Ordinal)
                && events[0].Contains("B.sid", StringComparison.Ordinal)
                && session.CurrentFile == tunes[1] && session.Player.IsPlaying;
        }, "the failure is named and B.sid plays next");

        r.Check("a tune that crashes the emulated CPU partway through is reported, not shown as a pause", () =>
        {
            // The render thread stopped playback on a libsidplayfp failure and the
            // screen only said Stopped/Paused; the reason sat unseen in the bridge.
            string jam = Path.Combine(env.Scratch, "jam.sid");
            File.WriteAllBytes(jam, Fixtures.JamPsid());
            using var session = new PlayerSession(new SidPlayer(env.Roms), new AppConfiguration { HvscRootFolder = null }, env.Roms);
            session.LoadTune(jam);
            session.SyncPlaybackState();

            var clock = System.Diagnostics.Stopwatch.StartNew();
            while (clock.Elapsed < TimeSpan.FromSeconds(10))
            {
                try
                {
                    session.Poll();
                }
                catch (InvalidOperationException ex)
                {
                    TimeSpan heard = session.Player.CurrentTime;
                    Console.WriteLine($"          after {clock.Elapsed.TotalSeconds:0.0} s, heard up to {heard.TotalSeconds:0.00} s: {ex.Message}");
                    // The audio rendered before the crash is played out first: the
                    // JAM comes on the 64th frame, 1.28 s into the tune.
                    return ex.Message.Contains("Illegal instruction", StringComparison.Ordinal)
                        && !session.Player.IsPlaying
                        && heard > TimeSpan.FromSeconds(1.0);
                }
                Thread.Sleep(40);
            }
            return false;
        }, "Poll throws \"Playback stopped: Illegal instruction ...\" after the buffered audio has played out");
    }

    /// <summary>Polls the session as the main loop does, collecting what it reports.</summary>
    private static List<string> PollFor(PlayerSession session, TimeSpan timeout, int stopAfter)
    {
        List<string> events = new();
        var clock = System.Diagnostics.Stopwatch.StartNew();
        while (clock.Elapsed < timeout && events.Count < stopAfter)
        {
            Thread.Sleep(40);
            if (session.Poll() is string message)
                events.Add(message);
        }
        return events;
    }
}
