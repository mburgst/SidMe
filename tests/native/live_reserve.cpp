#include "bridge_common.h"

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
    return 0;
}
