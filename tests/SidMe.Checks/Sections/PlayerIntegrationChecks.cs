using System.Reflection;
using System.Runtime.InteropServices;
using SidMe.Checks.Harness;
using SidMe.Model;

namespace SidMe.Checks.Sections;

internal static class PlayerIntegrationChecks
{
    public static void Run(CheckRunner r, TestEnv env)
    {
        if (!r.Section("Player integration", Needs.Player))
            return;

        r.Check("the device imports resolve in the audio library", () =>
        {
            MethodInfo[] imports = typeof(AudioDevice)
                .GetMethods(BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly)
                .Where(method => (method.Attributes & MethodAttributes.PinvokeImpl) != 0)
                .ToArray();
            foreach (MethodInfo import in imports)
                Marshal.Prelink(import);
            return imports.Length == 6;
        }, "every audio import resolves");

        r.Check("the player exposes the installed chips and PSID v5 song lengths", () =>
        {
            using var probe = new SidPlayer(env.Roms);
            probe.LoadSidFile(env.TunePath);
            SidTuneInfo info = probe.CurrentInfo;

            Console.WriteLine($"          songs={info.Songs} declared={info.SidChips} installed={info.InstalledSids} " +
                $"requested={info.SidModel1} effective={info.EffectiveSidModel1} md5len={info.Md5.Length}");

            // Zero for a file without lengths of its own.
            string v5 = Path.Combine(env.Scratch, "abi-v5.sid");
            File.WriteAllBytes(v5, Fixtures.PsidV5WithSongLengths());
            probe.LoadSidFile(v5);
            uint fileLength = probe.CurrentInfo.FileSongLengthMs;
            Console.WriteLine($"          a PSID v5 file's own length: {fileLength} ms");

            return info.Songs > 0
                && info.InstalledSids > 0
                && info.InstalledSids <= VoiceSet.MaxChips
                && info.EffectiveSidModel1 is "6581" or "8580"
                && info.Md5.Length == 32
                && (info.FileSongLengthMs == 0 || !env.TuneIsReal || info.Format.Contains("v5", StringComparison.Ordinal))
                && fileLength == 7500;
        }, "songs, installed SID count, a real effective model name, a 32-character MD5, and 7500 ms from a PSID v5 file's own table");

        r.Check("installed SID addresses include overrides without duplicating a chip", () =>
        {
            string path = Path.Combine(env.Scratch, "configured-chips.sid");
            byte[] sid = Fixtures.SilentPsid();
            File.WriteAllBytes(path, sid);
            using var player = new SidPlayer(env.Roms);
            player.LoadSidFile(path);
            bool Bases(params ushort[] expected)
            {
                if (player.AudioDebug.InstalledSids != expected.Length)
                    return false;
                var info = player.CurrentInfo;
                return info.ConfiguredBases.Count > 0
                    ? info.ConfiguredBases.SequenceEqual(expected)
                    : new[] { info.SidBase1, info.SidBase2, info.SidBase3 }.Take(expected.Length).SequenceEqual(expected);
            }

            var pair = player.Settings with { SecondSidAddress = 0xd420, ThirdSidAddress = 0xd440 };
            player.ApplySettings(pair);
            if (!Bases(0xd400, 0xd420, 0xd440) || player.CurrentInfo.SidChips != 1)
                return false;
            player.ApplySettings(pair with { SecondSidAddress = 0 });
            if (!Bases(0xd400, 0xd440))
                return false;

            player.ApplySettings(pair with { ThirdSidAddress = pair.SecondSidAddress });
            if (!Bases(0xd400, 0xd420))
                return false;

            // A tune can supply the same base as the third-slot override.
            // Suppress it only for this tune, retaining the user's preference.
            player.ApplySettings(pair);
            string stereo = Path.Combine(env.Scratch, "declared-chips.sid");
            sid[5] = 3;
            sid[0x7a] = 0x44;
            File.WriteAllBytes(stereo, sid);
            player.LoadSidFile(stereo);
            if (!Bases(0xd400, 0xd440) || player.CurrentInfo.SidChips != 2 || player.Settings != pair)
                return false;
            player.LoadSidFile(path);
            return Bases(0xd400, 0xd420, 0xd440);
        }, "configured addresses are installed in order, declared addresses take priority and a duplicate occupies only one slot");
    }
}
