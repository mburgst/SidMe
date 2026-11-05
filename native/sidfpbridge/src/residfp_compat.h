#pragma once

// The one place that decides whether the libsidplayfp 3.1 ReSIDfp tunables
// (DAC leakage, 6581 wave offset, DC-blocker resistance) are compiled in.
//
// The macro is derived from <sidplayfp/sidplayfp.h>. A file that tested it
// without including that header would see an undefined name, which #if quietly
// evaluates to 0, so sidfp_has_residfp31_tunables could report 0 while the
// builder code applied the tunables anyway. Every user includes this header
// instead, and checks that it did.

#include <sidplayfp/sidplayfp.h>

#if !defined(LIBSIDPLAYFP_VERSION_MAJ)
#  error "LIBSIDPLAYFP_VERSION_MAJ missing - <sidplayfp/sidplayfp.h> must be included first"
#endif
#if (LIBSIDPLAYFP_VERSION_MAJ > 3) || (LIBSIDPLAYFP_VERSION_MAJ == 3 && LIBSIDPLAYFP_VERSION_MIN >= 1)
#  define SIDFP_HAVE_RESIDFP31_TUNABLES 1
#else
#  define SIDFP_HAVE_RESIDFP31_TUNABLES 0
#endif

// libsidplayfp 3.2: set6581caps with the 330pF caps, which replaced the
// deprecated enableOld6581caps, and the background noise level.
#if (LIBSIDPLAYFP_VERSION_MAJ > 3) || (LIBSIDPLAYFP_VERSION_MAJ == 3 && LIBSIDPLAYFP_VERSION_MIN >= 2)
#  define SIDFP_HAVE_RESIDFP32_TUNABLES 1
#else
#  define SIDFP_HAVE_RESIDFP32_TUNABLES 0
#endif
