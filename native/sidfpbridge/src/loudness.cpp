#include "loudness.h"

#include <algorithm>
#include <cmath>

namespace sidfp::detail
{
    namespace
    {
        // The two filters of BS.1770 at 48 kHz, which is what the player runs at. At
        // another rate they sit a little off, for both of the renders compared alike.
        struct Coefficients { double b0, b1, b2, a1, a2; };
        constexpr Coefficients Shelf{1.53512485958697, -2.69169618940638, 1.19839281085285, -1.69065929318241, 0.73248077421585};
        constexpr Coefficients HighPass{1.0, -2.0, 1.0, -1.99004745483398, 0.99007225036621};

        template <typename State>
        double run(const Coefficients& c, State& s, double in)
        {
            const double out = c.b0 * in + s.z1;
            s.z1 = c.b1 * in - c.a1 * out + s.z2;
            s.z2 = c.b2 * in - c.a2 * out;
            return out;
        }

        double toLufs(double energy) { return -0.691 + 10.0 * std::log10(energy); }
        double toEnergy(double lufs) { return std::pow(10.0, (lufs + 0.691) / 10.0); }
    }

    LoudnessMeter::LoudnessMeter(const AudioFormat& format)
        : channels_(std::clamp(format.channels, 1, 2)),
          framesPerStep_(static_cast<size_t>(std::max(1, format.sampleRate / 10)))
    {
    }

    void LoudnessMeter::add(const int16_t* samples, size_t count, std::vector<float>& steps)
    {
        const size_t channels = static_cast<size_t>(channels_);
        for (size_t i = 0; i + channels <= count; i += channels)
        {
            for (size_t channel = 0; channel < channels; channel++)
            {
                const double weighted = run(HighPass, highPass_[channel],
                    run(Shelf, shelf_[channel], samples[i + channel] / 32768.0));
                energy_ += weighted * weighted;
            }

            if (++frames_ == framesPerStep_)
            {
                steps.push_back(static_cast<float>(energy_ / static_cast<double>(framesPerStep_)));
                energy_ = 0.0;
                frames_ = 0;
            }
        }
    }

    bool loudnessOf(const std::vector<float>& steps, size_t count, double& lufs)
    {
        // Blocks of 400 ms, one every 100 ms. Those below -70 LUFS are silence; the
        // mean of the others less 10 is the gate that keeps quiet passages out.
        constexpr size_t StepsPerBlock = 4;
        count = std::min(count, steps.size());
        if (count < StepsPerBlock)
            return false;

        const auto meanAbove = [&](double gate)
        {
            double sum = 0.0;
            size_t blocks = 0;
            for (size_t i = 0; i + StepsPerBlock <= count; i++)
            {
                double energy = 0.0;
                for (size_t step = 0; step < StepsPerBlock; step++)
                    energy += steps[i + step];
                energy /= static_cast<double>(StepsPerBlock);
                if (energy > gate)
                {
                    sum += energy;
                    blocks++;
                }
            }
            return blocks == 0 ? 0.0 : sum / static_cast<double>(blocks);
        };

        const double loud = meanAbove(toEnergy(-70.0));
        if (loud <= 0.0)
            return false;
        const double gated = meanAbove(std::max(toEnergy(-70.0), loud / 10.0));
        lufs = toLufs(gated > 0.0 ? gated : loud);
        return true;
    }
}
