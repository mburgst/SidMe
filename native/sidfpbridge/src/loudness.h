#pragma once

// The loudness of a render as ITU-R BS.1770 defines it, so that a comparison of two
// settings is not won by the louder one.

#include <cstddef>
#include <cstdint>
#include <vector>

#include "bridge_common.h"

namespace sidfp::detail
{
    /// Weights the samples and collects their energy in steps of 100 ms.
    class LoudnessMeter
    {
    public:
        explicit LoudnessMeter(const AudioFormat& format);

        /// Takes interleaved samples and appends the energy of every step they
        /// complete to <paramref name="steps"/>.
        void add(const int16_t* samples, size_t count, std::vector<float>& steps);

    private:
        struct Filter { double z1 = 0.0, z2 = 0.0; };

        const int channels_;
        const size_t framesPerStep_;
        Filter shelf_[2];
        Filter highPass_[2];
        double energy_ = 0.0;
        size_t frames_ = 0;
    };

    /// The gated loudness, in LUFS, of the first <paramref name="count"/> steps. False when
    /// they hold nothing but silence.
    bool loudnessOf(const std::vector<float>& steps, size_t count, double& lufs);
}
