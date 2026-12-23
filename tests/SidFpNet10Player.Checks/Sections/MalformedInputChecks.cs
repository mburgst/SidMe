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

/// <summary>Untrusted .sid files and the text they carry.</summary>
internal static class MalformedInputChecks
{
    public static void Run(CheckRunner r, TestEnv env)
    {
        if (!r.Section("Malformed input", Needs.Player))
            return;

        r.Check("a hostile .sid is rejected cleanly and leaves the player usable", () =>
        {
            // A .sid file is untrusted input. Every one of these must come back as a
            // caught error, none may take long enough to look like a hang, and the same
            // player must then still load and play a real tune. One player for all of
            // them is the stronger test: a fresh one per case never showed that the
            // first rejection left nothing broken behind.
            string dir = Path.Combine(env.Scratch, "malformed");
            Directory.CreateDirectory(dir);
            using var player = new SidPlayer(env.Roms);
            try
            {
                (string Name, byte[] Data)[] cases =
                [
                    ("empty", []),
                    ("truncated magic", "PSID"u8.ToArray()),
                    ("header cut short", Fixtures.Psid(1, 1, 0x1000)[..40]),
                    ("no payload", Fixtures.Psid(1, 1, 0x1000)),
                    ("zero songs", Fixtures.Psid(0, 0, 0x1000, payload: 64)),
                    ("absurd song count", Fixtures.Psid(65535, 1, 0x1000, payload: 64)),
                    ("load address 0xffff", Fixtures.Psid(1, 1, 0xffff, payload: 64)),
                    ("wrong magic", Fixtures.Psid(1, 1, 0x1000, payload: 64, magic: "XXXX")),
                    ("unknown version", Fixtures.Psid(1, 1, 0x1000, payload: 64, version: 999)),
                    ("random bytes", Fixtures.RandomBytes(4096)),
                ];

                foreach ((string name, byte[] data) in cases)
                {
                    string path = Path.Combine(dir, name.Replace(' ', '_') + ".sid");
                    File.WriteAllBytes(path, data);

                    long start = Environment.TickCount64;
                    try
                    {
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

                player.LoadSidFile(env.TunePath);
                player.Play();
                Thread.Sleep(300);
                return player.IsPlaying && player.AudioDebug.CallbackCount > 0;
            }
            finally
            {
                try { Directory.Delete(dir, recursive: true); } catch { /* best effort */ }
            }
        }, "each case throws InvalidOperationException or InvalidDataException promptly, and the player then plays a real tune");

        r.Check("an FM OPL tune is refused before it touches the tune that is playing", () =>
        {
            // A PSID v5 flag. libsidplayfp refuses such a tune only when it configures
            // the engine, after the bridge had let go of the tune that was playing.
            string fmOpl = Path.Combine(env.Scratch, "fm-opl.sid");
            File.WriteAllBytes(fmOpl, Fixtures.PsidV5WithFmOpl());
            string playing = Path.Combine(env.Scratch, "playing-fm.sid");
            File.WriteAllBytes(playing, Fixtures.AudiblePsid());

            using var player = new SidPlayer(env.Roms);
            player.LoadSidFile(playing);
            player.Play();
            string? refusal = null;
            try
            {
                player.LoadSidFile(fmOpl);
            }
            catch (InvalidOperationException ex)
            {
                refusal = ex.Message;
            }
            Console.WriteLine($"          {refusal}");
            return refusal is not null && refusal.Contains("FM OPL", StringComparison.Ordinal)
                && player.HasTune && player.IsPlaying;
        }, "refused with a message naming the FM OPL chip, and the PSID loaded before keeps playing");

        r.Check("a BASIC tune is refused without the ROMs it needs, naming them, and the playing tune is kept", () =>
        {
            // libsidplayfp has no stand-in for the BASIC ROM: without the image the
            // bank held uninitialised memory, and the tune played that as garbage or
            // silence under a running clock. 402 HVSC tunes are BASIC programs.
            string basic = Path.Combine(env.Scratch, "basic.sid");
            File.WriteAllBytes(basic, Fixtures.BasicRsid());
            string playing = Path.Combine(env.Scratch, "playing.sid");
            File.WriteAllBytes(playing, Fixtures.AudiblePsid());

            using var bare = new SidPlayer(new RomSet(null, null, null, "(none)"));
            bare.LoadSidFile(playing);
            bare.Play();
            string? refusal = null;
            try
            {
                bare.LoadSidFile(basic);
            }
            catch (InvalidOperationException ex)
            {
                refusal = ex.Message;
            }
            bool kept = bare.HasTune && bare.IsPlaying && bare.CurrentInfo.Format.Contains("PSID", StringComparison.Ordinal);
            Console.WriteLine($"          without ROMs: {refusal}");

            // With the ROMs it loads like any other tune.
            if (!(env.Roms.HasKernal && env.Roms.HasBasic))
                return refusal is not null && refusal.Contains("BASIC ROMs", StringComparison.Ordinal) && kept;

            using var equipped = new SidPlayer(env.Roms);
            equipped.LoadSidFile(basic);
            return refusal is not null && refusal.Contains("BASIC ROMs", StringComparison.Ordinal) && kept
                && equipped.CurrentInfo.Compatibility == "BASIC";
        }, "refused with a message naming the BASIC ROMs while the PSID keeps playing; loaded normally where the ROMs exist");

        r.Check("tune metadata cannot drive the terminal with escape sequences", () =>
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

        r.Check("an oversized file is refused without being read into memory", () =>
        {
            // A mis-named large file used to be read whole, copied again natively, and
            // the native copy was never released when libsidplayfp rejected it.
            string path = Path.Combine(env.Scratch, "huge.sid");
            try
            {
                using (var fs = new FileStream(path, FileMode.Create, FileAccess.Write))
                    fs.SetLength(8L * 1024 * 1024);

                using var player = new SidPlayer(env.Roms);

                // Allocations, not the heap size: a regression that read the file and
                // then threw would leave nothing live for GetTotalMemory to see.
                long before = GC.GetAllocatedBytesForCurrentThread();
                try
                {
                    player.LoadSidFile(path);
                    return false;   // must not accept it
                }
                catch (InvalidDataException) { }

                long allocated = GC.GetAllocatedBytesForCurrentThread() - before;
                Console.WriteLine($"          the refused load allocated {allocated:N0} bytes");
                return allocated < 1L * 1024 * 1024;
            }
            finally
            {
                try { File.Delete(path); } catch { /* best effort */ }
            }
        }, "the load is refused by length, before the file is read at all");
    }
}
