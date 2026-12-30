using System.Security.Cryptography;
using SidMe.Checks.Harness;
using SidMe.Model;

namespace SidMe.Checks.Sections;

/// <summary>Offline references from SidMe 1.5.9's C++ renderer, using only synthetic PSID fixtures.</summary>
internal static class ManagedEngineChecks
{
    private static readonly RomSet NoRoms = new(null, null, null, "");

    public static void Run(CheckRunner r, TestEnv env)
    {
        if (!r.Section("SidPlayFpNet"))
            return;

        var fp = new SidPlaybackSettings { PowerOnDelay = 0 };
        var lite = fp with { EmulationEngine = 1 };
        var tuned = fp with
        {
            PowerOnDelay = 333, StrongPulseSaw = true, Caps6581 = 1,
            Filter6581Range = .35, DacLeakage = .7, FilterEnabled = false
        };

        // C++ reference: loadConfigured with the settings below, initMixer(true),
        // then 12 calls to renderChunk. Include the number of interleaved samples
        // before each block to detect a changed chunk boundary as well as a changed sample.
        void Reference(string name, byte[] tune, int song, int rate, SidPlaybackSettings settings,
            ulong mask, string expected, bool reset = false) => r.Check(name, () =>
        {
            using var engine = new SidEngine(tune, song, NoRoms, rate, true, settings, mask);
            if (reset)
            {
                // Both players must be at the same emulation position when reset.
                // The device cursor alone cannot tell how far the renderer got ahead.
                for (int i = 0; i < 12; i++)
                    engine.RenderChunk();
                if (!engine.Reset())
                    throw new InvalidOperationException(engine.Error);
            }
            using var pcm = new MemoryStream();
            using var writer = new BinaryWriter(pcm);
            for (int i = 0; i < 12; i++)
            {
                ReadOnlySpan<short> samples = engine.RenderChunk();
                writer.Write(samples.Length);
                foreach (short sample in samples)
                    writer.Write(sample);
            }
            string actual = Convert.ToHexStringLower(SHA256.HashData(pcm.ToArray()));
            if (actual != expected)
                throw new InvalidDataException($"C++ expected {expected}, managed renderer produced {actual}.");
            return true;
        });

        void Compare(string name, byte[] tune, int song, int rate, string standard, string lightweight, string custom)
        {
            Reference($"C++ PCM for {name} with reSIDfp", tune, song, rate, fp, 0, standard);
            Reference($"C++ PCM for {name} with SIDLite", tune, song, rate, lite, 0, lightweight);
            Reference($"C++ PCM for {name} with tuned reSIDfp and voice 2 muted", tune, song, rate, tuned, 2, custom);
        }

        Compare("filtered sawtooth", Fixtures.FilteredPsid(), 1, 48_000,
            "604a87d8fb52aae9e5e74dd86dd7110ea343572fc05e863f7cc2ca0406b135b5",
            "7002a401e5ebc9bdd4535b0b90b5650fc076b292006423ddae8b49f30c485aef",
            "7c1c8bea3f4c46100ae75802b1e75b89b7740ec0fd34276bfdcabee7dc918bf0");
        Compare("three voices", Fixtures.ThreeVoicePsid(), 2, 44_100,
            "b1a83a75dad601551594ec3636c4b7ba215159c6af06bf0ea655e1615f1700ab",
            "94c45f1c7d1f1b0ae6ad6e974f96d8140eff28f8e127fc168403263fb57950c5",
            "8abe8d007bf7fbd75b327035c3c8e922f3d6cc109c302d8e6baf29e9f3a41a9d");
        Reference("C++ PCM after reset with reSIDfp", Fixtures.ThreeVoicePsid(), 2, 44_100, fp, 0,
            "fb0ff98f1c57396f70961f93e5a772a6c27fc91c2f623a071ae09c18f3a09aa9", reset: true);
        Reference("C++ PCM after reset with SIDLite", Fixtures.ThreeVoicePsid(), 2, 44_100, lite, 0,
            "94c45f1c7d1f1b0ae6ad6e974f96d8140eff28f8e127fc168403263fb57950c5", reset: true);
        Reference("C++ PCM after reset with tuned reSIDfp and mute mask", Fixtures.ThreeVoicePsid(), 2, 44_100, tuned, 2,
            "b046c35126e9547bcdae756cdd3d678f29761e7b633305ae97bdbfc0d39ea490", reset: true);

        Compare("NTSC 8580 + 6581", TwoSids(), 1, 48_000,
            "732bae90fea258d1ed928f7e900e5c6708e94909ccf06826f544eadacc8ac9ea",
            "aaf32cd6c803af306384867074cbd173eaf5ba03dfc24073746801aaf53c81ea",
            "a61b7825550f3f0f9568b8c8e58d060270b86e1a987846c66ae50b067a055b16");
        Compare("pulse and sawtooth", Fixtures.PulseSawPsid(), 1, 44_100,
            "8378f268a5e1809ad30971e55505c1645b5bd7d1d61ffe64df3ceaa3ebbdc56c",
            "8472f95b3cafb7ad9f2a9dc48046bd676ea78c944e590c7193bf21eef71b74e9",
            "103b9c982829583ea928f6eced42782b5ef77b8efab0cc8bf015caa9bfa08e93");
        Compare("PSID v5 FM OPL", Fixtures.PsidV5WithFmOpl(), 1, 48_000,
            "4263b65b353f24500d58f37acd05a4b638a7159e2254816ff28140895bd8b2c5",
            "5e567f9e3717dc18673c4ac7553526b7cf3addb084e95e910b442cb6a00a0cea",
            "9cbdd415e0b9b619459bd7e346d525f3825daaa919daf1e4420438bd37102807");

        r.Check("forced SID and extra chip addresses preserve header metadata", () =>
        {
            byte[] data = TwoSids();
            "Hüpf"u8.CopyTo(data.AsSpan(22));
            data[54] = 0xe9; // Latin-1
            var settings = lite with { ThirdSidAddress = 0xd420, ForceSidModel = true, DefaultSidModel = 0 };
            using var engine = new SidEngine(data, 0, NoRoms, 44_100, false, settings, 0);
            SidTuneInfo info = engine.Info;
            return info.Title == "Hüpf" && info.Author == "é" && info.Released == "-"
                && info.CurrentSong == info.StartSong && info.Clock == "NTSC"
                && info.SidModel1 == "8580" && info.EffectiveSidModel1 == "6581"
                && info.InstalledSids == 2 && info.SidBase2 == 0xd420 && info.EffectiveSidModel3 == "-"
                && engine.RenderChunk().Length > 0 && engine.LastMixedSamples == engine.LastPlayFrames;
        });

        r.Check("third-slot fallback becomes the second chip without changing PSID v5 song lengths", () =>
        {
            var settings = lite with { ThirdSidAddress = 0xde00 };
            using var engine = new SidEngine(Fixtures.PsidV5WithSongLengths(), 2, NoRoms, 48_000, true, settings, 0);
            return engine.Info.FileSongLengthMs == 62_000 && engine.Info.SidChips == 1
                && engine.Info.InstalledSids == 2 && engine.Info.ConfiguredBases.SequenceEqual<ushort>([0xd400, 0xde00]);
        });

        r.Check("a missing solo chip releases the solo, an intentional mute-all stays muted", () =>
        {
            byte[] file = Fixtures.AudiblePsid();
            using var reference = new SidEngine(file, 1, NoRoms, 48_000, true, lite, 0);
            using var solo = new SidEngine(file, 1, NoRoms, 48_000, true, lite, 0xef, sourceChips: 2);
            using var muted = new SidEngine(file, 1, NoRoms, 48_000, true, lite, 0xff, sourceChips: 2);
            if (!solo.ReleasedSolo || muted.ReleasedSolo)
                return false;
            bool differs = false;
            for (int i = 0; i < 8; i++)
            {
                ReadOnlySpan<short> samples = reference.RenderChunk();
                if (!samples.SequenceEqual(solo.RenderChunk()))
                    return false;
                differs |= !samples.SequenceEqual(muted.RenderChunk());
            }
            return differs;
        });

        r.Check("a halted CPU reports a failed play step and the cache playback error", () =>
        {
            using var engine = new SidEngine(Fixtures.JamAtInitPsid(), 1, NoRoms, 48_000, true, lite, 0);
            try
            {
                for (int i = 0; i < 12; i++)
                    engine.RenderChunk();
                return false;
            }
            catch (SidEngineException ex)
            {
                return ex.CacheErrorCode == -93 && engine.LastPlayFrames == -1;
            }
        });
    }

    private static byte[] TwoSids()
    {
        byte[] tune = Fixtures.ThreeVoicePsid();
        tune[5] = 3;
        tune[0x77] = 0x68; // NTSC, 8580 then 6581
        tune[0x7a] = 0x42; // second SID at $D420
        // Route only the middle note to voice 2 of the second chip.
        for (int i = 0x7c; i + 2 < tune.Length; i++)
            if (tune[i] == 0x8d && tune[i + 2] == 0xd4 && tune[i + 1] is >= 7 and < 14)
                tune[i + 1] += 0x20;
        return tune;
    }
}
