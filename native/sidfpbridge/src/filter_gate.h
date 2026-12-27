#pragma once

// libresidfp keeps the 6581's filter range and capacitors once for the whole
// process. Two engines with different ones, as in a comparison of two settings, can
// therefore not emulate at the same moment; the gate lets them take turns.

#include <condition_variable>
#include <cstdint>
#include <mutex>

#include "sidfp_bridge.h"

namespace sidfp::detail
{
    /// Held while an engine is configured or renders a chunk, with the filter values
    /// of its settings in force. Holders that agree on them run side by side, so an
    /// ordinary player and its prerender never wait. Those that differ go in the order
    /// they came: a chunk takes a few milliseconds, so nobody waits longer than that.
    ///
    /// Nothing that takes another lock may run while it is held.
    class FilterGate
    {
    public:
        explicit FilterGate(const SidFpSettings& settings);
        ~FilterGate();

        FilterGate(const FilterGate&) = delete;
        FilterGate& operator=(const FilterGate&) = delete;

    private:
        // SIDLite has no such state and passes freely.
        const bool concerned_;
    };
}
