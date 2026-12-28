using System.Runtime.InteropServices;
using System.Text.Json;
using SidMe.App;
using SidMe.Checks.Harness;
using SidMe.Config;
using SidMe.Hvsc;
using SidMe.Interop;
using SidMe.Model;
using SidMe.Text;
using SidMe.Tui;

namespace SidMe.Checks.Sections;

/// <summary>settings.json: old files, odd values, a cleared root, a corrupt file.</summary>
internal static class ConfigChecks
{
    public static void Run(CheckRunner r, TestEnv env)
    {
        if (!r.Section("Saved configuration", Needs.None))
            return;

        r.Check("a settings.json written before the 3.1 tunables existed keeps their defaults", () =>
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

            // Through the app's own loader, not a JsonSerializer call of the check's
            // making, so its options and Normalize are what get tested.
            string path = Path.Combine(env.Scratch, "legacy-settings.json");
            File.WriteAllText(path, legacy);
            (AppConfiguration loaded, AppConfigStore.ConfigLoadResult result) = AppConfigStore.LoadFrom(path);
            if (result != AppConfigStore.ConfigLoadResult.Loaded)
                return false;
            SidPlaybackSettings p = loaded.Playback;

            // Absent members fall back to the C# property initializers, which is the only
            // thing standing between an old config and a silently changed sound.
            return p.DacLeakage == 1.0 && p.Offset6581 == 1.0 && p.DcbRes == 0.0
                && p.DigiBoost && p.DefaultSidModel == 1;
        }, "DacLeakage 1.0, Offset6581 1.0, DcbRes 0.0, and the existing values preserved");

        r.Check("settings saved under the former name are taken over once", () =>
        {
            string former = Path.Combine(env.Scratch, "former", "settings.json");
            string current = Path.Combine(env.Scratch, "current", "settings.json");
            Directory.CreateDirectory(Path.GetDirectoryName(former)!);
            File.WriteAllText(former, """{ "Volume": 0.5 }""");
            AppConfigStore.ImportFormerSettings(former, current);
            bool taken = AppConfigStore.LoadFrom(current).Config.Volume == 0.5f && File.Exists(former);

            File.WriteAllText(current, """{ "Volume": 0.75 }""");
            AppConfigStore.ImportFormerSettings(former, current);
            return taken && AppConfigStore.LoadFrom(current).Config.Volume == 0.75f;
        }, "copied when there are no settings yet, never over existing ones, and the old file stays");

        r.Check("a settings.json from before the three-way 6581 caps keeps the old 2200pF choice", () =>
        {
            // EnableOld6581Caps was an on/off switch until libsidplayfp 3.2 added the
            // 330pF caps. Dropped unread, a saved "on" would have come back as the
            // standard 470pF and changed the sound without a word.
            const string legacy = """{ "Playback": { "EnableOld6581Caps": true, "CombinedWaveformsStrength": 0 } }""";
            string path = Path.Combine(env.Scratch, "caps-settings.json");
            File.WriteAllText(path, legacy);
            (AppConfiguration loaded, AppConfigStore.ConfigLoadResult result) = AppConfigStore.LoadFrom(path);
            string written = JsonSerializer.Serialize(loaded.Playback);

            // An explicit Caps6581 wins when a file has both.
            var both = SidPlaybackSettings.Normalize(JsonSerializer.Deserialize<SidPlaybackSettings>("""{"EnableOld6581Caps":true,"Caps6581":2}""")!);
            return result == AppConfigStore.ConfigLoadResult.Loaded
                && loaded.Playback.Caps6581 == 1 && loaded.Playback.NoiseLevel == SidPlaybackSettings.DefaultNoiseLevel
                && !written.Contains("EnableOld6581Caps", StringComparison.Ordinal)
                && both.Caps6581 == 2;
        }, "Caps6581 1 (2200pF) and the default noise level, the old key not written back, an explicit Caps6581 winning");

