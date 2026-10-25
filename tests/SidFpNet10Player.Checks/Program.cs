using System.Runtime.InteropServices;
using System.Text.Json;
using SidFpNet10Player;
using SidFpNet10Player.App;
using SidFpNet10Player.Config;
using SidFpNet10Player.Hvsc;
using SidFpNet10Player.Interop;
using SidFpNet10Player.Model;
using SidFpNet10Player.Text;
using SidFpNet10Player.Tui;

// Console check runner for the parts of this project that break silently:
// the managed/native settings struct agreement, the builder lifetime across an
// emulation-engine switch, settings clamping, old-config migration, and the PCM
// cache render. Run it after building the native bridge:
//
//   dotnet run --project tests/SidFpNet10Player.Checks -- [path\to\tune.sid]
//
// Exit code 0 all passed, 1 something failed, 2 prerequisites missing.

// Before anything else: the checks drive the same session code as the TUI, and
// that saves settings.json. Without this a check run replaced the user's real
// settings with defaults.
// Read through the app itself before the override, so an inherited
// SIDFP_CONFIG_DIR or a missing ApplicationData folder resolve the same way.
string realConfig = AppConfigStore.ConfigPath;
DateTime? realConfigStamp = File.Exists(realConfig) ? File.GetLastWriteTimeUtc(realConfig) : null;
string configSandbox = Directory.CreateTempSubdirectory("sidfp-checks-config-").FullName;
Environment.SetEnvironmentVariable(AppConfigStore.ConfigDirectoryVariable, configSandbox);
AppDomain.CurrentDomain.ProcessExit += (_, _) =>
{
    try { Directory.Delete(configSandbox, recursive: true); } catch { /* best effort */ }
};

int passed = 0;
int failed = 0;

void Check(string name, Func<bool> body, string? expectation = null)
{
    bool ok;
    string? detail = null;
    try
    {
        ok = body();
    }
    catch (Exception ex)
    {
        ok = false;
        detail = ex.GetType().Name + ": " + ex.Message;
    }

    if (ok) passed++; else failed++;
    Console.ForegroundColor = ok ? ConsoleColor.Green : ConsoleColor.Red;
    Console.Write(ok ? "  PASS  " : "  FAIL  ");
    Console.ResetColor();
    Console.WriteLine(name);
    if (!ok && expectation is not null) Console.WriteLine("          expected: " + expectation);
    if (detail is not null) Console.WriteLine("          " + detail);
}

void Section(string title)
{
    Console.WriteLine();
    Console.ForegroundColor = ConsoleColor.Cyan;
    Console.WriteLine(title);
    Console.ResetColor();
}

RomSet roms = RomLocator.Locate();
if (roms.Kernal is null || roms.Basic is null || roms.Chargen is null)
{
    Console.WriteLine($"Skipped: no C64 ROMs in {roms.SourceDirectory}.");
    Console.WriteLine("Put kernal/basic/chargen there, or build the app so its roms folder is copied.");
    return 2;
}

string? tunePath = args.Length > 0 ? args[0] : FindTune();
if (tunePath is null)
{
    Console.WriteLine("Skipped: no .sid file. Pass one as the first argument.");
    return 2;
}

Console.WriteLine($"ROMs : {roms.SourceDirectory}");
Console.WriteLine($"Tune : {tunePath}");

// Nothing below works against a mismatched bridge, and the resulting stack trace
// buries the one line that says what to do about it.
try
{
    using (new SidPlayer(roms)) { }
}
// DllNotFoundException when the bridge is absent from this project's output,
// EntryPointNotFound when it predates an export, InvalidOperationException for a
// version or struct-size mismatch. All three mean the same thing to the reader.
catch (Exception ex) when (ex is InvalidOperationException or DllNotFoundException or EntryPointNotFoundException)
{
    Console.WriteLine();
    Console.ForegroundColor = ConsoleColor.Red;
    Console.WriteLine("Cannot create a player: " + ex.Message);
    Console.ResetColor();
    Console.WriteLine("Build the native bridge FIRST, then the managed app:");
    Console.WriteLine("  ./scripts/build-native-unix.sh      (or build-native-msys2.sh on Windows)");
    Console.WriteLine($"  dotnet build {Path.Combine("tests", "SidFpNet10Player.Checks")}");
    Console.WriteLine("The bridge is copied into this project's output by a post-build step, so");
    Console.WriteLine("building the checks before the bridge exists leaves nothing to load.");
    return 2;
}

// ---------------------------------------------------------------- ABI agreement
Section("Native ABI");

Check("bridge loads and reports the expected ABI version",
    () => SidFpNative.sidfp_abi_version() == SidFpNative.ExpectedAbiVersion,
    $"sidfp_abi_version() == {SidFpNative.ExpectedAbiVersion}");

Check("native and managed settings structs are the same size",
    () => SidFpNative.sidfp_settings_size() == Marshal.SizeOf<NativeSidSettings>(),
    $"sidfp_settings_size() == Marshal.SizeOf<NativeSidSettings>() (managed is {Marshal.SizeOf<NativeSidSettings>()})");

Check("the ReSIDfp 3.1 tunables are compiled in",
    () => SidFpNative.sidfp_has_residfp31_tunables() != 0,
    "the bridge was built against libsidplayfp 3.1 or newer");

Check("the new tunables sit at the end of the struct",
    () => (int)Marshal.OffsetOf<NativeSidSettings>(nameof(NativeSidSettings.DacLeakage)) == 72,
    "DacLeakage at offset 72, so every pre-existing field keeps its offset");

Check("the tune-info struct still agrees field for field", () =>
{
    // SidFpTuneInfo is passed by raw pointer too, and grew a tail in ABI 5. If the
    // layouts drifted, the appended fields read adjacent memory rather than failing.
    using var probe = new SidPlayer(roms);
    probe.LoadSidFile(tunePath);
    SidTuneInfo info = probe.CurrentInfo;

    Console.WriteLine($"          songs={info.Songs} declared={info.SidChips} installed={info.InstalledSids} " +
        $"requested={info.SidModel1} effective={info.EffectiveSidModel1} md5len={info.Md5.Length}");

    return info.Songs > 0
        && info.InstalledSids > 0
        && info.InstalledSids <= 3
        && info.EffectiveSidModel1 is "6581" or "8580"
        && info.Md5.Length == 32;
}, "songs, installed SID count, a real effective model name, and a 32-character MD5");

