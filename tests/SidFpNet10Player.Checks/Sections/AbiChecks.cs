using System.Reflection;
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

/// <summary>The managed and native struct layouts, which disagree silently.</summary>
internal static class AbiChecks
{
    public static void Run(CheckRunner r, TestEnv env)
    {
        if (!r.Section("Native ABI", Needs.Player))
            return;

        r.Check("bridge loads and reports the expected ABI version",
            () => SidFpNative.sidfp_abi_version() == SidFpNative.ExpectedAbiVersion,
            $"sidfp_abi_version() == {SidFpNative.ExpectedAbiVersion}");

        r.Check("native and managed settings structs are the same size",
            () => SidFpNative.sidfp_settings_size() == Marshal.SizeOf<NativeSidSettings>(),
            $"sidfp_settings_size() == Marshal.SizeOf<NativeSidSettings>() (managed is {Marshal.SizeOf<NativeSidSettings>()})");

        r.Check("the ReSIDfp 3.1 tunables are compiled in",
            () => SidFpNative.sidfp_has_residfp31_tunables() != 0,
            "the bridge was built against libsidplayfp 3.1 or newer");

        r.Check("the ReSIDfp 3.2 tunables are compiled in",
            () => SidFpNative.sidfp_has_residfp32_tunables() != 0,
            "the bridge was built against libsidplayfp 3.2 or newer, as the bootstrap scripts pin");

        r.Check("the new tunables sit at the end of the struct",
            () => (int)Marshal.OffsetOf<NativeSidSettings>(nameof(NativeSidSettings.DacLeakage)) == 72
                && (int)Marshal.OffsetOf<NativeSidSettings>(nameof(NativeSidSettings.NoiseLevel)) == 96,
            "DacLeakage at offset 72 and NoiseLevel at 96, so every pre-existing field keeps its offset");

        r.Check("every managed import binds to an export of the loaded bridge", () =>
        {
            // The export script compares the header with the library and the
            // handshake compares versions and sizes; nothing compared the managed
            // imports with the exports. An import that is only called on a rare path
            // (sidfp_last_create_error runs only when a player cannot be created)
            // would have failed for the first time on a user's machine. The
            // LibraryImport stubs call generated P/Invoke methods on the same class.
            MethodInfo[] imports = typeof(SidFpNative)
                .GetMethods(BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly)
                .Where(method => (method.Attributes & MethodAttributes.PinvokeImpl) != 0)
                .ToArray();
            foreach (MethodInfo import in imports)
                Marshal.Prelink(import);

            Console.WriteLine($"          {imports.Length} imports bound");
            return imports.Length == 28;
        }, "all 28 imports, one per SIDFP_API export in sidfp_bridge.h, resolve without being called");

        r.Check("the tune-info struct still agrees field for field", () =>
        {
            // SidFpTuneInfo is passed by raw pointer too, and grew a tail in ABI 5. If the
            // layouts drifted, the appended fields read adjacent memory rather than failing.
            using var probe = new SidPlayer(env.Roms);
            probe.LoadSidFile(env.TunePath);
            SidTuneInfo info = probe.CurrentInfo;

            Console.WriteLine($"          songs={info.Songs} declared={info.SidChips} installed={info.InstalledSids} " +
                $"requested={info.SidModel1} effective={info.EffectiveSidModel1} md5len={info.Md5.Length}");

            return info.Songs > 0
                && info.InstalledSids > 0
                && info.InstalledSids <= 3
                && info.EffectiveSidModel1 is "6581" or "8580"
                && info.Md5.Length == 32;
        }, "songs, installed SID count, a real effective model name, and a 32-character MD5");

        r.Check("every struct passed by raw pointer agrees with the native layout", () =>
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
    }
}
