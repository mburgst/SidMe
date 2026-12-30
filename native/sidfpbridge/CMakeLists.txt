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
FetchContent_MakeAvailable(miniaudio)

add_library(sidfpbridge SHARED
    src/audio_device.cpp
    src/audio_output.cpp
    src/miniaudio_impl.c
)
target_include_directories(sidfpbridge PRIVATE include ${miniaudio_SOURCE_DIR})

# CI turns warnings into errors so it stays that way; a local build only warns,
# because a newer compiler on someone's machine should not stop them building.
option(SIDFP_WERROR "Treat compiler warnings as errors" OFF)

set(SIDFP_GCC_LIKE $<OR:$<CXX_COMPILER_ID:GNU>,$<CXX_COMPILER_ID:Clang>,$<CXX_COMPILER_ID:AppleClang>>)
target_compile_options(sidfpbridge PRIVATE
    $<${SIDFP_GCC_LIKE}:-Wall -Wextra>
    $<$<AND:${SIDFP_GCC_LIKE},$<BOOL:${SIDFP_WERROR}>>:-Werror>
)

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

# Exports are marked explicitly in sidfp_audio.h. The C preset matters too:
# miniaudio is compiled as C, and without it every ma_* function would be
# exported from the shared library on Linux and macOS.
set_target_properties(sidfpbridge PROPERTIES
    C_VISIBILITY_PRESET hidden
    CXX_VISIBILITY_PRESET hidden
    VISIBILITY_INLINES_HIDDEN ON
)

if (MSVC)
    # One device DLL, including the C and C++ runtimes (/MT in Release).
    set_property(TARGET sidfpbridge PROPERTY MSVC_RUNTIME_LIBRARY "MultiThreaded$<$<CONFIG:Debug>:Debug>")
    target_compile_options(sidfpbridge PRIVATE $<$<BOOL:${SIDFP_WERROR}>:/WX>)
elseif (MINGW)
    # Ship a single DLL without external MinGW runtime dependencies.
    target_link_options(sidfpbridge PRIVATE -static)
endif()

# Export exactly the sidfp_* functions. Windows already does that through the
# dllexport in sidfp_audio.h; ELF and Mach-O need a symbol list, because hidden
# visibility does not cover std templates instantiated on bridge types.
# The platform build scripts verify the export table.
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
