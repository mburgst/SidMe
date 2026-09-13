cmake_minimum_required(VERSION 3.24)
project(sidfpbridge LANGUAGES C CXX)

if (NOT CMAKE_BUILD_TYPE AND NOT CMAKE_CONFIGURATION_TYPES)
    set(CMAKE_BUILD_TYPE Release CACHE STRING "Build type" FORCE)
endif()

set(CMAKE_CXX_STANDARD 17)
set(CMAKE_CXX_STANDARD_REQUIRED ON)
set(CMAKE_POSITION_INDEPENDENT_CODE ON)

include(FetchContent)
# Pin the tag. With a branch ref FetchContent re-fetches on every configure, so
# the build needs the network every time and breaks offline; it also lets a
# future miniaudio 0.12 change the API under an unmodified bridge.
FetchContent_Declare(
    miniaudio
    GIT_REPOSITORY https://github.com/mackron/miniaudio.git
    GIT_TAG 0.11.25
    GIT_SHALLOW TRUE
    # Fetch the sources without configuring miniaudio's own CMake project. The
    # bridge uses miniaudio header-only (MINIAUDIO_IMPLEMENTATION), so all that is
    # needed is miniaudio_SOURCE_DIR. Letting it configure built six static
    # libraries nothing links, injected its install rules into this project and
    # leaked thirty MINIAUDIO_* options into the cache.
    SOURCE_SUBDIR miniaudio-has-no-subproject-here
)
FetchContent_MakeAvailable(miniaudio)

find_package(PkgConfig REQUIRED)
pkg_check_modules(SIDPLAYFP REQUIRED IMPORTED_TARGET libsidplayfp)
pkg_check_modules(LIBRESIDFP REQUIRED IMPORTED_TARGET libresidfp)

# The dacLeakage/offset6581/dcbRes tunables need libsidplayfp >= 3.1, and that
# libsidplayfp must itself have been built against libresidfp >= 1.2 or the
# three setters link fine and do nothing. Say so at configure time rather than
# leaving it to be discovered by ear.
if (SIDPLAYFP_VERSION VERSION_LESS 3.1)
    message(WARNING "libsidplayfp ${SIDPLAYFP_VERSION} < 3.1: the ReSIDfp DAC leakage / 6581 offset / DC-blocker tunables will be compiled out.")
elseif (LIBRESIDFP_VERSION VERSION_LESS 1.2)
    message(WARNING "libresidfp ${LIBRESIDFP_VERSION} < 1.2: libsidplayfp accepts the new ReSIDfp tunables but silently ignores them. Rebuild libsidplayfp against libresidfp >= 1.2.")
else()
    message(STATUS "libsidplayfp ${SIDPLAYFP_VERSION} + libresidfp ${LIBRESIDFP_VERSION}: ReSIDfp 3.1 tunables enabled.")
endif()

add_library(sidfpbridge SHARED
    src/sidfp_bridge.cpp
)

target_include_directories(sidfpbridge PRIVATE
    include
    ${miniaudio_SOURCE_DIR}
)


target_link_libraries(sidfpbridge PRIVATE
    PkgConfig::SIDPLAYFP
    PkgConfig::LIBRESIDFP
)

# This file is the entire crash surface of the app, and it is warning-clean today.
target_compile_options(sidfpbridge PRIVATE
    $<$<OR:$<CXX_COMPILER_ID:GNU>,$<CXX_COMPILER_ID:Clang>,$<CXX_COMPILER_ID:AppleClang>>:-Wall -Wextra>
)

# The bridge only opens a playback device and pushes int16 frames at it. Excluding
# the decoders, encoders, resource manager, node graph and engine removes a large
# amount of dead code from the translation unit.
target_compile_definitions(sidfpbridge PRIVATE
    MA_NO_DECODING
    MA_NO_ENCODING
    MA_NO_WAV
    MA_NO_FLAC
    MA_NO_MP3
    MA_NO_GENERATION
    MA_NO_RESOURCE_MANAGER
    MA_NO_NODE_GRAPH
    MA_NO_ENGINE
)

# Exports are marked explicitly in sidfp_bridge.h.
set_target_properties(sidfpbridge PROPERTIES
    CXX_VISIBILITY_PRESET hidden
    VISIBILITY_INLINES_HIDDEN ON
)

if (APPLE)
    set_target_properties(sidfpbridge PROPERTIES
        BUILD_RPATH "@loader_path"
        INSTALL_RPATH "@loader_path"
    )
elseif(UNIX AND NOT WIN32)
    set_target_properties(sidfpbridge PROPERTIES
        BUILD_RPATH "\$ORIGIN"
        INSTALL_RPATH "\$ORIGIN"
    )
endif()

if (WIN32)
    target_link_libraries(sidfpbridge PRIVATE ole32 uuid avrt winmm)
elseif(APPLE)
    target_link_libraries(sidfpbridge PRIVATE "-framework CoreAudio" "-framework AudioToolbox" "-framework AudioUnit" "-framework CoreFoundation")
else()
    target_link_libraries(sidfpbridge PRIVATE pthread dl m)
endif()