Check("every struct passed by raw pointer agrees with the native layout", () =>
{
    // This used to compare managed sizes against literals baked into the test, so
    // it could only catch someone editing the C# mirror, never the native drift it
    // was named for.
    (string Name, int Native, int Managed)[] structs =
    [
        ("SidFpSettings",  SidFpNative.sidfp_settings_size(),   Marshal.SizeOf<NativeSidSettings>()),
        ("SidFpTuneInfo",  SidFpNative.sidfp_tune_info_size(),  Marshal.SizeOf<NativeTuneInfo>()),
        ("SidFpDebugInfo", SidFpNative.sidfp_debug_info_size(), Marshal.SizeOf<NativeDebugInfo>()),
        ("SidFpCacheInfo", SidFpNative.sidfp_cache_info_size(), Marshal.SizeOf<NativeCacheInfo>()),
    ];

    bool ok = true;
    foreach ((string name, int native, int managed) in structs)
    {
        if (native != managed)
        {
            Console.WriteLine($"          {name}: native {native}, managed {managed}");
            ok = false;
        }
    }
    return ok;
}, "sidfp_*_size() equals Marshal.SizeOf for all four structs");

// -------------------------------------------------------------- settings values
Section("Settings");

using (var player = new SidPlayer(roms))
{
    player.LoadSidFile(tunePath);

    Check("a fresh bridge reports ReSIDfpBuilder's own defaults", () =>
    {
        SidPlaybackSettings s = player.Settings;
        return s.DacLeakage == 1.0 && s.Offset6581 == 1.0 && s.DcbRes == 0.0;
    }, "DacLeakage 1.0, Offset6581 1.0, DcbRes 0.0, matching libsidplayfp");

    Check("settings round-trip through the native bridge unchanged", () =>
    {
        SidPlaybackSettings s = player.Settings;
        s.DacLeakage = 0.35;
        s.Offset6581 = 0.70;
        s.DcbRes = 0.90;
        s.Filter6581Curve = 0.25;
        player.ApplySettings(s);

        SidPlaybackSettings back = player.Settings;
        return back.DacLeakage == 0.35 && back.Offset6581 == 0.70
            && back.DcbRes == 0.90 && back.Filter6581Curve == 0.25;
    }, "every value read back exactly as written");

    Check("out-of-range values are clamped, not passed through", () =>
    {
        SidPlaybackSettings s = player.Settings;
        s.DacLeakage = 5.0;
        s.Offset6581 = -2.0;
        s.DcbRes = 42.0;
        player.ApplySettings(s);

        SidPlaybackSettings back = player.Settings;
        return back.DacLeakage == 1.0 && back.Offset6581 == 0.0 && back.DcbRes == 1.0;
    }, "clamped into 0.0..1.0");

    Check("an unsupported extra-SID address is rejected", () =>
        SidPlaybackSettings.NormalizeExtraSidAddress(0xd410) == 0
        && SidPlaybackSettings.NormalizeExtraSidAddress(0xc000) == 0
        && SidPlaybackSettings.NormalizeExtraSidAddress(0xd420) == 0xd420
        && SidPlaybackSettings.NormalizeExtraSidAddress(0xdf00) == 0xdf00,
        "only $d400-$d7ff and $de00-$dfff on 0x20 boundaries, which is what libsidplayfp's c64::addExtraSid accepts");
}

// ------------------------------------------------ builder lifetime, engine switch
Section("Emulation engine switching");

// recreateBuilder() used to free the outgoing sidbuilder while libsidplayfp's
// Player still held sidemu pointers into it. The next Player::config then ran
// sidRelease() -> s->builder()->unlock(s) over freed memory. Both reachable
// orderings are driven here.
Check("switching the engine with a tune loaded keeps a working engine", () =>
{
    using var player = new SidPlayer(roms);
    player.LoadSidFile(tunePath);
    for (int i = 0; i < 6; i++)
    {
        SidPlaybackSettings s = player.Settings;
        s.EmulationEngine = i % 2 == 0 ? 1 : 0;
        player.ApplySettings(s);
        if (player.AudioDebug.InstalledSids == 0) return false;
    }
    return true;
}, "installedSids stays above zero after every switch");

Check("switching the engine before loading a tune keeps a working engine", () =>
{
    using var player = new SidPlayer(roms);
    for (int i = 0; i < 4; i++)
    {
        SidPlaybackSettings s = player.Settings;
        s.EmulationEngine = i % 2;
        player.ApplySettings(s);
        player.LoadSidFile(tunePath);
        if (player.AudioDebug.InstalledSids == 0) return false;
    }
    return true;
}, "installedSids stays above zero after every load");

// --------------------------------------------------------------- config migration
Section("Saved configuration");

Check("a settings.json written before the 3.1 tunables existed keeps their defaults", () =>
{
    // Exactly the shape an older build wrote: no DacLeakage/Offset6581/DcbRes keys.
    const string legacy = """
    {
      "Playback": {
        "EmulationEngine": 0, "DefaultC64Model": 0, "ForceC64Model": false,
        "DefaultSidModel": 1, "ForceSidModel": false, "DigiBoost": true,
        "CiaModel": 1, "SamplingMethod": 1, "PowerOnDelay": -1,
        "SecondSidAddress": 0, "ThirdSidAddress": 0,
        "Filter6581Curve": 0.5, "Filter6581Range": 0.5, "Filter8580Curve": 0.5,
        "EnableOld6581Caps": false, "CombinedWaveformsStrength": 0
      }
    }
    """;

    var options = new JsonSerializerOptions { PropertyNameCaseInsensitive = true };
    AppConfiguration? loaded = JsonSerializer.Deserialize<AppConfiguration>(legacy, options);
    SidPlaybackSettings p = loaded!.Playback;

    // Absent members fall back to the C# property initializers, which is the only
    // thing standing between an old config and a silently changed sound.
    return p.DacLeakage == 1.0 && p.Offset6581 == 1.0 && p.DcbRes == 0.0
        && p.DigiBoost && p.DefaultSidModel == 1;
}, "DacLeakage 1.0, Offset6581 1.0, DcbRes 0.0, and the existing values preserved");

