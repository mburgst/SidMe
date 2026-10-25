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

/// <summary>Disposing the player, including while other threads are calling into it.</summary>
internal static class LifetimeChecks
{
    public static void Run(CheckRunner r, TestEnv env)
    {
        if (!r.Section("Player lifetime", Needs.Player))
            return;

        r.Check("disposing twice is safe, and any later use throws ObjectDisposedException", () =>
        {
            // Dispose used to free the native handle before marking the object disposed,
            // so a concurrent caller could pass the guard and then call into freed memory.
            var player = new SidPlayer(env.Roms);
            player.LoadSidFile(env.TunePath);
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

        r.Check("disposing while other threads are inside native calls neither crashes nor corrupts", () =>
        {
            // The guard-then-call sequence used to leave a window: a poller could pass the
            // disposed check, then call into a player Dispose had just destroyed. The
            // SafeHandle now holds a reference across every call, so the destroy waits.
            for (int round = 0; round < 5; round++)
            {
                var player = new SidPlayer(env.Roms);
                player.LoadSidFile(env.TunePath);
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
    }
}
