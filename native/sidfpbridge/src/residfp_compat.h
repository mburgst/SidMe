#pragma once

// The libsidplayfp the bridge is built against. 3.3 is the minimum, for
// zeroXyHack, next to a libresidfp 1.3.1, the first that takes a noise level of
// 0. CMake refuses older versions as well.
//
// The version macros come from <sidplayfp/sidplayfp.h>. Tested without it, the
// names would be undefined, which #if quietly takes as 0.

#include <sidplayfp/sidplayfp.h>

#if !defined(LIBSIDPLAYFP_VERSION_MAJ)
#  error "LIBSIDPLAYFP_VERSION_MAJ missing - <sidplayfp/sidplayfp.h> must be included first"
#endif
#if (LIBSIDPLAYFP_VERSION_MAJ < 3) || (LIBSIDPLAYFP_VERSION_MAJ == 3 && LIBSIDPLAYFP_VERSION_MIN < 3)
#  error "libsidplayfp 3.3 or newer is required; run scripts/bootstrap-libsidplayfp-*.sh"
#endif