Check("an explicit zero is honoured rather than rescued to the default", () =>
{
    var s = JsonSerializer.Deserialize<SidPlaybackSettings>("""{"DacLeakage":0.0}""")!;
    return SidPlaybackSettings.Normalize(s).DacLeakage == 0.0;
}, "0.0 is a legal user choice and Normalize must not overwrite it");

Check("clearing the HVSC root survives normalisation", () =>
{
    // Normalize used to rewrite a cleared root back to the built-in default, which
    // made the browser's clear action and its [C] entry dead.
    var config = new AppConfiguration { HvscRootFolder = null };
    return AppConfigStore.Normalize(config).HvscRootFolder is null;
}, "a null root stays null");

Check("disposing twice, and from another thread, is safe", () =>
{
    // Dispose used to free the native handle before marking the object disposed,
    // so a concurrent caller could pass the guard and then call into freed memory.
    var player = new SidPlayer(roms);
    player.LoadSidFile(tunePath);
    player.Dispose();
    player.Dispose();

    try
    {
        _ = player.AudioDebug;
        return false;   // must not reach the bridge with a destroyed handle
    }
    catch (ObjectDisposedException)
    {
        return true;
    }
}, "the second Dispose is a no-op and any later use throws ObjectDisposedException");

Check("disposing while other threads are inside native calls neither crashes nor corrupts", () =>
{
    // The guard-then-call sequence used to leave a window: a poller could pass the
    // disposed check, then call into a player Dispose had just destroyed. The
    // SafeHandle now holds a reference across every call, so the destroy waits.
    for (int round = 0; round < 5; round++)
    {
        var player = new SidPlayer(roms);
        player.LoadSidFile(tunePath);
        player.Play();

        int unexpected = 0;
        using var go = new ManualResetEventSlim();
        var pollers = Enumerable.Range(0, 4).Select(n => new Thread(() =>
        {
            go.Wait();
            try
            {
                for (int i = 0; i < 100_000; i++)
                {
                    _ = player.AudioDebug;
                    _ = player.CurrentTime;
                    _ = player.IsPlaying;
                }
            }
            catch (ObjectDisposedException) { }
            catch (Exception) { Interlocked.Increment(ref unexpected); }
        }) { IsBackground = true }).ToList();

        pollers.ForEach(t => t.Start());
        go.Set();
        Thread.Sleep(20 + round * 15);
        player.Dispose();

        if (!pollers.All(t => t.Join(10_000)) || unexpected != 0)
            return false;
    }
    return true;
}, "pollers end with ObjectDisposedException or finish normally, every time");

Check("settings are compared by value, so an unchanged config screen applies nothing", () =>
{
    var a = new SidPlaybackSettings();
    if (a != (a with { })) return false;

    // Every property must take part, or a changed setting is silently discarded.
    // Walk them all by reflection so a property added later is covered too.
    foreach (var property in typeof(SidPlaybackSettings).GetProperties(System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Instance))
    {
        SidPlaybackSettings changed = a with { };
        object? value = property.GetValue(changed);
        object different = value switch
        {
            int i => i + 1,
            bool b => !b,
            ushort u => (ushort)(u == 0xd420 ? 0xd440 : 0xd420),
            double d => d + 0.25,
            _ => throw new InvalidOperationException($"no test value for {property.Name} of type {property.PropertyType.Name}")
        };
        property.SetValue(changed, different);
        if (changed == a)
        {
            Console.WriteLine($"          {property.Name} does not take part in equality");
            return false;
        }
    }
    return true;
}, "a copy compares equal, and changing any one of the properties compares unequal");

Check("every config screen option steps exactly as the old editor did", () =>
{
    // Recorded from the switch statement this table replaced: one step right and
    // one step left from the defaults, for every row in display order.
    var d = new SidPlaybackSettings();
    SidPlaybackSettings[] right =
    [
        d with { EmulationEngine = 1 }, d with { DefaultC64Model = 1 }, d with { ForceC64Model = true },
        d with { DefaultSidModel = 1 }, d with { ForceSidModel = true }, d with { DigiBoost = true },
        d with { CiaModel = 1 }, d with { SamplingMethod = 0 }, d with { PowerOnDelay = 0 },
        d with { SecondSidAddress = 0xd420 }, d with { ThirdSidAddress = 0xd420 },
        d with { Filter6581Curve = 0.55 }, d with { Filter6581Range = 0.55 }, d with { Filter8580Curve = 0.55 },
        d with { EnableOld6581Caps = true }, d with { CombinedWaveformsStrength = 1 },
        d with { DacLeakage = 1.0 }, d with { Offset6581 = 1.0 }, d with { DcbRes = 0.05 },
    ];
    SidPlaybackSettings[] left =
    [
        d with { EmulationEngine = 1 }, d with { DefaultC64Model = 4 }, d with { ForceC64Model = true },
        d with { DefaultSidModel = 1 }, d with { ForceSidModel = true }, d with { DigiBoost = true },
        d with { CiaModel = 2 }, d with { SamplingMethod = 0 }, d with { PowerOnDelay = -1 },
        d with { SecondSidAddress = 0xdfe0 }, d with { ThirdSidAddress = 0xdfe0 },
        d with { Filter6581Curve = 0.45 }, d with { Filter6581Range = 0.45 }, d with { Filter8580Curve = 0.45 },
        d with { EnableOld6581Caps = true }, d with { CombinedWaveformsStrength = 2 },
        d with { DacLeakage = 0.95 }, d with { Offset6581 = 0.95 }, d with { DcbRes = 0.0 },
    ];

    var options = SidFpNet10Player.Tui.ConfigOptions.All;
    if (options.Count != right.Length) return false;
    for (int i = 0; i < options.Count; i++)
    {
        if (options[i].Change(d, +1) != right[i] || options[i].Change(d, -1) != left[i])
        {
            Console.WriteLine($"          row {i} ({options[i].Label}) stepped differently");
            return false;
        }
    }
    return true;
}, "the same result as the replaced switch for +1 and -1 on all 19 rows");

