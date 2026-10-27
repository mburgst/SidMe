using SidFpNet10Player.Config;
using SidFpNet10Player.Model;

namespace SidFpNet10Player.Checks.Harness;

/// <summary>What this machine offers the checks, found once at startup.</summary>
/// <param name="TuneIsReal">False when no tune was found and a synthetic PSID, a held triangle note, stands in.</param>
internal sealed record TestEnv(
    RomSet Roms,
    string TunePath,
    bool TuneIsReal,
    string? HvscRoot,
    bool RealtimeAudio,
    string Scratch,
    string RealConfig,
    DateTime? RealConfigStamp,
    string ConfigSandbox)
{
    /// <summary>
    /// Discovers ROMs, a tune and the HVSC root. Nothing here is required: without
    /// ROMs the player runs PSID tunes on its built-in replacement KERNAL, and
    /// without a tune a synthetic PSID is written. Only the checks that
    /// genuinely need the real HVSC or a real-time audio device are skipped.
    /// </summary>
    public static TestEnv Discover(IReadOnlyList<string> args, string configSandbox, string realConfig, DateTime? realConfigStamp)
    {
        bool noRoms = args.Contains("--no-roms");
        string? tuneArgument = args.FirstOrDefault(a => !a.StartsWith("--", StringComparison.Ordinal));

        RomSet roms = noRoms
            ? new RomSet(null, null, null, "(--no-roms)")
            : RomLocator.Locate();

        string scratch = Directory.CreateTempSubdirectory("sidfp-checks-").FullName;
        // Gated on STIL.txt itself, which every real-HVSC check reads; a DOCUMENTS
        // folder without it would have failed them instead of skipping.
        string? hvscRoot = AppConfigStore.DefaultHvscRootFolder is string root && File.Exists(Path.Combine(root, "DOCUMENTS", "STIL.txt")) ? root : null;

        string? tune = args.Contains("--synthetic-tune") ? null : tuneArgument ?? Fixtures.FindTune();
        bool tuneIsReal = tune is not null;
        if (tune is null)
        {
            tune = Path.Combine(scratch, "synthetic.sid");
            File.WriteAllBytes(tune, Fixtures.AudiblePsid());
        }

        // GitHub Actions and most CI systems set CI=true. Their runners have no
        // sound card, and their scheduling makes underrun and drift numbers noise.
        bool realtime = !string.Equals(Environment.GetEnvironmentVariable("CI"), "true", StringComparison.OrdinalIgnoreCase)
            && !args.Contains("--no-realtime");

        return new TestEnv(roms, tune, tuneIsReal, hvscRoot, realtime, scratch, realConfig, realConfigStamp, configSandbox);
    }

    /// <summary>Null when everything in <paramref name="needs"/> is available, otherwise why not.</summary>
    public string? Missing(Needs needs)
    {
        if (needs.HasFlag(Needs.Hvsc) && HvscRoot is null)
            return "no HVSC collection with DOCUMENTS/STIL.txt was found";
        if (needs.HasFlag(Needs.RealtimeAudio) && !RealtimeAudio)
            return "needs a real-time audio device; skipped on CI and with --no-realtime";
        return null;
    }

    public void Describe()
    {
        Console.WriteLine($"ROMs : {(Roms.HasKernal ? Roms.SourceDirectory : "none, using libsidplayfp's built-in KERNAL replacement")}");
        Console.WriteLine($"Tune : {(TuneIsReal ? TunePath : "none found, using a synthetic PSID (a held triangle note)")}");
        Console.WriteLine($"HVSC : {HvscRoot ?? "none"}");
        if (!RealtimeAudio)
            Console.WriteLine("Audio: timing checks skipped (CI or --no-realtime)");
    }
}