        r.Check("the volume is kept with the settings: written at quit, read at start, out-of-range values clamped", () =>
        {
            // It reset to 100% on every start, unlike every other setting.
            string path = Path.Combine(env.Scratch, "volume-settings.json");
            File.WriteAllText(path, """{ "Volume": 0.4 }""");
            (AppConfiguration loaded, _) = AppConfigStore.LoadFrom(path);
            File.WriteAllText(path, """{ "Volume": 9 }""");
            (AppConfiguration clamped, _) = AppConfigStore.LoadFrom(path);
            File.WriteAllText(path, """{ "AutoAdvance": true }""");
            (AppConfiguration older, _) = AppConfigStore.LoadFrom(path);
            return Math.Abs(loaded.Volume - 0.4f) < 1e-6 && clamped.Volume == 1.5f && older.Volume == 1.0f;
        }, "0.4 read back as 0.4, 9 clamped to 1.5, and a file without the key at 100%");

        r.Check("an unknown play order reads as the folder order, and the file is kept", () =>
        {
            // An enum would have thrown, and the whole settings.json been moved to .bad.
            string path = Path.Combine(env.Scratch, "order-settings.json");
            File.WriteAllText(path, """{ "PlayOrder": "Bogus", "Volume": 0.5 }""");
            (AppConfiguration unknown, AppConfigStore.ConfigLoadResult result) = AppConfigStore.LoadFrom(path);
            File.WriteAllText(path, """{ "PlayOrder": "ShuffleHvsc" }""");
            (AppConfiguration shuffle, _) = AppConfigStore.LoadFrom(path);
            return unknown.PlayOrder == PlayOrders.Folder && result == AppConfigStore.ConfigLoadResult.Loaded
                && Math.Abs(unknown.Volume - 0.5f) < 1e-6 && !File.Exists(path + ".bad")
                && shuffle.PlayOrder == PlayOrders.ShuffleHvsc;
        }, "\"Bogus\" loads as Folder with the rest of the file intact, \"ShuffleHvsc\" is kept");

        r.Check("an older settings.json reopens its last tune at its start song, and a negative subtune reads as that", () =>
        {
            string path = Path.Combine(env.Scratch, "resume-settings.json");
            string tune = Path.Combine(env.Scratch, "resume-tune.sid");
            File.WriteAllBytes(tune, []);
            File.WriteAllText(path, $$"""{ "LastSidFile": {{System.Text.Json.JsonSerializer.Serialize(tune)}} }""");
            (AppConfiguration older, _) = AppConfigStore.LoadFrom(path);
            File.WriteAllText(path, $$"""{ "LastSidFile": {{System.Text.Json.JsonSerializer.Serialize(tune)}}, "LastSubtune": -3, "ResumeLastTune": false }""");
            (AppConfiguration negative, _) = AppConfigStore.LoadFrom(path);
            File.WriteAllText(path, """{ "LastSidFile": "/no/such/tune.sid", "LastSubtune": 4 }""");
            (AppConfiguration gone, _) = AppConfigStore.LoadFrom(path);
            return older.ResumeLastTune && older.LastSubtune == 0 && older.LastSidFile == tune
                && !negative.ResumeLastTune && negative.LastSubtune == 0
                && gone.LastSidFile is null && gone.LastSubtune == 0;
        }, "no keys: resume on, subtune 0; -3 reads as 0 and \"ResumeLastTune\": false is kept; a tune that is gone takes its subtune with it");

        r.Check("an explicit zero is honoured rather than rescued to the default", () =>
        {
            var s = JsonSerializer.Deserialize<SidPlaybackSettings>("""{"DacLeakage":0.0}""")!;
            return SidPlaybackSettings.Normalize(s).DacLeakage == 0.0;
        }, "0.0 is a legal user choice and Normalize must not overwrite it");

        r.Check("clearing the HVSC root survives normalisation", () =>
        {
            // Normalize used to rewrite a cleared root back to the built-in default, which
            // made the browser's clear action and its [C] entry dead.
            var config = new AppConfiguration { HvscRootFolder = null };
            return AppConfigStore.Normalize(config).HvscRootFolder is null;
        }, "a null root stays null");