Check("the 0.0 to 1.0 tunables stay exactly on the 0.05 grid", () =>
{
    // Repeated double additions used to drift: ten steps down from 0.5 stored
    // 6.9e-17, which the screen showed as 0.00 while the bridge got non-zero.
    double v = 0.5;
    for (int i = 0; i < 10; i++) v = SidFpNet10Player.Tui.ConfigOptions.StepUnit(v, -1);
    if (v != 0.0) return false;
    for (int i = 0; i < 7; i++) v = SidFpNet10Player.Tui.ConfigOptions.StepUnit(v, +1);
    return v == 0.35 && SidFpNet10Player.Tui.ConfigOptions.StepUnit(1.0, +1) == 1.0;
}, "0.5 down ten times is exactly 0.0, up seven times is exactly 0.35, and 1.0 stays 1.0");

Check("the power-on delay steps through 0 and stays on the 256 grid", () =>
{
    static int Step(int v, int d) => SidFpNet10Player.Tui.ConfigOptions.StepPowerOnDelay(v, d);
    return Step(-1, +1) == 0 && Step(0, +1) == 256 && Step(256, -1) == 0 && Step(0, -1) == -1
        && Step(-1, -1) == -1 && Step(0x1f00, +1) == 0x1fff && Step(0x1fff, +1) == 0x1fff
        && Step(0x1fff, -1) == 0x1f00;
}, "-1 <-> 0 <-> 256 ... 0x1f00 <-> 0x1fff, with no jump from 256 straight to -1");

Check("a corrupt settings.json is moved aside rather than overwritten", () =>
{
    // A blanket catch used to make a malformed file look like "no config yet", and
    // the caller then saved defaults straight over it.
    string dir = Path.Combine(Path.GetTempPath(), "sidfp-cfg-" + Environment.ProcessId);
    Directory.CreateDirectory(dir);
    string path = Path.Combine(dir, "settings.json");
    try
    {
        File.WriteAllText(path, "{ this is not json");
        (_, AppConfigStore.ConfigLoadResult result) = AppConfigStore.LoadFrom(path);
        return result == AppConfigStore.ConfigLoadResult.Corrupt
            && !File.Exists(path)
            && File.Exists(path + ".bad");
    }
    finally
    {
        try { Directory.Delete(dir, recursive: true); } catch { /* best effort */ }
    }
}, "the result is Corrupt and the original is renamed to settings.json.bad");

