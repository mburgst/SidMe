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
    GIT_TAG 0.11.26
    GIT_SHALLOW TRUE
    # Fetch the sources without configuring miniaudio's own CMake project. The
    # bridge uses miniaudio header-only (MINIAUDIO_IMPLEMENTATION), so all that is
    # needed is miniaudio_SOURCE_DIR. Letting it configure built six static
    # libraries nothing links, injected its install rules into this project and
    # leaked thirty MINIAUDIO_* options into the cache.
    SOURCE_SUBDIR miniaudio-has-no-subproject-here
)
# 7-Zip's C decoder, for the HVSC download. Every file compiled below is marked
# public domain in its header; the rest of the archive is not used.
FetchContent_Declare(
    sevenzip
    URL https://github.com/ip7z/7zip/archive/refs/tags/26.06.tar.gz
    URL_HASH SHA256=63bbf0ede83e4286ec8a2905ed732a12acc36dd4771984d870b054240ce761fa
    SOURCE_SUBDIR no-cmake-project-here
)
FetchContent_MakeAvailable(miniaudio sevenzip)

set(SEVENZIP_C 7zAlloc 7zArcIn 7zBuf 7zCrc 7zCrcOpt 7zDec 7zStream Bcj2 Bra Bra86 CpuArch Delta Lzma2Dec LzmaDec Ppmd7 Ppmd7Dec)
list(TRANSFORM SEVENZIP_C PREPEND "${sevenzip_SOURCE_DIR}/C/")
list(TRANSFORM SEVENZIP_C APPEND ".c")
add_library(sevenzip_decoder STATIC ${SEVENZIP_C})
target_include_directories(sevenzip_decoder SYSTEM PUBLIC "${sevenzip_SOURCE_DIR}/C")
target_compile_definitions(sevenzip_decoder PRIVATE Z7_PPMD_SUPPORT)
set_target_properties(sevenzip_decoder PROPERTIES C_VISIBILITY_PRESET hidden)

find_package(PkgConfig REQUIRED)
# The newest of both is the minimum: libsidplayfp 3.3 for clearing X and Y before a
# tune's init, libresidfp 1.3.1 for a noise level of 0, which 1.3.0 shifts by -1.
# Built against an older libresidfp, libsidplayfp ignores what that one lacks; the
# bootstrap scripts guard that pairing, this guards the bridge's own build.
pkg_check_modules(SIDPLAYFP REQUIRED IMPORTED_TARGET libsidplayfp>=3.3)
pkg_check_modules(LIBRESIDFP REQUIRED IMPORTED_TARGET libresidfp>=1.3.1)
message(STATUS "Building against libsidplayfp ${SIDPLAYFP_VERSION} + libresidfp ${LIBRESIDFP_VERSION}.")

add_library(sidfpbridge SHARED
    src/exports.cpp            # the extern "C" surface, ABI asserts, exception guard
    src/sid_player.cpp         # SidFpPlayer: live engine, render thread, device callback
    src/pcm_cache.cpp          # prerendered PCM cache and its worker thread
    src/engine_setup.cpp       # settings, builders, SidConfig, ROMs, chunk rendering
    src/filter_gate.cpp        # turns for engines with different 6581 filter values
    src/loudness.cpp           # loudness of a render, to match two of them
    src/tune_info.cpp          # libsidplayfp tune metadata -> SidFpTuneInfo
    src/wav_writer.cpp
    src/audio_output.cpp       # miniaudio playback device wrapper
    src/archive.cpp            # unpacks the HVSC download
    src/miniaudio_impl.c       # the one TU that compiles miniaudio itself, as C
)

target_include_directories(sidfpbridge PRIVATE
    include
    ${miniaudio_SOURCE_DIR}
)


target_link_libraries(sidfpbridge PRIVATE
    PkgConfig::SIDPLAYFP
    PkgConfig::LIBRESIDFP
    sevenzip_decoder
)

# This library is the entire crash surface of the app, and it is warning-clean.
# CI turns warnings into errors so it stays that way; a local build only warns,
# because a newer compiler on someone's machine should not stop them building.
option(SIDFP_WERROR "Treat compiler warnings as errors" OFF)
enable_testing()
add_executable(wav_cancel_check ../../tests/native/wav_cancel.cpp src/wav_writer.cpp)
target_include_directories(wav_cancel_check PRIVATE src)
add_test(NAME wav_cancel_before_replace COMMAND wav_cancel_check)
add_executable(pcm_samples_check ../../tests/native/pcm_samples.cpp src/wav_writer.cpp)
target_include_directories(pcm_samples_check PRIVATE src)
add_test(NAME pcm_capacity_and_waveform COMMAND pcm_samples_check)
add_executable(live_reserve_check ../../tests/native/live_reserve.cpp)
target_include_directories(live_reserve_check PRIVATE src)
add_test(NAME live_reserve_hysteresis COMMAND live_reserve_check)

