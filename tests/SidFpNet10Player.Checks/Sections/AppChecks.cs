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

            return memory is not null && memory.StartsWith("PCM/WAV render complete", StringComparison.Ordinal) && e1 is null
                && again is null
                && wav is not null && wav.StartsWith("WAV written: /tmp/x.wav", StringComparison.Ordinal)
                && failed is null && e2?.Message == "disk full"
                && cancelled == "PCM/WAV render cancelled.";
        }, "complete, complete-with-WAV, failed and cancelled each produce their message once");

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
            session.CancelRender();
            long g4 = session.RenderGeneration;
            return g1 > g0 && g2 == g1 && g3 > g2 && g4 > g3 && session.RenderBaseline is null;
        }, "load, subtune and cancel move it; play/pause, volume, ROM probe and an unchanged config do not");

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

        r.Check("a load that fails before reaching the bridge keeps describing the tune still playing", () =>
        {
            // The managed side refuses a missing file without calling the bridge, so the
            // old tune stays loaded. The UI used to say "<none loaded>" while it played on.
            using var session = new PlayerSession(new SidPlayer(env.Roms), new AppConfiguration(), env.Roms);
            session.LoadTune(env.TunePath);
            try
            {
                session.LoadTune(Path.Combine(Path.GetTempPath(), "missing-" + Environment.ProcessId + ".sid"));
                return false;
            }
            catch (FileNotFoundException) { }

            bool keptOld = session.HasTune && session.CurrentFile == env.TunePath;

            // A file the bridge rejects has unloaded the old tune, so nothing may claim it.
            string hostile = Path.Combine(Path.GetTempPath(), "hostile-" + Environment.ProcessId + ".sid");
            File.WriteAllBytes(hostile, "PSID"u8.ToArray());
            try
            {
                session.LoadTune(hostile);
                return false;
            }
            catch (InvalidOperationException) { }
            finally
            {
                File.Delete(hostile);
            }

            return keptOld && !session.HasTune && session.CurrentFile is null;
        }, "a missing file leaves the old tune described; a rejected one clears it");
    }
}
