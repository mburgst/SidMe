using System.Runtime.InteropServices;
using System.Text;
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

        r.Check("a rescued settings file cannot cause a second import of the former profile", () =>
        {
            foreach (bool damagedLegacy in new[] { false, true })
            {
                string former = Path.Combine(env.Scratch, $"former-{damagedLegacy}.json");
                string current = Path.Combine(env.Scratch, $"current-{damagedLegacy}.json");
                const string broken = "{ \"Volume\": ";
                File.WriteAllText(former, damagedLegacy ? broken : """{ "Volume": 0.6 }""");
                if (!damagedLegacy)
                    File.WriteAllText(current, broken);
                AppConfigStore.ImportFormerSettings(former, current);
                if (AppConfigStore.LoadFrom(current).Result != AppConfigStore.ConfigLoadResult.Corrupt)
                    return false;
                AppConfigStore.ImportFormerSettings(former, current);
                if (AppConfigStore.LoadFrom(current).Result != AppConfigStore.ConfigLoadResult.Missing
                    || File.ReadAllText(current + ".bad") != broken)
                    return false;
                AppConfigStore.SaveTo(current, new() { Volume = 0.8f });
                AppConfigStore.ImportFormerSettings(former, current);
                if (AppConfigStore.LoadFrom(current).Config.Volume != 0.8f)
                    return false;
            }
            return true;
        });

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

        r.Check("normalising a vanished tune cannot clear another player's newer resume point", () =>
        {
            string path = Path.Combine(env.Scratch, "moved-resume.json");
            string newer = Path.Combine(env.Scratch, "new-resume.sid");
            File.WriteAllBytes(newer, Fixtures.SilentPsid());
            foreach (bool reverse in new[] { false, true })
            {
                string folder = Directory.CreateDirectory(Path.Combine(env.Scratch, $"former-{reverse}")).FullName;
                string older = Path.Combine(folder, "old.sid");
                File.WriteAllBytes(older, Fixtures.SilentPsid());
                AppConfigStore.SaveTo(path, new() { LastSidFile = older, LastSubtune = 2 });
                var a = AppConfigStore.LoadFrom(path).Config;
                var b = AppConfigStore.LoadFrom(path).Config;
                Directory.Move(folder, folder + "-moved");
                a.Volume = .6f;
                b.LastSidFile = newer;
                b.LastSubtune = 1;
                AppConfigStore.SaveTo(path, reverse ? a : b);
                AppConfigStore.SaveTo(path, reverse ? b : a);
                a.WindowWidth = 1100;
                AppConfigStore.SaveTo(path, a);
                var saved = AppConfigStore.LoadFrom(path).Config;
                if (saved.LastSidFile != newer || saved.LastSubtune != 1 || saved.LastDirectory != env.Scratch
                    || saved.Volume != .6f || saved.WindowWidth != 1100)
                    return false;
                // An explicit choice to clear the file must still clear its subtune.
                b.LastSidFile = null;
                AppConfigStore.SaveTo(path, b);
                if (AppConfigStore.LoadFrom(path).Config is not { LastSidFile: null, LastSubtune: 0 })
                    return false;
            }
            return true;
        }, "moving the old folder is not a song selection in either save order, a deliberate clear still wins");

        r.Check("a chosen A/B profile is a single choice, including when a player chooses its previous B again", () =>
        {
            string path = Path.Combine(env.Scratch, "comparison-settings.json");
            foreach (bool reverse in new[] { false, true })
            {
                File.WriteAllText(path, """{"Compared":{"FutureOption":42}}""");
                AppConfiguration a = AppConfigStore.LoadFrom(path).Config, b = AppConfigStore.LoadFrom(path).Config;
                a.Compared!.Filter6581Curve = 0.25;
                b.Compared!.DacLeakage = 0.4;
                AppConfiguration first = reverse ? b : a, last = reverse ? a : b;
                AppConfigStore.SaveTo(path, first);
                AppConfigStore.SaveTo(path, last);
                first.Volume = 0.625f;
                AppConfigStore.SaveTo(path, first);
                if (AppConfigStore.LoadFrom(path).Config.Compared != last.Compared)
                    return false;
                first.ComparedSelected = true;
                AppConfigStore.SaveTo(path, first);
                if (AppConfigStore.LoadFrom(path).Config.Compared != first.Compared || !File.ReadAllText(path).Contains("FutureOption"))
                    return false;
            }
            return true;
        }, "no mixed profiles or changes from an unrelated save, and the unknown option is kept");

        r.Check("concurrent address edits keep distinct chips but never store a hidden duplicate", () =>
        {
            string path = Path.Combine(env.Scratch, "chip-settings.json");
            foreach (bool reverse in new[] { false, true })
            foreach (ushort third in new ushort[] { 0xd420, 0xd440 })
            {
                File.WriteAllText(path, "{}");
                AppConfiguration a = AppConfigStore.LoadFrom(path).Config, b = AppConfigStore.LoadFrom(path).Config;
                a.Playback.SecondSidAddress = 0xd420;
                b.Playback.ThirdSidAddress = third;
                AppConfigStore.SaveTo(path, reverse ? b : a);
                AppConfigStore.SaveTo(path, reverse ? a : b);
                var raw = JsonSerializer.Deserialize<AppConfiguration>(File.ReadAllText(path))!.Playback;
                if (raw.SecondSidAddress != 0xd420 || raw.ThirdSidAddress != (third == 0xd420 ? 0 : third))
                    return false;
            }
            // A file left by an older version already contains both addresses.
            File.WriteAllText(path, """{"Playback":{"SecondSidAddress":54304,"ThirdSidAddress":54304}}""");
            AppConfiguration c = AppConfigStore.LoadFrom(path).Config;
            c.Playback.SecondSidAddress = 0;
            AppConfigStore.SaveTo(path, c);
            return AppConfigStore.LoadFrom(path).Config.Playback is { SecondSidAddress: 0, ThirdSidAddress: 0 };
        }, "both save orders are valid, clearing SID 2 cannot bring back a suppressed SID 3");

        r.Check("a cleared collection cannot be shuffled by a stale session", () =>
        {
            string path = Path.Combine(env.Scratch, "order-merge.json");
            foreach (bool reverse in new[] { false, true })
            {
                AppConfigStore.SaveTo(path, new() { HvscRootFolder = env.Scratch });
                AppConfiguration a = AppConfigStore.LoadFrom(path).Config, b = AppConfigStore.LoadFrom(path).Config;
                a.HvscRootFolder = null;
                b.PlayOrder = PlayOrders.ShuffleHvsc;
                AppConfigStore.SaveTo(path, reverse ? b : a);
                AppConfigStore.SaveTo(path, reverse ? a : b);
                if (AppConfigStore.LoadFrom(path).Config is not { PlayOrder: PlayOrders.Folder, HvscRootFolder: null })
                    return false;
            }
            return true;
        }, "both save orders leave an empty root and folder order");

        r.Check("merging a shuffle choice requires the same catalogue as starting a shuffle", () =>
        {
            string path = Path.Combine(env.Scratch, "missing-catalogue.json");
            (string root, _) = Fixtures.ShortTuneCollection(env.Scratch, "merge-collection", ["Tune.sid"], 1, "0:01");
            string empty = Directory.CreateDirectory(Path.Combine(env.Scratch, "no-catalogue")).FullName;
            // A database beside the executable is also a supported source.
            string expected = HvscCollection.ConfiguredDatabases(empty).SongLengthsPath is null
                ? PlayOrders.Folder : PlayOrders.ShuffleHvsc;
            foreach (bool reverse in new[] { false, true })
            {
                AppConfigStore.SaveTo(path, new() { HvscRootFolder = root });
                var a = AppConfigStore.LoadFrom(path).Config;
                var b = AppConfigStore.LoadFrom(path).Config;
                a.HvscRootFolder = empty;
                b.PlayOrder = PlayOrders.ShuffleHvsc;
                AppConfigStore.SaveTo(path, reverse ? b : a);
                if (reverse && AppConfigStore.LoadFrom(path).Config.PlayOrder != PlayOrders.ShuffleHvsc)
                    return false;
                AppConfigStore.SaveTo(path, reverse ? a : b);
                var saved = AppConfigStore.LoadFrom(path).Config;
                if (saved.PlayOrder != expected || saved.HvscRootFolder != empty)
                    return false;
            }
            // Even a no-op save must notice a catalogue that went away.
            AppConfigStore.SaveTo(path, new() { HvscRootFolder = root, PlayOrder = PlayOrders.ShuffleHvsc });
            var replay = AppConfigStore.LoadFrom(path).Config;
            File.Move(Path.Combine(root, "DOCUMENTS", "Songlengths.md5"), Path.Combine(root, "moved.md5"));
            AppConfigStore.SaveTo(path, replay);
            return AppConfigStore.LoadFrom(path).Config.PlayOrder == expected;
        }, "both save orders and an unchanged save respect the available Songlengths database");

        r.Check("an externally removed playback group stays reset apart from a new setting", () =>
        {
            string path = Path.Combine(env.Scratch, "reset-playback.json");
            foreach (string reset in new[] { "{}", """{"Playback":null}""", """{"Playback":{}}""" })
            {
                File.WriteAllText(path, """{"Playback":{"DigiBoost":true}}""");
                var config = AppConfigStore.LoadFrom(path).Config;
                File.WriteAllText(path, reset);
                config.Playback.DacLeakage = 0.25;
                AppConfigStore.SaveTo(path, config);
                if (AppConfigStore.LoadFrom(path).Config.Playback != new SidPlaybackSettings { DacLeakage = 0.25 })
                    return false;
            }
            return true;
        }, "no stale DigiBoost after missing, null or empty Playback");

        r.Check("explicit standard filter caps override a legacy switch in either order", () =>
        {
            string path = Path.Combine(env.Scratch, "standard-caps.json");
            File.WriteAllText(path, """{"Playback":{"EnableOld6581Caps":true,"Caps6581":0},"Compared":{"Caps6581":0,"EnableOld6581Caps":true}}""");
            AppConfiguration config = AppConfigStore.LoadFrom(path).Config;
            return config.Playback == new SidPlaybackSettings() && config.Compared == config.Playback
                && JsonSerializer.Deserialize<SidPlaybackSettings>("{}") == config.Playback;
        }, "explicit 0 and the modern default select standard caps");

        r.Check("damaged Unicode in keys, values and extensions is rescued only at startup", () =>
        {
            byte[][] damaged =
            [
                """{"\ud800":1}"""u8.ToArray(),
                """{"Playback":{"\udfff":true}}"""u8.ToArray(),
                """{"Compared":{"\ud800":1}}"""u8.ToArray(),
                """{"Extra":{"\ud800":1}}"""u8.ToArray(),
                """{"Extra":[{"key":"\udfff"}]}"""u8.ToArray(),
                [.. "{\"Unknown\":\""u8, 0xff, .. "\"}"u8],
                [0xff, 0xfe, 0x7b, 0, 0x7d],
            ];
            for (int i = 0; i < damaged.Length; i++)
            {
                string path = Path.Combine(env.Scratch, $"damaged-encoding-{i}.json");
                var config = AppConfigStore.LoadFrom(path).Config;
                config.Volume = 0.3f;
                File.WriteAllBytes(path, damaged[i]);
                try { AppConfigStore.SaveTo(path, config); return false; }
                catch (IOException) { }
                if (!File.ReadAllBytes(path).SequenceEqual(damaged[i]) || File.Exists(path + ".bad")
                    || AppConfigStore.LoadFrom(path).Result != AppConfigStore.ConfigLoadResult.Corrupt
                    || File.Exists(path) || !File.ReadAllBytes(path + ".bad").SequenceEqual(damaged[i]))
                    return false;
            }
            return true;
        }, "saving protects original bytes, loading backs them up without a fatal decoder error");

        r.Check("valid BOM encodings and paired surrogates survive a settings edit", () =>
        {
            const string text = """{"Volume":0.4,"Extra":{"\ud83d\udcbe":"Müller","a":1,"A":2}}""";
            foreach (Encoding enc in new Encoding[] { Encoding.UTF8, Encoding.Unicode, Encoding.BigEndianUnicode,
                         Encoding.UTF32, new UTF32Encoding(true, true) })
            {
                string path = Path.Combine(env.Scratch, $"encoded-settings-{enc.CodePage}.json");
                File.WriteAllText(path, text, enc);
                var (config, result) = AppConfigStore.LoadFrom(path);
                if (result != AppConfigStore.ConfigLoadResult.Loaded || config.Volume != 0.4f)
                    return false;
                config.Volume = 0.6f;
                AppConfigStore.SaveTo(path, config);
                using var saved = JsonDocument.Parse(File.ReadAllText(path));
                var extra = saved.RootElement.GetProperty("Extra");
                if (extra.GetProperty("\U0001F4BE").GetString() != "Müller"
                    || extra.GetProperty("a").GetInt32() != 1 || extra.GetProperty("A").GetInt32() != 2
                    || AppConfigStore.LoadFrom(path).Config.Volume != 0.6f)
                    return false;
            }
            return true;
        }, "valid UTF-8/16/32 settings retain unfamiliar fields verbatim in meaning");

        r.Check("duplicate settings are protected at startup and when another editor introduces them", () =>
        {
            string path = Path.Combine(env.Scratch, "ambiguous-settings.json");
            File.WriteAllText(path, """{"volume":0.5,"Extension":{"a":1,"A":2}}""");
            var (config, result) = AppConfigStore.LoadFrom(path);
            if (result != AppConfigStore.ConfigLoadResult.Loaded || config.Volume != 0.5f)
                return false;
            config.AutoAdvance = false;
            foreach (string json in new[]
            {
                """{"Volume":1,"volume":0.25}""",
                """{"Playback":{},"PLAYBACK":{}}""",
                """{"Playback":{"FilterEnabled":true,"filterenabled":false}}""",
                """{"Compared":{"DigiBoost":false,"DigiBoost":true}}"""
            })
            {
                File.WriteAllText(path, json);
                if (AppConfigStore.LoadFrom(path).Result == AppConfigStore.ConfigLoadResult.Loaded)
                    return false;
                try { AppConfigStore.SaveTo(path, config); return false; }
                catch (IOException) { }
                if (!File.Exists(path) || File.ReadAllText(path) != json || File.Exists(path + ".bad"))
                    return false;
            }
            return true;
        }, "conflicting keys are reported before the first edit, unrelated extension fields stay independent");

        r.Check("a detached tune cannot erase a competing resume point when its subtune changes", () =>
        {
            string path = Path.Combine(env.Scratch, "unplugged-settings.json");
            string first = Path.Combine(env.Scratch, "online.sid");
            string second = Path.Combine(env.Scratch, "still-online.sid");
            File.WriteAllBytes(first, Fixtures.SilentPsid());
            File.WriteAllBytes(second, Fixtures.SilentPsid());
            AppConfigStore.SaveTo(path, new() { LastSidFile = first, LastSubtune = 1 });
            AppConfiguration a = AppConfigStore.LoadFrom(path).Config, b = AppConfigStore.LoadFrom(path).Config;
            b.LastSidFile = second;
            b.LastSubtune = 2;
            AppConfigStore.SaveTo(path, b);
            File.Move(first, first + ".moved");
            a.LastSubtune = 3;
            a.ResumeSelected = true;
            a.Volume = 0.75f;
            // Simulate a temporary conflict, then retry after the file is repaired.
            string valid = File.ReadAllText(path);
            File.WriteAllText(path, """{"volume":0.2,"Volume":0.1}""");
            try { AppConfigStore.SaveTo(path, a); return false; }
            catch (IOException) { }
            if (!a.ResumeSelected || a.LastSidFile != first || a.LastSubtune != 3)
                return false;
            File.WriteAllText(path, valid);
            AppConfigStore.SaveTo(path, a);
            var c = AppConfigStore.LoadFrom(path).Config;
            return !a.ResumeSelected && c.LastSidFile == second && c.LastSubtune == 2 && c.Volume == 0.75f;
        }, "a missing local path is not a request to discard a valid resume point");

        r.Check("an unchanged save validates the file without replacing it", () =>
        {
            string path = Path.Combine(env.Scratch, "unchanged-settings.json");
            var config = AppConfigStore.LoadFrom(path).Config;
            AppConfigStore.SaveTo(path, config);
            File.SetLastWriteTimeUtc(path, new DateTime(2010, 1, 1, 0, 0, 0, DateTimeKind.Utc));
            DateTime stamp = File.GetLastWriteTimeUtc(path);
            long before = GC.GetAllocatedBytesForCurrentThread();
            for (int i = 0; i < 50; i++)
                AppConfigStore.SaveTo(path, config);
            long bytes = GC.GetAllocatedBytesForCurrentThread() - before;
            Console.WriteLine($"          50 unchanged saves allocated {bytes / 50:N0} B on average");
            if (File.GetLastWriteTimeUtc(path) != stamp)
                return false;
            File.Delete(path);
            AppConfigStore.SaveTo(path, config);
            if (!File.Exists(path))
                return false;
            File.WriteAllText(path, "{broken");
            try { AppConfigStore.SaveTo(path, config); return false; }
            catch (IOException) { return File.ReadAllText(path) == "{broken"; }
        }, "50 unchanged saves keep the stamp, deletion is repaired and malformed JSON raises a warning");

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
