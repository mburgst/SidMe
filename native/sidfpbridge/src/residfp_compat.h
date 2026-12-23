#pragma once

// The libsidplayfp the bridge is built against. 3.2 is the minimum: set6581caps
// with the 330pF caps, the noise level, and the 3.1 tunables before them (DAC
// leakage, 6581 wave offset, DC-blocker resistance). The bridge used to compile
// a fallback for 3.1 that nothing built or tested, while the project follows the
// newest libsidplayfp and libresidfp; CMake refuses older versions as well.
//
// The version macros come from <sidplayfp/sidplayfp.h>. Tested without it, the
// names would be undefined, which #if quietly takes as 0.

#include <sidplayfp/sidplayfp.h>

#if !defined(LIBSIDPLAYFP_VERSION_MAJ)
#  error "LIBSIDPLAYFP_VERSION_MAJ missing - <sidplayfp/sidplayfp.h> must be included first"
#endif
#if (LIBSIDPLAYFP_VERSION_MAJ < 3) || (LIBSIDPLAYFP_VERSION_MAJ == 3 && LIBSIDPLAYFP_VERSION_MIN < 2)
#  error "libsidplayfp 3.2 or newer is required; run scripts/bootstrap-libsidplayfp-*.sh"
#endif
