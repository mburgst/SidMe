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

/// <summary>Settings: what the bridge accepts, the engine switch, and the managed model.</summary>
internal static class SettingsChecks
{
    public static void RunSettings(CheckRunner r, TestEnv env)
    {
        if (!r.Section("Settings", Needs.Player))
            return;

        using (var player = new SidPlayer(env.Roms))
        {
            player.LoadSidFile(env.TunePath);

            r.Check("a fresh bridge reports ReSIDfpBuilder's own defaults", () =>
            {
                SidPlaybackSettings s = player.Settings;
                return s.DacLeakage == 1.0 && s.Offset6581 == 1.0 && s.DcbRes == 0.0;
            }, "DacLeakage 1.0, Offset6581 1.0, DcbRes 0.0, matching libsidplayfp");

            r.Check("settings round-trip through the native bridge unchanged", () =>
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

            r.Check("out-of-range values are clamped, not passed through", () =>
            {
                SidPlaybackSettings s = player.Settings;
                s.DacLeakage = 5.0;
                s.Offset6581 = -2.0;
                s.DcbRes = 42.0;
                player.ApplySettings(s);

                SidPlaybackSettings back = player.Settings;
                return back.DacLeakage == 1.0 && back.Offset6581 == 0.0 && back.DcbRes == 1.0;
            }, "clamped into 0.0..1.0");

            r.Check("an unsupported extra-SID address is rejected", () =>
                SidPlaybackSettings.NormalizeExtraSidAddress(0xd410) == 0
                && SidPlaybackSettings.NormalizeExtraSidAddress(0xc000) == 0
                && SidPlaybackSettings.NormalizeExtraSidAddress(0xd420) == 0xd420
                && SidPlaybackSettings.NormalizeExtraSidAddress(0xdf00) == 0xdf00,
                "only $d400-$d7ff and $de00-$dfff on 0x20 boundaries, which is what libsidplayfp's c64::addExtraSid accepts");
        }
    }

    public static void RunEmulationEngineSwitching(CheckRunner r, TestEnv env)
    {
        if (!r.Section("Emulation engine switching", Needs.Player))
            return;

        // recreateBuilder() used to free the outgoing sidbuilder while libsidplayfp's
        // Player still held sidemu pointers into it. The next Player::config then ran
        // sidRelease() -> s->builder()->unlock(s) over freed memory. Both reachable
        // orderings are driven here.
        r.Check("switching the engine with a tune loaded keeps a working engine", () =>
        {
            using var player = new SidPlayer(env.Roms);
            player.LoadSidFile(env.TunePath);
            for (int i = 0; i < 6; i++)
            {
                SidPlaybackSettings s = player.Settings;
                s.EmulationEngine = i % 2 == 0 ? 1 : 0;
                player.ApplySettings(s);
                if (player.AudioDebug.InstalledSids == 0) return false;
            }
            return true;
        }, "installedSids stays above zero after every switch");

        r.Check("switching the engine before loading a tune keeps a working engine", () =>
        {
            using var player = new SidPlayer(env.Roms);
            for (int i = 0; i < 4; i++)
            {
                SidPlaybackSettings s = player.Settings;
                s.EmulationEngine = i % 2;
                player.ApplySettings(s);
                player.LoadSidFile(env.TunePath);
                if (player.AudioDebug.InstalledSids == 0) return false;
            }
            return true;
        }, "installedSids stays above zero after every load");
    }

    public static void RunSettingsModel(CheckRunner r, TestEnv env)
    {
        if (!r.Section("Settings model", Needs.None))
            return;

        r.Check("settings are compared by value, so an unchanged config screen applies nothing", () =>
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

        r.Check("every config screen option steps exactly as the old editor did", () =>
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

        r.Check("the 0.0 to 1.0 tunables stay exactly on the 0.05 grid", () =>
        {
            // Repeated double additions used to drift: ten steps down from 0.5 stored
            // 6.9e-17, which the screen showed as 0.00 while the bridge got non-zero.
            double v = 0.5;
            for (int i = 0; i < 10; i++) v = SidFpNet10Player.Tui.ConfigOptions.StepUnit(v, -1);
            if (v != 0.0) return false;
            for (int i = 0; i < 7; i++) v = SidFpNet10Player.Tui.ConfigOptions.StepUnit(v, +1);
            return v == 0.35 && SidFpNet10Player.Tui.ConfigOptions.StepUnit(1.0, +1) == 1.0;
        }, "0.5 down ten times is exactly 0.0, up seven times is exactly 0.35, and 1.0 stays 1.0");

        r.Check("the power-on delay steps through 0 and stays on the 256 grid", () =>
        {
            static int Step(int v, int d) => SidFpNet10Player.Tui.ConfigOptions.StepPowerOnDelay(v, d);
            return Step(-1, +1) == 0 && Step(0, +1) == 256 && Step(256, -1) == 0 && Step(0, -1) == -1
                && Step(-1, -1) == -1 && Step(0x1f00, +1) == 0x1fff && Step(0x1fff, +1) == 0x1fff
                && Step(0x1fff, -1) == 0x1f00;
        }, "-1 <-> 0 <-> 256 ... 0x1f00 <-> 0x1fff, with no jump from 256 straight to -1");
    }
}
