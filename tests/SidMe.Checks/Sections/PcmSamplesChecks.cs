using SidMe.Checks.Harness;
using SidMe.Model;

namespace SidMe.Checks.Sections;

internal static class PcmSamplesChecks
{
    public static void Run(CheckRunner r, TestEnv env)
    {
        if (!r.Section("SidPlayFpNet PCM blocks and WAV export"))
            return;

        r.Check("integer millisecond boundaries land on complete mono and stereo frames", () =>
        {
            foreach (int rate in new[] { 44_100, 48_000 })
            foreach (uint channels in new[] { 1u, 2u })
            {
                using var cache = new PcmCache(rate, channels == 2);
                for (uint ms = 0; ms <= 1005; ms++)
                {
                    ulong samples = cache.MsToSamples(ms);
                    if (samples != (ulong)ms * (uint)rate / 1000 * channels || cache.SamplesToMs(samples) != ms
                        || ms > 0 && cache.SamplesToMs(samples - channels) != ms - 1)
                        return false;
                }
            }
            return true;
        }, "round-trip every millisecond and keep its preceding frame in the previous millisecond");

        r.Check("a cancelled prefix is retained, a replacement grows independently and cuts share the PCM",
            () => CheckBlocks(Path.Combine(env.Scratch, "pcm-blocks.wav")),
            "allocate blocks on demand, publish complete chunks and write exactly the visible samples");

        r.Check("stereo gain ramps and A/B fades across a PCM block boundary match every sample",
            () => CheckGains(env), "apply one gain per frame, saturate the output and preserve the fade cursor");

        r.Check("cancellation after the final WAV write preserves the previous export", () =>
        {
            string folder = Directory.CreateDirectory(Path.Combine(env.Scratch, "wav-cancel")).FullName;
            string target = Path.Combine(folder, "export.wav");
            File.WriteAllText(target, "earlier export");

            // With no PCM the header is written and closed without any per-block
            // checks. This exercises the very last cancellation before rename.
            string? error = PcmWavWriter.Write(target, new PcmSamples(), 48_000, 2, static () => true);
            return error == "WAV export cancelled." && File.ReadAllText(target) == "earlier export"
                && Directory.EnumerateFiles(folder).SequenceEqual([target]);
        }, "leave the original file alone and discard the temporary file");
    }

    private static bool CheckGains(TestEnv env)
    {
        const int start = PcmSamples.BlockSamples - 64;
        const int count = 256;
        string path = Path.Combine(env.Scratch, "pcm-gain.wav");
        using var cache = new PcmCache(48_000, stereo: true);
        var settings = new SidPlaybackSettings { EmulationEngine = 1, PowerOnDelay = 1000 };
        var job = new CacheRenderJob(Fixtures.AudiblePsid(), env.Roms, settings, 1, 0, 1, 1000, 96_000, path);
        if (cache.Start(job) != CacheStart.Ready
            || !SpinWait.SpinUntil(() => !cache.Info.Rendering, TimeSpan.FromSeconds(30))
            || cache.Info is not { Complete: true, LastResult: 0 }
            || cache.Extent.LoudnessSteps != 10 || !cache.LouderThan(cache, 10, out double db) || db != 0
            || !cache.TakeOverAt(start, 1, pausedEnd: false))
            return false;

        short[] pcm = Fixtures.WavSamples(path);
        Span<short> output = stackalloc short[count];
        bool playing = true, end = false;
        cache.Gain = 0.5f;
        if (cache.Fill(output, 1, ref playing, ref end) != new CacheBlock(count, CacheFill.Normal)
            || end || !playing || !output.ContainsAnyExcept((short)0))
            return false;

        // A late gain measurement ramps over the whole callback. Fading the
        // earlier source into its first half must leave the cursor untouched.
        Span<short> expected = stackalloc short[count];
        for (int i = 0; i < count; i++)
            expected[i] = (short)(pcm[start + i] * (1f - (i / 2) / (float)count));
        if (!output.SequenceEqual(expected))
            return false;

        const int from = start - 32;
        cache.FadeOut(output, from, 1, count / 2, count / 2);
        for (int i = 0; i < count / 2; i++)
        {
            float weight = 1f - (i / 2) / (count / 4f);
            expected[i] = (short)(expected[i] * (1f - weight) + pcm[from + i] * weight);
        }
        return output.SequenceEqual(expected) && cache.Position == start + count
            && PcmCache.ScaleSample(-3, 0.5f) == -1
            && PcmCache.ScaleSample(-30_000, 1.5f) == short.MinValue
            && PcmCache.ScaleSample(30_000, 1.5f) == short.MaxValue;
    }

    private static bool CheckBlocks(string wav)
    {
        const int block = PcmSamples.BlockSamples;
        var samples = new PcmSamples(600 * 48_000 * 2);
        if (samples.Size != 0 || samples.Capacity != 0)
            return false;

        short[] pcm = new short[2 * block + 174];
        for (int i = 0; i < pcm.Length; i++)
            pcm[i] = (short)(i % 30_011 - 15_000);
        samples.Stage(pcm.AsSpan(0, block - 2));
        if (samples.Size != 0 || !samples.Read(0).IsEmpty)
            return false;
        samples.Publish();
        if (samples.Capacity != block || samples.Size != block - 2)
            return false;

        // Span equality checks the identity of the block.
        var start = samples.Read(0, 1);
        samples.Stage(pcm.AsSpan(block - 2, 8));
        if (samples.Size != block - 2 || samples[block - 3] != pcm[block - 3])
            return false;
        samples.Publish();
        if (samples.Capacity != 2 * block || samples.Size != block + 6 || samples.Read(0, 1) != start
            || samples.Read(block - 2, 8).Length != 2 || samples[block] != pcm[block])
            return false;

        var previous = samples;
        samples = new PcmSamples((ulong)pcm.Length);
        for (int i = 0; i < pcm.Length; i += 1994)
        {
            samples.Stage(pcm.AsSpan(i, Math.Min(1994, pcm.Length - i)));
            samples.Publish();
        }
        if (samples.Capacity != (ulong)pcm.Length || previous.Read(0, 1) != start
            || PcmWavWriter.Write(wav, samples, 48_000, 2, static () => false) != null
            || new FileInfo(wav).Length != 44 + pcm.Length * sizeof(short)
            || !Fixtures.WavSamples(wav).AsSpan().SequenceEqual(pcm))
            return false;

        start = samples.Read(0, 1);
        foreach (ulong count in new ulong[] { block + 2, block, block - 2 })
        {
            samples = samples.Prefix(count);
            if (samples.Size != count || samples.Capacity != count || samples.Read(0, 1) != start
                || samples[count - 1] != pcm[count - 1] || !samples.Read(count).IsEmpty)
                return false;
        }
        return true;
    }
}
