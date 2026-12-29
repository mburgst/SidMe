#include "bridge_common.h"
#include "pcm_ring.h"

using namespace sidfp::detail;

int main()
{
    static_assert(PcmPrimeSamples < LiveReserve::low && LiveReserve::low < LiveReserve::recovered
                  && LiveReserve::recovered < PcmVoiceLead);
    LiveReserve a, b;
    if (a.defer(true, PcmVoiceLead) || !a.defer(true, LiveReserve::low - 1))
        return 1;
    if (!a.defer(true, LiveReserve::low) || b.defer(true, LiveReserve::low))
        return 2;
    if (!a.defer(true, LiveReserve::recovered - 1) || a.defer(true, LiveReserve::recovered))
        return 3;
    // Pause or a switch to PCM releases the worker even with an empty ring.
    if (!a.defer(true, 0) || a.defer(false, 0) || a.defer(true, LiveReserve::low))
        return 4;
    // The device's first block after switching from a cache must be
    // available before the producer wakes. Priming doesn't move the clock.
    PcmRing ring(PcmRingCapacity);
    size_t calls = 0;
    auto render = [&](auto& data) {
        ++calls;
        data.assign(1900, static_cast<int16_t>(calls));
        return true;
    };
    if (!ring.prime(PcmPrimeSamples, render) || ring.readCount() != 0 || ring.available() < PcmPrimeSamples)
        return 5;
    const auto cold = calls;
    if (!ring.prime(PcmPrimeSamples, render) || calls != cold)
        return 6;
    std::vector<int16_t> first(PcmPrimeSamples);
    if (ring.read(first.data(), first.size()) != first.size() || first.front() != 1 || first.back() != static_cast<int16_t>(cold))
        return 7;
    if (ring.prime(PcmPrimeSamples, [](auto&) { return false; }))
        return 8;
    for (const int rate : {44100, 48000})
    {
        for (const int channels : {1, 2})
        {
            const AudioFormat format{rate, channels};
            for (uint32_t ms = 0; ms <= 1005; ++ms)
            {
                const auto frames = static_cast<uint64_t>(ms) * rate / 1000;
                const auto samples = format.msToSamples(ms);
                if (samples != frames * channels || format.samplesToMs(samples) != ms)
                    return 9;
                if (ms && format.samplesToMs(samples - channels) != ms - 1)
                    return 10;
            }
        }
    }
    return 0;
}
