using System.Reflection;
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

/// <summary>The managed and native struct layouts, which disagree silently.</summary>
internal static class AbiChecks
{
    public static void Run(CheckRunner r, TestEnv env)
    {
        if (!r.Section("Native ABI", Needs.Player))
            return;

        // The ABI version and the four struct sizes are not checked here: the runner
        // creates a player before any section, and its constructor refuses a bridge
        // that disagrees on any of them, so the run ends at exit code 2 with the
        // handshake's own message. Three checks here repeated that and could only pass.

        r.Check("the new tunables sit at the end of the struct",
            () => (int)Marshal.OffsetOf<NativeSidSettings>(nameof(NativeSidSettings.DacLeakage)) == 72
                && (int)Marshal.OffsetOf<NativeSidSettings>(nameof(NativeSidSettings.NoiseLevel)) == 96
                && (int)Marshal.OffsetOf<NativeSidSettings>(nameof(NativeSidSettings.StrongPulseSaw)) == 100
                && (int)Marshal.OffsetOf<NativeSidSettings>(nameof(NativeSidSettings.FilterEnabled)) == 104,
            "DacLeakage at offset 72 and NoiseLevel at 96 and StrongPulseSaw at 100 and FilterEnabled at 104, so every pre-existing field keeps its offset");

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
            return imports.Length == 37;
        }, "all 37 imports, one per SIDFP_API export in sidfp_bridge.h, resolve without being called");

        r.Check("the tune-info struct still agrees field for field", () =>
        {
            // SidFpTuneInfo is passed by raw pointer too, and grew a tail in ABI 5. If the
            // layouts drifted, the appended fields read adjacent memory rather than failing.
            using var probe = new SidPlayer(env.Roms);
            probe.LoadSidFile(env.TunePath);
            SidTuneInfo info = probe.CurrentInfo;

            Console.WriteLine($"          songs={info.Songs} declared={info.SidChips} installed={info.InstalledSids} " +
                $"requested={info.SidModel1} effective={info.EffectiveSidModel1} md5len={info.Md5.Length}");

            // The tail appended in ABI 8: zero for a file without lengths of its own.
            string v5 = Path.Combine(env.Scratch, "abi-v5.sid");
            File.WriteAllBytes(v5, Fixtures.PsidV5WithSongLengths());
            probe.LoadSidFile(v5);
            uint fileLength = probe.CurrentInfo.FileSongLengthMs;
            Console.WriteLine($"          a PSID v5 file's own length: {fileLength} ms");

            return info.Songs > 0
                && info.InstalledSids > 0
                && info.InstalledSids <= 3
                && info.EffectiveSidModel1 is "6581" or "8580"
                && info.Md5.Length == 32
                && (info.FileSongLengthMs == 0 || !env.TuneIsReal || info.Format.Contains("v5", StringComparison.Ordinal))
                && fileLength == 7500;
        }, "songs, installed SID count, a real effective model name, a 32-character MD5, and 7500 ms from a PSID v5 file's own table");
    }
}
