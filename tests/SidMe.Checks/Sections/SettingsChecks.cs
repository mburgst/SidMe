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

            r.Check("a fresh bridge's defaults are the app's defaults, field for field", () =>
            {
                // The bridge's defaultSettings and the managed initializers are written
                // twice, in two languages; a setting added to one only would start out
                // different in a settings.json than in a fresh bridge.
                SidPlaybackSettings native = player.Settings;
                var managed = new SidPlaybackSettings();
                foreach (var property in typeof(SidPlaybackSettings).GetProperties())
                {
                    if (!Equals(property.GetValue(native), property.GetValue(managed)))
                        Console.WriteLine($"          {property.Name}: bridge {property.GetValue(native)}, app {property.GetValue(managed)}");
                }
                return native == managed && native.DacLeakage == 1.0 && native.NoiseLevel == 5;
            }, "the two compare equal, with ReSIDfpBuilder's DAC leakage 1.0 and libresidfp's noise level 5 among them");

            r.Check("every option the config screen can change reaches the bridge and comes back", () =>
            {
                // The round trip used to cover 6 of the 20 fields: a mapping lost in
                // ToNative or FromNative for any other, the engine or the SID model say,
                // passed. One step of every row, compared as a whole record.
                using var bare = new SidPlayer(env.Roms);
                var defaults = new SidPlaybackSettings();
                bool ok = true;
                foreach (var option in ConfigOptions.All)
                {
                    SidPlaybackSettings changed = option.Change(defaults, +1);
                    if (changed == defaults)
                        changed = option.Change(defaults, -1);
                    bare.ApplySettings(changed);
                    if (bare.Settings != SidPlaybackSettings.Normalize(changed))
                    {
                        Console.WriteLine($"          {option.Label} did not come back as set");
                        ok = false;
                    }
                }
                return ok;
            }, "for every row, the settings read back from the bridge equal the ones applied");

            r.Check("the bridge clamps what it is given itself", () =>
            {
                // The app normalises before it hands anything over, so the bridge's own
                // clamps were never reached by a check; emptying them passed.
                using var bare = new SidPlayer(env.Roms);
                NativeSidSettings raw = new SidPlaybackSettings().ToNative();
                raw.NoiseLevel = -3;
                raw.Caps6581 = 9;
                raw.CombinedWaveformsStrength = -3;
                raw.DacLeakage = 7.5;
                raw.PowerOnDelay = 99999;
                raw.EmulationEngine = 5;
                raw.DefaultC64Model = 12;
                if (SidFpNative.sidfp_set_settings(bare.NativeHandle, in raw) < 0
                    || SidFpNative.sidfp_get_settings(bare.NativeHandle, out NativeSidSettings back) < 0)
                    return false;

                raw.NoiseLevel = 42;
                if (SidFpNative.sidfp_set_settings(bare.NativeHandle, in raw) < 0
                    || SidFpNative.sidfp_get_settings(bare.NativeHandle, out NativeSidSettings high) < 0)
                    return false;

                Console.WriteLine($"          noise {back.NoiseLevel} and {high.NoiseLevel}, caps {back.Caps6581}, waveforms {back.CombinedWaveformsStrength}, leakage {back.DacLeakage}, delay {back.PowerOnDelay}, engine {back.EmulationEngine}, C64 {back.DefaultC64Model}");
                return back.NoiseLevel == 0 && high.NoiseLevel == 8 && back.Caps6581 == 2 && back.CombinedWaveformsStrength == 0
                    && back.DacLeakage == 1.0 && back.PowerOnDelay == SidPlaybackSettings.MaxPowerOnDelay
                    && back.EmulationEngine == 1 && back.DefaultC64Model == 4;
            }, "noise -3 and 42 come back as 0 and 8, and every other out-of-range value at its nearest bound");

            r.Check("settings round-trip through the native bridge unchanged", () =>
            {
                SidPlaybackSettings s = player.Settings;
                s.DacLeakage = 0.35;
                s.Offset6581 = 0.70;
                s.DcbRes = 0.90;
                s.Filter6581Curve = 0.25;
                s.Caps6581 = 2;
                s.NoiseLevel = 7;
                s.StrongPulseSaw = true;
                player.ApplySettings(s);

                SidPlaybackSettings back = player.Settings;
                return back.DacLeakage == 0.35 && back.Offset6581 == 0.70
                    && back.DcbRes == 0.90 && back.Filter6581Curve == 0.25
                    && back.Caps6581 == 2 && back.NoiseLevel == 7 && back.StrongPulseSaw;
            }, "every value read back exactly as written");

            r.Check("out-of-range values are clamped, not passed through", () =>
            {
                SidPlaybackSettings s = player.Settings;
                s.DacLeakage = 5.0;
                s.Offset6581 = -2.0;
                s.DcbRes = 42.0;
                s.Caps6581 = 9;
                s.NoiseLevel = 42;
                player.ApplySettings(s);
                SidPlaybackSettings back = player.Settings;

                return back.DacLeakage == 1.0 && back.Offset6581 == 0.0 && back.DcbRes == 1.0
                    && back.Caps6581 == 2 && back.NoiseLevel == 8;
            }, "clamped into 0.0..1.0, caps to 0..2, the noise level to 0..8");

            r.Check("the background noise level reaches ReSIDfp", () =>
            {
                // libresidfp 1.3 replaced the dithering with a high-passed noise floor.
                // A silent tune leaves the noise as the whole output, so the top level
                // has to be far louder than the bottom one.
                (double quiet, double quietMean) = RenderSpread(env, Fixtures.SilentPsid(), s => s with { NoiseLevel = 1 }, "noise-1");
                (double off, _) = RenderSpread(env, Fixtures.SilentPsid(), s => s with { NoiseLevel = 0 }, "noise-0");
                (double loud, double loudMean) = RenderSpread(env, Fixtures.SilentPsid(), s => s with { NoiseLevel = 8 }, "noise-8");
                Console.WriteLine($"          spread of a silent tune without noise: {off:0.00}, at noise level 1: {quiet:0.00} (mean {quietMean:0.00}), at 8: {loud:0.00} (mean {loudMean:0.00})");
                return off == 0 && loud > 1.0 && loud > quiet * 8;
            }, "no spread at all at level 0, and a silent tune's spread at level 8 is above 1 and more than eight times that at level 1");

            r.Check("the 6581 filter caps reach ReSIDfp", () =>
            {
                // A filtered note on a forced 6581: the caps set where the filter cuts
                // off, so each of the three has to come out at a different level.
                double[] level = [.. new[] { 0, 1, 2 }.Select(caps => RenderSpread(env, Fixtures.FilteredPsid(),
                    s => s with { DefaultSidModel = 0, ForceSidModel = true, Caps6581 = caps }, $"caps-{caps}").Spread)];
                Console.WriteLine($"          spread of a filtered 6581 note with 470pF: {level[0]:0}, 2200pF: {level[1]:0}, 330pF: {level[2]:0}");
                static bool Apart(double a, double b) => Math.Abs(a - b) > 0.02 * Math.Max(a, b);
                return level.All(v => v > 100) && Apart(level[0], level[1]) && Apart(level[0], level[2]) && Apart(level[1], level[2]);
            }, "the spread differs by more than 2% between each pair of 470pF, 2200pF and 330pF");

            r.Check("the filter can be switched off on both engines", () =>
            {
                bool ok = true;
                for (int engine = 0; engine < 2; engine++)
                {
                    double[] level = [.. new[] { true, false }.Select(on => RenderSpread(env, Fixtures.FilteredPsid(),
                        s => s with { EmulationEngine = engine, FilterEnabled = on }, $"filter-{engine}-{on}").Spread)];
                    Console.WriteLine($"          {SettingsLabels.EmulationEngines[engine]}, spread of a filtered note: {level[0]:0} with the filter, {level[1]:0} without");
                    ok &= level[0] > 100 && Math.Abs(level[0] - level[1]) > 0.05 * level[0];
                }
                return ok;
            }, "a filtered note comes out at another level without it");

            r.Check("X and Y are cleared before a tune's init when asked for", () =>
            {
                double[] level = [.. new[] { false, true }.Select(clear => RenderSpread(env, Fixtures.VolumeFromXPsid(),
                    s => s with { ClearXyBeforeInit = clear, NoiseLevel = 0 }, $"xy-{clear}").Spread)];
                Console.WriteLine($"          spread of a tune that takes its volume from X: {level[0]:0} as is, {level[1]:0} cleared");
                return level[1] > 100 && level[0] != level[1];
            }, "a tune that depends on X plays differently");

            r.Check("strong pulse+saw reaches ReSIDfp", () =>
            {
                // Both waveform bits on a forced 6581, at half pulse width.
                double[] level = [.. new[] { false, true }.Select(strong => RenderSpread(env, Fixtures.PulseSawPsid(),
                    s => s with { DefaultSidModel = 0, ForceSidModel = true, StrongPulseSaw = strong }, $"strong-{strong}").Spread)];
                Console.WriteLine($"          spread of a 6581 pulse+saw note: {level[0]:0} normal, {level[1]:0} strong");
                return level[1] > level[0] * 2;
            }, "a pulse+saw note is louder with it on");

            r.Check("a tune for the FM OPL chip is heard", () =>
            {
                // libsidplayfp 3.2 emulates the Sound Expander; before, such a tune was refused.
                double level = RenderSpread(env, Fixtures.PsidV5WithFmOpl(), s => s, "fm-opl").Spread;
                Console.WriteLine($"          spread of an OPL note over a silent SID: {level:0}");
                return level > 100;
            }, "a note played only on the OPL chip renders well above the SID's noise floor");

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
                d with { ClearXyBeforeInit = true }, d with { FilterEnabled = false },
                d with { Filter6581Curve = 0.55 }, d with { Filter6581Range = 0.55 }, d with { Filter8580Curve = 0.55 },
                d with { Caps6581 = 1 }, d with { CombinedWaveformsStrength = 1 },
                d with { StrongPulseSaw = true },
                d with { DacLeakage = 1.0 }, d with { Offset6581 = 1.0 }, d with { DcbRes = 0.05 },
                d with { NoiseLevel = 6 },
            ];
            SidPlaybackSettings[] left =
            [
                d with { EmulationEngine = 1 }, d with { DefaultC64Model = 4 }, d with { ForceC64Model = true },
                d with { DefaultSidModel = 1 }, d with { ForceSidModel = true }, d with { DigiBoost = true },
                d with { CiaModel = 2 }, d with { SamplingMethod = 0 }, d with { PowerOnDelay = -1 },
                d with { SecondSidAddress = 0xdfe0 }, d with { ThirdSidAddress = 0xdfe0 },
                d with { ClearXyBeforeInit = true }, d with { FilterEnabled = false },
                d with { Filter6581Curve = 0.45 }, d with { Filter6581Range = 0.45 }, d with { Filter8580Curve = 0.45 },
                d with { Caps6581 = 2 }, d with { CombinedWaveformsStrength = 2 },
                d with { StrongPulseSaw = true },
                d with { DacLeakage = 0.95 }, d with { Offset6581 = 0.95 }, d with { DcbRes = 0.0 },
                d with { NoiseLevel = 4 },
            ];

            var options = SidMe.Config.ConfigOptions.All;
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
        }, "the same result as the replaced switch for +1 and -1 on all 23 rows, the caps cycling 470/2200/330pF and the noise level stepping by one");

        r.Check("the 0.0 to 1.0 tunables stay exactly on the 0.05 grid", () =>
        {
            // Repeated double additions used to drift: ten steps down from 0.5 stored
            // 6.9e-17, which the screen showed as 0.00 while the bridge got non-zero.
            double v = 0.5;
            for (int i = 0; i < 10; i++) v = SidMe.Config.ConfigOptions.StepUnit(v, -1);
            if (v != 0.0) return false;
            for (int i = 0; i < 7; i++) v = SidMe.Config.ConfigOptions.StepUnit(v, +1);
            return v == 0.35 && SidMe.Config.ConfigOptions.StepUnit(1.0, +1) == 1.0;
        }, "0.5 down ten times is exactly 0.0, up seven times is exactly 0.35, and 1.0 stays 1.0");

        r.Check("the power-on delay steps through 0 and stays on the 256 grid", () =>
        {
            static int Step(int v, int d) => SidMe.Config.ConfigOptions.StepPowerOnDelay(v, d);
            return Step(-1, +1) == 0 && Step(0, +1) == 256 && Step(256, -1) == 0 && Step(0, -1) == -1
                && Step(-1, -1) == -1 && Step(0x1f00, +1) == 0x1fff && Step(0x1fff, +1) == 0x1fff
                && Step(0x1fff, -1) == 0x1f00;
        }, "-1 <-> 0 <-> 256 ... 0x1f00 <-> 0x1fff, with no jump from 256 straight to -1");
    }

    /// <summary>
    /// The spread about the mean (the RMS of the signal less its DC) of a 1.5 s
    /// render of <paramref name="tune"/> on a fresh player with
    /// <paramref name="configure"/> applied, from 0.6 s on, and that mean. Before
    /// 0.6 s the power-on DC settles through the DC blocker, by an amount that was
    /// measured to differ with the build and with what the process had rendered
    /// before: from 0.1 s, a silent tune came to RMS 2.8 at noise level 1 on
    /// Windows and 20 on Linux. The mean is taken out because the DC blocker works
    /// in fixed point and never removes a positive offset below 64 input units,
    /// which would otherwise sit under the noise. The power-on delay is fixed so two
    /// renders differ only in what was configured.
    /// </summary>
    private static (double Spread, double Mean) RenderSpread(TestEnv env, byte[] tune, Func<SidPlaybackSettings, SidPlaybackSettings> configure, string name)
    {
        string sid = Path.Combine(env.Scratch, $"{name}.sid");
        string wav = Path.Combine(env.Scratch, $"{name}.wav");
        File.WriteAllBytes(sid, tune);
        using var player = new SidPlayer(env.Roms);
        player.ApplySettings(configure(player.Settings with { PowerOnDelay = 0 }));
        player.LoadSidFile(sid);
        player.StartCacheRender(TimeSpan.FromSeconds(1.5), wav);
        if (!Fixtures.WaitWhileRendering(player, TimeSpan.FromSeconds(60)).Complete)
            throw new InvalidOperationException($"the {name} render did not complete");

        double[] settled = [.. Fixtures.WavSamples(wav).Select(v => (double)v)];
        settled = settled[(settled.Length * 2 / 5)..];
        double mean = settled.Average();
        return (Math.Sqrt(settled.Average(v => (v - mean) * (v - mean))), mean);
    }
}
