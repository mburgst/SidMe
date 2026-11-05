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
