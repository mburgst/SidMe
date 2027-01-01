#include "bridge_common.h"
#include "pcm_ring.h"

using namespace sidfp::detail;

int main()
{
    constexpr LiveReserve standard(48000, 2);
    static_assert(standard.prime == 24000 && standard.lead == 48000
                  && standard.low == 36000 && standard.recovered == 42000);
    for (size_t rate : {8000, 32000, 44100, 48000, 96000, 192000, 384000})
    for (size_t channels : {1, 2})
    {
        LiveReserve bounds(rate, channels);
        if (bounds.prime % channels || bounds.lead % channels || bounds.low % channels || bounds.recovered % channels
            || bounds.lead + PcmChunkHeadroom > PcmRingCapacity || bounds.prime >= bounds.low
            || bounds.low >= bounds.recovered || bounds.recovered >= bounds.lead)
            return 11;
        if (rate <= 96000 && (bounds.prime != rate / 4 * channels || bounds.lead != rate / 2 * channels))
            return 12;
    }
    LiveReserve a = standard, b = standard;
    if (a.defer(true, a.lead) || !a.defer(true, a.low - 1))
        return 1;
    if (!a.defer(true, a.low) || b.defer(true, b.low))
        return 2;
    if (!a.defer(true, a.recovered - 1) || a.defer(true, a.recovered))
        return 3;
    // Pause or a switch to PCM releases the worker even with an empty ring.
    if (!a.defer(true, 0) || a.defer(false, 0) || a.defer(true, a.low))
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
    if (!ring.prime(a.prime, render) || ring.readCount() != 0 || ring.available() < a.prime)
        return 5;
    const auto cold = calls;
    if (!ring.prime(a.prime, render) || calls != cold)
        return 6;
    std::vector<int16_t> first(a.prime);
    if (ring.read(first.data(), first.size()) != first.size() || first.front() != 1 || first.back() != static_cast<int16_t>(cold))
        return 7;
    if (ring.prime(a.prime, [](auto&) { return false; }))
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
