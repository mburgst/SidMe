using SidMe.Checks.Harness;
using SidMe.Checks.Sections;
using SidMe.Config;

// Console check runner for the parts of this project that break silently: the
// managed SID engine, the builder lifetime across an engine switch,
// settings clamping, old-config migration, the PCM cache render, the HVSC lookup.
// Run it after building the miniaudio device library:
//
//   dotnet run --project tests/SidMe.Checks -- [tune.sid] [options]
//
//   --only <text>       run only the sections whose title contains <text>
//   --no-roms           pretend there are no C64 ROMs
//   --synthetic-tune    use the built-in synthetic PSID even when a real tune exists
//   --no-realtime       skip the wall-clock timing checks (implied by CI=true)
//
// No ROMs, tune or HVSC are required: what is missing is substituted or its
// checks are skipped, so the suite also runs on a bare CI runner.
// Exit code 0 nothing failed, 1 something failed, 2 the bridge could not be
// loaded, 3 the command line was not understood.

// Before anything else: the checks drive the same session code as the TUI, and
// that saves settings.json. Without this a check run replaced the user's real
// settings with defaults. The real path is read through the app itself, before
// the override, so an inherited SIDFP_CONFIG_DIR resolves the same way.
string realConfig = AppConfigStore.ConfigPath;
DateTime? realConfigStamp = File.Exists(realConfig) ? File.GetLastWriteTimeUtc(realConfig) : null;

// Strict, because a mistake used to run the wrong thing quietly: "--only --no-roms"
// took the option as the filter, and a second --only value became the tune path.
string[] flags = ["--no-roms", "--synthetic-tune", "--no-realtime"];
string? only = null;
List<string> rest = new();
for (int i = 0; i < args.Length; i++)
{
    if (args[i] == "--only")
    {
        if (only is not null || i + 1 >= args.Length || args[i + 1].StartsWith("--", StringComparison.Ordinal))
            return Usage("--only takes one section name, once.");
        only = args[++i];
    }
    else if (args[i].StartsWith("--", StringComparison.Ordinal) && !flags.Contains(args[i]))
    {
        return Usage($"unknown option {args[i]}.");
    }
    else if (!args[i].StartsWith("--", StringComparison.Ordinal) && rest.Any(a => !a.StartsWith("--", StringComparison.Ordinal)))
    {
        return Usage($"only one tune can be given; {args[i]} is a second.");
    }
    else
    {
        rest.Add(args[i]);
    }
}

// After the arguments, so a command-line error leaves no empty sandbox behind:
// the cleanup below is only registered once the run goes ahead. Nothing above
// touches the configuration.
string configSandbox = Directory.CreateTempSubdirectory("sidfp-checks-config-").FullName;
Environment.SetEnvironmentVariable(AppConfigStore.ConfigDirectoryVariable, configSandbox);

TestEnv env = TestEnv.Discover(rest, configSandbox, realConfig, realConfigStamp);
AppDomain.CurrentDomain.ProcessExit += (_, _) =>
{
    try { Directory.Delete(configSandbox, recursive: true); } catch { /* best effort */ }
    try { Directory.Delete(env.Scratch, recursive: true); } catch { /* best effort */ }
};
env.Describe();

// The independent engine checks can run on a machine without miniaudio.
if (!string.Equals(only, "SidPlayFpNet", StringComparison.OrdinalIgnoreCase))
{
    try
    {
        using var probe = new SidMe.SidPlayer(env.Roms);

        // miniaudio's null backend plays silently in real time when there is no audio
        // device at all, so timing checks against it say nothing about audio.
        if (probe.AudioBackend == "Null" && env.RealtimeAudio)
        {
            env = env with { RealtimeAudio = false };
            Console.WriteLine("Audio: no audio device (miniaudio's null backend), timing checks skipped");
        }
    }
    catch (Exception ex) when (ex is InvalidOperationException or DllNotFoundException or EntryPointNotFoundException)
    {
        Console.WriteLine();
        Console.ForegroundColor = ConsoleColor.Red;
        Console.WriteLine("Cannot create a player: " + ex.Message);
        Console.ResetColor();
        Console.WriteLine("Build the miniaudio device library FIRST, then the managed app:");
        Console.WriteLine("  ./scripts/build-native-unix.sh      (or build-native-windows.ps1 on Windows)");
        Console.WriteLine($"  dotnet build {Path.Combine("tests", "SidMe.Checks")}");
        Console.WriteLine("The device library is copied into this project's output by a post-build step, so");
        Console.WriteLine("building the checks before the library exists leaves nothing to load.");
        return 2;
    }
}

var runner = new CheckRunner(env, only);

PlayerIntegrationChecks.Run(runner, env);
ManagedEngineChecks.Run(runner, env);
PcmSamplesChecks.Run(runner, env);
SettingsChecks.RunSettings(runner, env);
SettingsChecks.RunEmulationEngineSwitching(runner, env);
SettingsChecks.RunSettingsModel(runner, env);
ConfigChecks.Run(runner, env);
LifetimeChecks.Run(runner, env);
AppChecks.RunAppLogic(runner, env);
AppChecks.RunPlayerSession(runner, env);
PlaybackTransitionChecks.Run(runner, env);
MalformedInputChecks.Run(runner, env);
PlaybackChecks.Run(runner, env);
CacheChecks.Run(runner, env);
MeasureChecks.Run(runner, env);
CompareChecks.Run(runner, env);
MediaChecks.Run(runner, env);
GuiChecks.Run(runner, env);
HvscChecks.RunHvscLookupSyntheticCollection(runner, env);
HvscChecks.RunHvscDatabases(runner, env);
HvscDownloadChecks.Run(runner, env);

// Last, so it sees everything the run did.
if (runner.Section("Isolation"))
{
    runner.Check("the run left the user's own settings.json untouched", () =>
        AppConfigStore.ConfigPath.StartsWith(env.ConfigSandbox, StringComparison.Ordinal)
        && (File.Exists(env.RealConfig) ? File.GetLastWriteTimeUtc(env.RealConfig) : (DateTime?)null) == env.RealConfigStamp,
        "settings were written to the sandbox only, and the real file's timestamp did not move");
}

return runner.Summarize();

static int Usage(string problem)
{
    Console.Error.WriteLine(problem);
    Console.Error.WriteLine("usage: SidMe.Checks [tune.sid] [--only <section>] [--no-roms] [--synthetic-tune] [--no-realtime]");
    // Not 2: that tells the reader to rebuild the miniaudio device library, which a typo in
    // an option does not call for.
    return 3;
}
