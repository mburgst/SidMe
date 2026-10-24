#pragma once

#include "sidfp_bridge.h"

class SidInfo;
class SidTune;
class SidTuneInfo;

namespace sidfp::detail
{
    /// Maps libsidplayfp's view of a loaded tune onto the C ABI struct.
    ///
    /// tuneInfo describes what the file declares; engineInfo describes what the
    /// engine actually installed after applying the default and force settings.
    /// The target must already be zeroed. Not const on the tune because
    /// SidTune::createMD5New is not.
    void fillTuneInfo(SidFpTuneInfo& target, SidTune& tune, const SidTuneInfo& tuneInfo, const SidInfo& engineInfo);
}