        r.Check("two players merge independent changes, including individual emulation settings", () =>
        {
            string dir = Directory.CreateDirectory(Path.Combine(env.Scratch, "shared-settings")).FullName;
            string file = Path.Combine(dir, "settings.json");
            string first = Path.Combine(dir, "first.sid"), second = Path.Combine(dir, "second.sid");
            File.WriteAllBytes(first, Fixtures.SilentPsid());
            File.WriteAllBytes(second, Fixtures.SilentPsid());
            foreach (bool reverse in new[] { false, true })
            {
                File.WriteAllText(file, """{"volume":1,"other":"keep","playback":{"DigiBoost":false,"extra":42}}""");
                var a = AppConfigStore.LoadFrom(file).Config;
                var b = AppConfigStore.LoadFrom(file).Config;
                a.AutoAdvance = false;
                a.PlayOrder = PlayOrders.ShuffleFolder;
                a.LastSidFile = first;
                a.LastSubtune = 2;
                a.Playback.DigiBoost = true;
                b.Volume = 0.75f;
                b.Playback.DacLeakage = 0.375;
                AppConfigStore.SaveTo(file, reverse ? b : a);
                AppConfigStore.SaveTo(file, reverse ? a : b);
                a.WindowWidth = 1100;
                AppConfigStore.SaveTo(file, a);
                var saved = AppConfigStore.LoadFrom(file).Config;
                if (saved.AutoAdvance || saved.PlayOrder != PlayOrders.ShuffleFolder || saved.WindowWidth != 1100
                    || saved.Volume != 0.75f || !saved.Playback.DigiBoost || saved.Playback.DacLeakage != 0.375
                    || saved.LastSidFile != first || saved.LastSubtune != 2 || !File.ReadAllText(file).Contains("keep")
                    || !File.ReadAllText(file).Contains("extra"))
                    return false;
                b.LastSidFile = second;
                b.LastSubtune = 2;
                b.Volume = 0.5f;
                AppConfigStore.SaveTo(file, b);
                a.LastSubtune = 1;
                a.Volume = 0.9f;
                AppConfigStore.SaveTo(file, a);
                saved = AppConfigStore.LoadFrom(file).Config;
                if (saved.LastSidFile != first || saved.LastSubtune != 1 || saved.Volume != 0.9f)
                    return false;
            }
            return true;
        }, "both save orders keep other changes, the latest edit wins and a subtune never attaches to the other player's file");

        r.Check("a later damaged settings file is protected even after a successful load", () =>
        {
            string file = Path.Combine(env.Scratch, "late-damage.json");
            File.WriteAllText(file, "{}");
            var config = AppConfigStore.LoadFrom(file).Config;
            config.Volume = 0.5f;
            foreach (string invalid in new[] { "{broken", "null", """{"Volume":"invalid"}""" })
            {
                File.WriteAllText(file, invalid);
                try { AppConfigStore.SaveTo(file, config); return false; }
                catch (IOException) { }
                if (File.ReadAllText(file) != invalid || File.Exists(file + ".bad"))
                    return false;
            }
            File.WriteAllText(file, """{"AutoAdvance":false}""");
            AppConfigStore.SaveTo(file, config);
            return AppConfigStore.LoadFrom(file).Config is { Volume: 0.5f, AutoAdvance: false };
        }, "failed saves leave the file alone and the local changes can be saved after a repair");

        r.Check("concurrent saves to the same settings file retain both edits", () =>
        {
            string file = Path.Combine(env.Scratch, "simultaneous-settings.json");
            var a = AppConfigStore.LoadFrom(file).Config;
            var b = AppConfigStore.LoadFrom(file).Config;
            a.WindowHeight = 760;
            b.Volume = 0.625f;
            Parallel.Invoke(() => AppConfigStore.SaveTo(file, a), () => AppConfigStore.SaveTo(file, b));
            return AppConfigStore.LoadFrom(file).Config is { Volume: 0.625f, WindowHeight: 760 };
        }, "the first two saves share a lock even when there was no file at startup");

        r.Check("a corrupt settings.json is moved aside rather than overwritten", () =>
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
    }
}