set(SIDFP_GCC_LIKE $<OR:$<CXX_COMPILER_ID:GNU>,$<CXX_COMPILER_ID:Clang>,$<CXX_COMPILER_ID:AppleClang>>)
target_compile_options(sidfpbridge PRIVATE
    $<${SIDFP_GCC_LIKE}:-Wall -Wextra>
    $<$<AND:${SIDFP_GCC_LIKE},$<BOOL:${SIDFP_WERROR}>>:-Werror>
)
target_compile_options(wav_cancel_check PRIVATE $<TARGET_PROPERTY:sidfpbridge,COMPILE_OPTIONS>)
target_compile_options(pcm_samples_check PRIVATE $<TARGET_PROPERTY:sidfpbridge,COMPILE_OPTIONS>)
target_compile_options(live_reserve_check PRIVATE $<TARGET_PROPERTY:sidfpbridge,COMPILE_OPTIONS>)

# The bridge only opens a playback device and pushes int16 frames at it. Excluding
# the decoders, encoders, resource manager, node graph and engine removes a large
# amount of dead code. These must stay target-wide: audio_output.cpp includes the
# same header for its declarations, and the two must agree on the configuration.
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

# Exports are marked explicitly in sidfp_bridge.h. The C preset matters too:
# miniaudio is compiled as C, and without it every ma_* function would be
# exported from the shared library on Linux and macOS.
set_target_properties(sidfpbridge PROPERTIES
    C_VISIBILITY_PRESET hidden
    CXX_VISIBILITY_PRESET hidden
    VISIBILITY_INLINES_HIDDEN ON
)

if (APPLE)
    set_target_properties(sidfpbridge PROPERTIES
        BUILD_RPATH "@loader_path"
        INSTALL_RPATH "@loader_path"
    )
elseif(UNIX AND NOT WIN32)
    # BUILD_WITH_INSTALL_RPATH: the build tree's bridge is what gets packaged, and
    # CMake otherwise appends the absolute directory of every linked library to
    # its RUNPATH. The release checks then found libsidplayfp through that path on
    # the build machine, passed, and shipped a package that could not load it
    # anywhere else, with the builder's home directory baked in.
    set_target_properties(sidfpbridge PROPERTIES
        INSTALL_RPATH "\$ORIGIN"
        BUILD_WITH_INSTALL_RPATH ON
    )
endif()

# Export exactly the sidfp_* functions. MinGW already does that through the
# dllexport in sidfp_bridge.h; ELF and Mach-O need a symbol list, because hidden
# visibility does not cover std templates instantiated on bridge types.
# scripts/check-bridge-exports.sh verifies the result after every build.
if (APPLE)
    target_link_options(sidfpbridge PRIVATE "LINKER:-exported_symbols_list,${CMAKE_CURRENT_SOURCE_DIR}/exports.darwin")
elseif(UNIX AND NOT WIN32)
    target_link_options(sidfpbridge PRIVATE "LINKER:--version-script=${CMAKE_CURRENT_SOURCE_DIR}/exports.map")
endif()

# Relink on every platform when any of these change, even the ones this platform
# does not read. The release scripts refuse to package a bridge older than any
# file under native/sidfpbridge, and a Windows build that ignored an edit to
# exports.map would otherwise leave that refusal impossible to clear.
set_property(TARGET sidfpbridge APPEND PROPERTY LINK_DEPENDS
    "${CMAKE_CURRENT_SOURCE_DIR}/exports.map"
    "${CMAKE_CURRENT_SOURCE_DIR}/exports.darwin"
    "${CMAKE_CURRENT_LIST_FILE}"
)

if (WIN32)
    target_link_libraries(sidfpbridge PRIVATE ole32 uuid avrt winmm)
elseif(APPLE)
    target_link_libraries(sidfpbridge PRIVATE "-framework CoreAudio" "-framework AudioToolbox" "-framework AudioUnit" "-framework CoreFoundation")
else()
    find_package(Threads REQUIRED)
    target_link_libraries(sidfpbridge PRIVATE Threads::Threads ${CMAKE_DL_LIBS} m)
endif()