Check("a cache file name falls back to the tune name when the MD5 is the '-' sentinel", () =>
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

// ------------------------------------------------------------------- app logic
Section("App logic");

Check("a render that ends on its own is reported once, naming the WAV when there is one", () =>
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

Check("dialog text wraps at spaces, splits words longer than a line, and expands tabs", () =>
{
    List<string> wrapped = SidFpNet10Player.Tui.TextDialog.WrapLines(["alpha beta gamma", "", "x\tyyyyyyyyyyyy", "a\tb"], 11);
    return wrapped.SequenceEqual(["alpha beta", "gamma", "", "x", "yyyyyyyyyyy", "y", "a    b"]);
}, "[alpha beta] [gamma] [] [x] [yyyyyyyyyyy] [y] [a    b]: a tab is four spaces");

Check("the SID and folder pickers keep their different keys", () =>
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

Check("the SID browser lists .sid files in any letter case", () =>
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

Check("the browser starts in the first folder that exists", () =>
{
    string temp = Path.GetTempPath();
    return Paths.FirstExistingDirectory(null, "  ", Path.Combine(temp, "no-such-dir-" + Environment.ProcessId), temp) == temp
        && Paths.FirstExistingDirectory() == Environment.CurrentDirectory;
}, "blank and missing candidates are skipped, and the current directory is the last resort");

Check("changing subtune or settings starts a fresh prerender, as loading does", () =>
{
    // The bridge discards the cache on both. Only a load restarted it, so right
    // after N, P or C, cache mode and seeking failed on a cache that had been ready.
    using var session = new PlayerSession(new SidPlayer(roms), new AppConfiguration(), roms);
    session.LoadTune(tunePath);
    bool afterLoad = session.Player.CacheInfo.Enabled;

    session.StepSubtune(+1);
    bool afterSubtune = session.Player.CacheInfo.Enabled;

    session.ApplySettings(session.Player.Settings with { DigiBoost = !session.Player.Settings.DigiBoost });
    bool afterSettings = session.Player.CacheInfo.Enabled;

    session.Player.CancelCacheRender();
    return afterLoad && afterSubtune && afterSettings;
}, "the cache reports enabled after a load, a subtune change and a settings change");

Check("only commands that start, replace or cancel a render move the render generation", () =>
{
    // The loop re-baselines its render watcher when this moves. Moving it for
    // every command swallowed a render that finished while a dialog was open.
    using var session = new PlayerSession(new SidPlayer(roms), new AppConfiguration(), roms);
    long g0 = session.RenderGeneration;
    session.LoadTune(tunePath);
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

Check("a failed settings save is reported without claiming the settings were saved", () =>
{
    // Pointing the config directory at a file makes every save fail.
    string blocker = Path.Combine(Path.GetTempPath(), "sidfp-not-a-dir-" + Environment.ProcessId);
    File.WriteAllText(blocker, "");
    string? previous = Environment.GetEnvironmentVariable(AppConfigStore.ConfigDirectoryVariable);
    Environment.SetEnvironmentVariable(AppConfigStore.ConfigDirectoryVariable, blocker);
    try
    {
        using var session = new PlayerSession(new SidPlayer(roms), new AppConfiguration(), roms);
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

Check("a load that fails before reaching the bridge keeps describing the tune still playing", () =>
{
    // The managed side refuses a missing file without calling the bridge, so the
    // old tune stays loaded. The UI used to say "<none loaded>" while it played on.
    using var session = new PlayerSession(new SidPlayer(roms), new AppConfiguration(), roms);
    session.LoadTune(tunePath);
    try
    {
        session.LoadTune(Path.Combine(Path.GetTempPath(), "missing-" + Environment.ProcessId + ".sid"));
        return false;
    }
    catch (FileNotFoundException) { }

    bool keptOld = session.HasTune && session.CurrentFile == tunePath;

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

// --------------------------------------------------------------- malformed input
Section("Malformed input");

Check("a hostile .sid is rejected cleanly rather than crashing or hanging", () =>
{
    // A .sid file is untrusted input. Every one of these must come back as a
    // caught error with the player still usable, and none may take long enough to
    // look like a hang.
    string dir = Path.Combine(Path.GetTempPath(), "sidfp-malformed-" + Environment.ProcessId);
    Directory.CreateDirectory(dir);
    try
    {
        (string Name, byte[] Data)[] cases =
        [
            ("empty", []),
            ("truncated magic", "PSID"u8.ToArray()),
            ("header cut short", Psid(1, 1, 0x1000)[..40]),
            ("no payload", Psid(1, 1, 0x1000)),
            ("zero songs", Psid(0, 0, 0x1000, payload: 64)),
            ("absurd song count", Psid(65535, 1, 0x1000, payload: 64)),
            ("load address 0xffff", Psid(1, 1, 0xffff, payload: 64)),
            ("wrong magic", Psid(1, 1, 0x1000, payload: 64, magic: "XXXX")),
            ("unknown version", Psid(1, 1, 0x1000, payload: 64, version: 999)),
            ("random bytes", RandomBytes(4096)),
            ("oversized", new byte[64 * 1024 * 1024]),
        ];

        foreach ((string name, byte[] data) in cases)
        {
            string path = Path.Combine(dir, name.Replace(' ', '_') + ".sid");
            File.WriteAllBytes(path, data);

            long start = Environment.TickCount64;
            try
            {
                using var player = new SidPlayer(roms);
                player.LoadSidFile(path);
                player.Play();
            }
            // InvalidDataException for a file refused by length before it is read,
            // InvalidOperationException for one the engine rejects.
            catch (Exception ex) when (ex is InvalidOperationException or InvalidDataException) { }
            catch (Exception ex)
            {
                Console.WriteLine($"          {name}: unexpected {ex.GetType().Name}");
                return false;
            }

            long elapsed = Environment.TickCount64 - start;
            if (elapsed > 10_000)
            {
                Console.WriteLine($"          {name}: took {elapsed} ms");
                return false;
            }
        }

        return true;
    }
    finally
    {
        try { Directory.Delete(dir, recursive: true); } catch { /* best effort */ }
    }
}, "each case throws InvalidOperationException or InvalidDataException promptly");

Check("tune metadata cannot drive the terminal with escape sequences", () =>
{
    // PSID title/author/released are 32 raw bytes that libsidplayfp passes through
    // verbatim, so a crafted tune could clear the screen, recolour it, move the
    // cursor or rewrite the window title when the info pane drew it.
    string hostile = "\u001b[2J\u001b[31mPWNED\r\nrow2\u0007";
    string safe = SidCharset.ForDisplay(hostile);

    return !safe.Any(char.IsControl)
        && safe.Length == hostile.Length
        && SidCharset.ForDisplay("Ein Fall für Zwei") == "Ein Fall für Zwei";
}, "control characters are replaced and ordinary accented text is untouched");

Check("an oversized file is refused without being read into memory", () =>
{
    // A mis-named large file used to be read whole, copied again natively, and
    // the native copy was never released when libsidplayfp rejected it.
    string path = Path.Combine(Path.GetTempPath(), "sidfp-huge-" + Environment.ProcessId + ".sid");
    try
    {
        using (var fs = new FileStream(path, FileMode.Create, FileAccess.Write))
            fs.SetLength(8L * 1024 * 1024);

        long before = GC.GetTotalMemory(true);
        using var player = new SidPlayer(roms);
        try
        {
            player.LoadSidFile(path);
            return false;   // must not accept it
        }
        catch (InvalidDataException) { }

        long after = GC.GetTotalMemory(true);
        return after - before < 1L * 1024 * 1024;
    }
    finally
    {
        try { File.Delete(path); } catch { /* best effort */ }
    }
}, "the load is refused by length, before the file is read at all");

// ----------------------------------------------------------------- live playback
Section("Live playback");

Check("play starts, the device callback runs, and the clock advances", () =>
{
    using var player = new SidPlayer(roms);
    player.LoadSidFile(tunePath);
    player.Play();

    AudioDebugInfo first = player.AudioDebug;
    Thread.Sleep(600);
    AudioDebugInfo later = player.AudioDebug;

    if (!player.IsPlaying) return false;
    if (later.CallbackCount <= first.CallbackCount) return false;
    if (later.RenderChunkCount == 0) return false;
    if (player.CurrentTime <= TimeSpan.Zero) return false;
    return string.IsNullOrEmpty(later.LastError);
}, "IsPlaying true, callback and chunk counters rising, CurrentTime above zero, no native error");

Check("polling the UI properties while playing does not stall or fault the audio thread", () =>
{
    using var player = new SidPlayer(roms);
    player.LoadSidFile(tunePath);
    player.Play();

    // The TUI reads these every frame. They used to contend with the device
    // callback for the same lock, and the callback did the emulation inside it.
    ulong before = player.AudioDebug.CallbackCount;
    for (int i = 0; i < 400; i++)
    {
        _ = player.CurrentTime;
        _ = player.AudioDebug;
        _ = player.CacheInfo;
        _ = player.Settings;
    }
    Thread.Sleep(300);

    return player.IsPlaying && player.AudioDebug.CallbackCount > before;
}, "the callback keeps running while the UI polls hard");

Check("sustained playback under heavy UI polling stays free of buffer underruns", () =>
{
    using var player = new SidPlayer(roms);
    player.LoadSidFile(tunePath);
    player.Play();

    // The render thread must keep the ring ahead of the device for the whole run,
    // even while another thread hammers the lock the renderer needs.
    var stop = new ManualResetEventSlim();
    var poller = new Thread(() =>
    {
        while (!stop.IsSet)
        {
            _ = player.AudioDebug;
            _ = player.CurrentTime;
            _ = player.Settings;
        }
    }) { IsBackground = true };
    poller.Start();

    // Let the device settle first. A few underruns can occur while the backend
    // opens a stream, especially with several devices already opened and closed in
    // this process. What matters is that none accumulate afterwards.
    Thread.Sleep(500);
    AudioDebugInfo settled = player.AudioDebug with { CurrentTimeAtSample = player.CurrentTime };

    Thread.Sleep(2500);
    stop.Set();
    if (!poller.Join(5000))
        return false;   // never let the poller outlive the player it is calling into

    AudioDebugInfo info = player.AudioDebug with { CurrentTimeAtSample = player.CurrentTime };
    uint during = info.Underruns - settled.Underruns;

    // The reported clock must track what has been HEARD. engine_.timeMs() is
    // emulated time, i.e. the last sample rendered, and the ring holds over a
    // second of it, so without the buffered-lead subtraction this runs ahead.
    TimeSpan playedByClock = info.CurrentTimeAtSample - settled.CurrentTimeAtSample;
    TimeSpan wallElapsed = TimeSpan.FromMilliseconds(2500);
    TimeSpan drift = (playedByClock - wallElapsed).Duration();
    Console.WriteLine($"          clock advanced {playedByClock.TotalSeconds:0.00}s over {wallElapsed.TotalSeconds:0.00}s wall, drift {drift.TotalSeconds:0.00}s");
    Console.WriteLine($"          buffered={info.QueueSamples} samples, underruns {settled.Underruns} at start then +{during}, callbacks={info.CallbackCount}");

    return during == 0
        && info.CallbackCount > settled.CallbackCount
        && info.QueueSamples > 10_000
        && drift < TimeSpan.FromMilliseconds(600);
}, "no new underruns over 2.5 s, the ring stays ahead, and the clock tracks wall time");

Check("playback resumes at full speed after a pause longer than the audio server's idle timeout", () =>
{
    // PulseAudio suspends an idle sink after 5 s, and a stream that sat corked
    // through that came back consuming about two buffers a second: a full ring,
    // a frozen clock, near silence. The TUI hit it on every first play, because
    // the device is opened at startup and then idles while the user browses.
    using var player = new SidPlayer(roms);
    player.LoadSidFile(tunePath);
    player.Play();
    Thread.Sleep(500);
    player.Pause();
    Thread.Sleep(6500);

    // Measure from when Play returns. On Windows, Play itself blocks for most of a
    // second after a pause this long, while the audio endpoint powers back up
    // inside ma_device_start; that is the OS, not a stall, and counting it as
    // playback time made this check fail whenever no other app held the endpoint.
    var startClock = System.Diagnostics.Stopwatch.StartNew();
    player.Play();
    TimeSpan startLatency = startClock.Elapsed;

    TimeSpan before = player.CurrentTime;
    var clock = System.Diagnostics.Stopwatch.StartNew();
    Thread.Sleep(2000);
    TimeSpan played = player.CurrentTime - before;
    double ratio = played.TotalSeconds / clock.Elapsed.TotalSeconds;
    Console.WriteLine($"          Play() returned after {startLatency.TotalMilliseconds:0} ms, then the clock advanced {played.TotalSeconds:0.00}s in {clock.Elapsed.TotalSeconds:0.00}s");
    return ratio > 0.75;
}, "the clock advances at close to real time after the resume");

// ------------------------------------------------------------------- cache render
Section("PCM cache render");

Check("a short render completes, seeks, and writes a WAV", () =>
{
    using var player = new SidPlayer(roms);
    player.LoadSidFile(tunePath);

    string wav = Path.Combine(Path.GetTempPath(), "sidfp-check-" + Environment.ProcessId + ".wav");
    try
    {
        player.StartCacheRender(TimeSpan.FromSeconds(3), wav);

        DateTime deadline = DateTime.UtcNow.AddSeconds(60);
        AudioCacheInfo info = player.CacheInfo;
        while (!info.Complete && info.Rendering && DateTime.UtcNow < deadline)
        {
            Thread.Sleep(100);
            info = player.CacheInfo;
        }

        if (!info.Complete) return false;
        if (!File.Exists(wav) || new FileInfo(wav).Length < 1024) return false;

        player.SetCachePlayback(true);
        player.SeekCache(TimeSpan.FromSeconds(1));
        return player.CacheInfo.PlayingFromCache;
    }
    finally
    {
        try { if (File.Exists(wav)) File.Delete(wav); } catch { /* best effort */ }
    }
}, "the render reports complete, the WAV is written, and cache playback engages");

Check("a WAV exports to a path containing non-ASCII characters", () =>
{
    // The bridge takes the path as UTF-8, but a narrow std::ofstream goes through
    // fopen and the process ANSI code page, so this failed for anyone whose
    // Windows profile name is not plain ASCII.
    string dir = Path.Combine(Path.GetTempPath(), "sidfp-Müller-Jörg-" + Environment.ProcessId);
    Directory.CreateDirectory(dir);
    string wav = Path.Combine(dir, "Ein Fall für Zwei.wav");
    try
    {
        using var player = new SidPlayer(roms);
        player.LoadSidFile(tunePath);
        player.StartCacheRender(TimeSpan.FromSeconds(2), wav);

        DateTime deadline = DateTime.UtcNow.AddSeconds(60);
        AudioCacheInfo info = player.CacheInfo;
        while (!info.Complete && info.Rendering && DateTime.UtcNow < deadline)
        {
            Thread.Sleep(100);
            info = player.CacheInfo;
        }

        if (!info.Complete)
        {
            Console.WriteLine("          render did not complete: " + info.LastError);
            return false;
        }

        return File.Exists(wav) && new FileInfo(wav).Length > 1024;
    }
    finally
    {
        try { Directory.Delete(dir, recursive: true); } catch { /* best effort */ }
    }
}, "the file is created and non-empty under a path with umlauts");

Check("a render with no path produces a playable cache and writes no file", () =>
{
    // Loading a tune prerenders to memory. It used to also write tens of megabytes
    // of WAV per tune into LocalAppData that nothing ever read back.
    using var player = new SidPlayer(roms);
    player.LoadSidFile(tunePath);
    player.StartCacheRender(TimeSpan.FromSeconds(2), wavPath: null);

    DateTime deadline = DateTime.UtcNow.AddSeconds(60);
    AudioCacheInfo info = player.CacheInfo;
    while (!info.Complete && info.Rendering && DateTime.UtcNow < deadline)
    {
        Thread.Sleep(100);
        info = player.CacheInfo;
    }

    return info.Complete && info.RenderedSamples > 0 && string.IsNullOrEmpty(info.WavPath);
}, "the cache fills, and no WAV path is reported");

Check("an absurd render length is clamped instead of attempting a huge allocation", () =>
{
    using var player = new SidPlayer(roms);
    player.LoadSidFile(tunePath);

    // Without the upper clamp this asks for roughly 800 GB of int16 samples.
    player.StartCacheRender(TimeSpan.FromMilliseconds(uint.MaxValue), null);
    AudioCacheInfo info = player.CacheInfo;
    player.CancelCacheRender();

    return info.Total <= TimeSpan.FromHours(1);
}, "the reported total length is at most one hour");

// ------------------------------------------------------------- HVSC, synthetic
Section("HVSC lookup (synthetic collection)");

// A miniature HVSC in a temp folder, so the lookup rules are checked without a
// real collection: C64/C64Music with DOCUMENTS, and a second collection in Other.
string fixture = Directory.CreateTempSubdirectory("sidfp-hvsc-").FullName;
string mainRoot = Path.Combine(fixture, "C64", "C64Music");
string otherRoot = Path.Combine(fixture, "Other", "C64Music");
string mainTune = Path.Combine(mainRoot, "MUSICIANS", "X", "Tune.sid");
string otherTune = Path.Combine(otherRoot, "MUSICIANS", "X", "Tune.sid");
foreach ((string root, string tune, string comment) in new[] { (mainRoot, mainTune, "main collection"), (otherRoot, otherTune, "other collection") })
{
    Directory.CreateDirectory(Path.Combine(root, "DOCUMENTS"));
    Directory.CreateDirectory(Path.GetDirectoryName(tune)!);
    byte[] data = Psid(4, 1, 0x1000, payload: 64);
    data[0x7c] = (byte)comment.Length;   // make the two tunes' MD5s differ
    File.WriteAllBytes(tune, data);
    string md5 = Convert.ToHexString(System.Security.Cryptography.MD5.HashData(data)).ToLowerInvariant();
    File.WriteAllText(Path.Combine(root, "DOCUMENTS", "Songlengths.md5"),
        $"[Database]\n; /MUSICIANS/X/Tune.sid\n{md5}=1:23 0:45 9:9x 0:10.5\n", SidCharset.HvscDocuments);
    File.WriteAllText(Path.Combine(root, "DOCUMENTS", "STIL.txt"),
        $"/MUSICIANS/X/\nCOMMENT: folder comment\n\n/MUSICIANS/X/Tune.sid\nCOMMENT: {comment}\n", SidCharset.HvscDocuments);
}

HvscTuneMetadata MetadataFor(string tune, string? configuredRoot) =>
    HvscTuneMetadata.Load(tune, SidTuneInfo.Empty with { CurrentSong = 1 }, configuredRoot);

bool FindsOwnEntry(HvscTuneMetadata m, string comment) =>
    m.Stil is { HvscPath: "/MUSICIANS/X/Tune.sid" } stil
    && stil.EntryLines.Any(l => l.Contains(comment, StringComparison.Ordinal))
    && stil.DirectoryLines.Any(l => l.Contains("folder comment", StringComparison.Ordinal))
    && m.SongLengths is not null;

Check("a tune is found whether the root is the collection, its parent, or unset", () =>
    FindsOwnEntry(MetadataFor(mainTune, mainRoot), "main collection")
    && FindsOwnEntry(MetadataFor(mainTune, Path.Combine(fixture, "C64")), "main collection")
    && FindsOwnEntry(MetadataFor(mainTune, null), "main collection"),
    "the STIL entry and song lengths match in all three cases; a root above C64Music used to lose every STIL entry");

Check("a tune from another collection is looked up in its own collection's databases", () =>
{
    // The databases used to come from the configured root while the STIL key came
    // from the tune's own tree, so entries that differ between collections went
    // missing or were taken from the wrong one.
    HvscTuneMetadata m = MetadataFor(otherTune, mainRoot);
    return FindsOwnEntry(m, "other collection")
        && m.StilDatabasePath == Path.Combine(otherRoot, "DOCUMENTS", "STIL.txt");
}, "the other collection's STIL.txt and Songlengths.md5 are used, not the configured root's");

Check("an unparsable song length keeps the later subtunes in place", () =>
{
    SongLengthInfo? lengths = MetadataFor(mainTune, mainRoot).SongLengths;
    return lengths is not null
        && lengths.GetLengthForSubtune(1) == TimeSpan.FromSeconds(83)
        && lengths.GetLengthForSubtune(2) == TimeSpan.FromSeconds(45)
        && lengths.GetLengthForSubtune(3) is null
        && lengths.GetLengthForSubtune(4) == TimeSpan.FromSeconds(10.5);
}, "subtune 3's bad token reads as unknown and subtune 4 is still 0:10.5, not shifted onto 3");

Check("an unreadable database is reported as unreadable, not as a missing entry", () =>
{
    string stil = Path.Combine(mainRoot, "DOCUMENTS", "STIL.txt");
    HvscTuneMetadata m;
    if (OperatingSystem.IsWindows())
    {
        using var lockIt = new FileStream(stil, FileMode.Open, FileAccess.Read, FileShare.None);
        m = MetadataFor(mainTune, mainRoot);
    }
    else
    {
        UnixFileMode mode = File.GetUnixFileMode(stil);
        File.SetUnixFileMode(stil, UnixFileMode.None);
        try { m = MetadataFor(mainTune, mainRoot); }
        finally { File.SetUnixFileMode(stil, mode); }
    }

    return m.Stil is null && m.StilError is not null
        && m.GetDatabaseSummary().Contains("STIL=unreadable", StringComparison.Ordinal)
        && m.DescribeFor(SidTuneInfo.Empty).Any(l => l.Contains("could not be read", StringComparison.Ordinal));
}, "StilError is set, the summary says STIL=unreadable and the info screen says it could not be read");

try { Directory.Delete(fixture, recursive: true); } catch { /* best effort */ }

// ------------------------------------------------------------------------- HVSC
string hvscRoot = AppConfigStore.DefaultHvscRootFolder ?? string.Empty;
string stilPath = Path.Combine(hvscRoot, "DOCUMENTS", "STIL.txt");

if (File.Exists(stilPath))
{
    Section("HVSC databases");

    Check("STIL.txt is read as ISO-8859-1, not UTF-8", () =>
    {
        // The real STIL.txt is not valid UTF-8. Read as UTF-8 every accented
        // character becomes U+FFFD, which is how it used to reach the screen.
        string accented = File.ReadLines(stilPath, SidCharset.HvscDocuments)
            .FirstOrDefault(l => l.Contains("Ein Fall f", StringComparison.Ordinal)) ?? string.Empty;
        return accented.Contains('ü') && !accented.Contains('�');
    }, "the title reads \"Ein Fall für Zwei\" with no replacement characters");

    Check("a tune with only a folder-level STIL comment still reports one", () =>
    {
        string folder = Path.Combine(hvscRoot, "DEMOS", "Commodore");
        if (!Directory.Exists(folder)) return true;   // not this HVSC layout, skip

        string? tune = Directory.EnumerateFiles(folder, "*.sid").FirstOrDefault();
        if (tune is null) return true;

        using var player = new SidPlayer(roms);
        player.LoadSidFile(tune);
        var metadata = HvscTuneMetadata.Load(tune, player.CurrentInfo, hvscRoot);

        // /DEMOS/Commodore/ carries a directory comment that applies to every tune
        // in it; tunes with no entry of their own used to report "no STIL entry".
        return metadata.Stil is not null && metadata.Stil.DirectoryLines.Count > 0;
    }, "StilInfo.DirectoryLines carries the folder comment");

    Check("changing subtune re-slices the loaded STIL entry instead of reloading it", () =>
    {
        string? tune = Directory.EnumerateFiles(hvscRoot, "*.sid", SearchOption.AllDirectories).FirstOrDefault();
        if (tune is null) return true;

        using var player = new SidPlayer(roms);
        player.LoadSidFile(tune);
        var metadata = HvscTuneMetadata.Load(tune, player.CurrentInfo, hvscRoot);

        // A full reload re-hashes the .sid and rescans both multi-megabyte
        // databases; the re-slice touches only what is already in memory.
        long start = Environment.TickCount64;
        for (int i = 0; i < 50; i++)
            metadata = metadata.WithSubtune((i % 4) + 1);
        return Environment.TickCount64 - start < 250;
    }, "50 subtune changes complete in well under a second");
}

Section("Isolation");

Check("the run left the user's own settings.json untouched", () =>
    AppConfigStore.ConfigPath.StartsWith(configSandbox, StringComparison.Ordinal)
    && (File.Exists(realConfig) ? File.GetLastWriteTimeUtc(realConfig) : (DateTime?)null) == realConfigStamp,
    "settings were written to the sandbox only, and the real file's timestamp did not move");

// ------------------------------------------------------------------------ summary
Console.WriteLine();
Console.ForegroundColor = failed == 0 ? ConsoleColor.Green : ConsoleColor.Red;
Console.WriteLine($"{passed} passed, {failed} failed");
Console.ResetColor();
return failed == 0 ? 0 : 1;

/// <summary>Minimal PSID header, enough for libsidplayfp to try to parse it.</summary>
static byte[] Psid(int songs, int startSong, ushort load, int payload = 0, string magic = "PSID", ushort version = 2)
{
    const int dataOffset = 0x7c;
    byte[] b = new byte[dataOffset + Math.Max(0, payload)];
    System.Text.Encoding.ASCII.GetBytes(magic).CopyTo(b, 0);
    System.Buffers.Binary.BinaryPrimitives.WriteUInt16BigEndian(b.AsSpan(4), version);
    System.Buffers.Binary.BinaryPrimitives.WriteUInt16BigEndian(b.AsSpan(6), dataOffset);
    System.Buffers.Binary.BinaryPrimitives.WriteUInt16BigEndian(b.AsSpan(8), load);
    System.Buffers.Binary.BinaryPrimitives.WriteUInt16BigEndian(b.AsSpan(10), load);
    System.Buffers.Binary.BinaryPrimitives.WriteUInt16BigEndian(b.AsSpan(12), (ushort)(load + 3));
    System.Buffers.Binary.BinaryPrimitives.WriteUInt16BigEndian(b.AsSpan(14), (ushort)songs);
    System.Buffers.Binary.BinaryPrimitives.WriteUInt16BigEndian(b.AsSpan(16), (ushort)startSong);
    return b;
}

static byte[] RandomBytes(int count)
{
    byte[] b = new byte[count];
    System.Security.Cryptography.RandomNumberGenerator.Fill(b);
    return b;
}

static string? FindTune()
{
    // Use the same probe the app does, so this works off Windows too instead of
    // only looking at a hardcoded C:\C64\C64Music.
    string?[] roots = [AppConfigStore.DefaultHvscRootFolder, AppContext.BaseDirectory];

    foreach (string? candidate in roots)
    {
        if (string.IsNullOrEmpty(candidate)) continue;
        string root = candidate;
        if (!Directory.Exists(root)) continue;
        try
        {
            string? hit = Directory.EnumerateFiles(root, "*.sid", SearchOption.AllDirectories).FirstOrDefault();
            if (hit is not null) return hit;
        }
        catch (UnauthorizedAccessException) { /* keep looking */ }
        catch (IOException) { /* keep looking */ }
    }
    return null;
}
