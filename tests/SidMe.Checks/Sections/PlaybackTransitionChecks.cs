using SidMe.App;
using SidMe.Checks.Harness;
using SidMe.Config;
using SidMe.Model;

namespace SidMe.Checks.Sections;

/// <summary>Control actions while a different mix or a comparison is rendering.</summary>
internal static class PlaybackTransitionChecks
{
    public static void Run(CheckRunner r, TestEnv env)
    {
        if (!r.Section("Playback transitions", Needs.Player))
            return;

        string tune = Path.Combine(env.Scratch, "transitions.sid");
        File.WriteAllBytes(tune, Fixtures.SilentPsid());
        PlayerSession Open()
        {
            var session = new PlayerSession(new SidPlayer(env.Roms),
                new AppConfiguration { AutoAdvance = false, HvscRootFolder = null }, env.Roms);
            session.Reopen(tune, 1);   // paused, so cursor assertions can be exact
            return session;
        }

        static bool WaitFor(Func<bool> ready) => SpinWait.SpinUntil(ready, TimeSpan.FromSeconds(60));

        r.Check("quitting immediately after a subtune change saves the new selection", () =>
        {
            using (var session = Open())
            {
                session.SelectSubtune(2);
                if (session.Config.LastSubtune != 2 || AppConfigStore.Load().Config.LastSubtune != 1
                    || session.SavePendingSettings() is not null)
                    return false;
            }
            return AppConfigStore.Load().Config.LastSubtune == 2;
        }, "subtune 2 on disk without waiting for the delayed save");

        r.Check("X ends a comparison during a render and leaves the WAV export alone", () =>
        {
            using var session = Open();
            var player = session.Player;
            string path = Path.Combine(env.Scratch, "still-exporting.wav");
            player.StartCacheRender(CacheFiles.DefaultTargetLength, path);
            session.ToggleCompare();
            if (session.Compared is null || !player.CacheInfo.Rendering)
                return false;
            string message = session.CancelRender();
            session.Poll();
            var after = player.CacheInfo;
            return message.StartsWith("Comparison ended", StringComparison.Ordinal)
                && session.Compared is null && !session.IsComparePending && !player.CompareInfo.Active
                && after.Rendering && after.WavPath == path;
        }, "no pending or active B, the same WAV still rendering");

        r.Check("the cache button stops A without ending B", () =>
        {
            using var session = Open();
            session.ToggleCompare();
            session.CancelCacheRender();
            return !session.Player.CacheInfo.Rendering && session.Compared is not null;
        }, "only the requested job stopped");

        r.Check("when B is heard, seek uses B's extent and reports the clamped time", () =>
        {
            using var session = Open();
            var player = session.Player;
            player.StartCacheRender(TimeSpan.FromSeconds(2), null);
            player.StartCompare(player.Settings with { ForceSidModel = true, DefaultSidModel = 1 }, TimeSpan.FromSeconds(12));
            if (!WaitFor(() => player.CacheInfo.Complete && player.CompareInfo.Complete) || !player.SelectCompared(true))
                return false;
            player.SeekCache(TimeSpan.FromSeconds(4));
            string forward = session.Seek(1);
            bool moved = player.CurrentTime == TimeSpan.FromSeconds(9);
            string end = session.Seek(1);
            Console.WriteLine($"          {forward} / {end}");
            return moved && player.CompareInfo.HeardOther && player.CurrentTime == TimeSpan.FromSeconds(12)
                && forward.Contains("00:09.0", StringComparison.Ordinal) && end.Contains("00:12.0", StringComparison.Ordinal);
        }, "from 4 s to 9 s, then to the end of B at 12 s, even though A ends at 2 s");

        r.Check("seeking forward after a voice change can still use the old mix", () =>
        {
            using var session = Open();
            var player = session.Player;
            if (!WaitFor(() => player.CacheInfo.Rendered >= TimeSpan.FromSeconds(15)))
                return false;
            session.Seek(TimeSpan.FromSeconds(10));
            session.ToggleVoice(session.Voices.Voices.First());
            string forward = session.Seek(1);
            if (player.CurrentTime != TimeSpan.FromSeconds(15))
                return false;

            // Catching up with a cursor near the start must not throw away the
            // rest of the playable range before the second seek.
            session.Seek(TimeSpan.FromSeconds(-15));
            if (!WaitFor(() => player.CacheInfo.Rendered >= TimeSpan.FromSeconds(1)))
                return false;
            string caughtUp = session.Seek(TimeSpan.FromSeconds(12));
            Console.WriteLine($"          {forward} / {caughtUp}");
            return !player.IsPlaying && player.CurrentTime == TimeSpan.FromSeconds(12)
                && forward.Contains("00:15.0", StringComparison.Ordinal) && caughtUp.Contains("00:12.0", StringComparison.Ordinal);
        }, "10 s to 15 s immediately, then 0 s to 12 s after the new render reaches the cursor");
    }
}
