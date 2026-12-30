namespace SidMe;

/// <summary>
/// Streaming K-weighting for A/B loudness matching. Keep the 48 kHz BS.1770
/// coefficients used by the original player at every playback rate.
/// </summary>
internal sealed class LoudnessMeter(int sampleRate, int channels)
{
    private readonly record struct Coefficients(double B0, double B1, double B2, double A1, double A2);

    private static readonly Coefficients Shelf =
        new(1.53512485958697, -2.69169618940638, 1.19839281085285, -1.69065929318241, 0.73248077421585);
    private static readonly Coefficients HighPass =
        new(1.0, -2.0, 1.0, -1.99004745483398, 0.99007225036621);

    private struct Biquad
    {
        private double _z1, _z2;

        public double Run(in Coefficients c, double input)
        {
            double output = c.B0 * input + _z1;
            _z1 = c.B1 * input - c.A1 * output + _z2;
            _z2 = c.B2 * input - c.A2 * output;
            return output;
        }
    }

    private readonly Biquad[] _shelf = new Biquad[2];
    private readonly Biquad[] _highPass = new Biquad[2];
    private readonly int _channels = Math.Clamp(channels, 1, 2);
    private readonly int _framesPerStep = Math.Max(1, sampleRate / 10);
    private int _frames;
    private double _energy;

    public void Add(ReadOnlySpan<short> samples, List<float> steps)
    {
        for (int i = 0; i + _channels <= samples.Length; i += _channels)
        {
            for (int channel = 0; channel < _channels; channel++)
            {
                double input = samples[i + channel] / 32768.0;
                double weighted = _highPass[channel].Run(HighPass, _shelf[channel].Run(Shelf, input));
                _energy += weighted * weighted;
            }

            if (++_frames == _framesPerStep)
            {
                steps.Add((float)(_energy / _framesPerStep));
                _energy = 0;
                _frames = 0;
            }
        }
    }

    // Evaluate overlapping 400 ms windows at 100 ms intervals. Remove silence
    // first, then gate at 10 dB below the remaining mean.
    public static bool TryLoudness(ReadOnlySpan<float> steps, out double lufs)
    {
        lufs = 0;
        double silence = Math.Pow(10.0, (-70.0 + 0.691) / 10.0);
        double loud = MeanAbove(steps, silence);
        if (loud <= 0)
            return false;

        double gated = MeanAbove(steps, Math.Max(silence, loud / 10.0));
        lufs = -0.691 + 10.0 * Math.Log10(gated > 0 ? gated : loud);
        return true;
    }

    private static double MeanAbove(ReadOnlySpan<float> steps, double gate)
    {
        double sum = 0;
        int blocks = 0;
        for (int i = 0; i + 4 <= steps.Length; i++)
        {
            double energy = 0;
            for (int j = 0; j < 4; j++)
                energy += steps[i + j];
            energy /= 4;
            if (energy > gate)
            {
                sum += energy;
                blocks++;
            }
        }
        return blocks == 0 ? 0 : sum / blocks;
    }
}
