// The extern "C" surface. Everything here is a thin, exception-proof shim over
// SidFpPlayer; the behaviour lives in sid_player.cpp.

#include "sidfp_bridge.h"

#include <cstddef>
#include <exception>
#include <mutex>
#include <utility>

#include "bridge_common.h"
#include "engine_setup.h"
#include "sid_player.h"


// The managed mirrors in src/SidMe/Interop must change together with
// these, and so must SIDFP_ABI_VERSION.
static_assert(sizeof(SidFpSettings) == 112, "SidFpSettings ABI changed - update NativeSidSettings.cs and SIDFP_ABI_VERSION");
static_assert(offsetof(SidFpSettings, dacLeakage) == 72, "SidFpSettings tail moved - update NativeSidSettings.cs");
static_assert(offsetof(SidFpSettings, noiseLevel) == 96, "SidFpSettings tail moved - update NativeSidSettings.cs");
static_assert(offsetof(SidFpSettings, strongPulseSaw) == 100, "SidFpSettings tail moved - update NativeSidSettings.cs");
static_assert(offsetof(SidFpSettings, filterEnabled) == 104, "SidFpSettings tail moved - update NativeSidSettings.cs");
static_assert(sizeof(SidFpTuneInfo) == 1688, "SidFpTuneInfo ABI changed - update NativeTuneInfo.cs and SIDFP_ABI_VERSION");
static_assert(offsetof(SidFpTuneInfo, songLengthMs) == 1684, "SidFpTuneInfo tail moved - update NativeTuneInfo.cs");
static_assert(sizeof(SidFpDebugInfo) == 336, "SidFpDebugInfo ABI changed - update NativeDebugInfo.cs and SIDFP_ABI_VERSION");
static_assert(offsetof(SidFpDebugInfo, pcmWaits) == 320 && offsetof(SidFpDebugInfo, pcmUnderruns) == 324
              && offsetof(SidFpDebugInfo, pcmEnds) == 328, "SidFpDebugInfo PCM counters moved - update NativeDebugInfo.cs");
static_assert(offsetof(SidFpDebugInfo, maxCallbackGapUs) == 312 && offsetof(SidFpDebugInfo, maxLiveRenderUs) == 316,
              "SidFpDebugInfo timing fields moved - update NativeDebugInfo.cs");
static_assert(offsetof(SidFpDebugInfo, outputPeak) == 304, "SidFpDebugInfo tail moved - update NativeDebugInfo.cs");
static_assert(offsetof(SidFpDebugInfo, deviceRestarts) == 308, "SidFpDebugInfo tail moved - update NativeDebugInfo.cs");
static_assert(sizeof(SidFpCacheInfo) == 824, "SidFpCacheInfo ABI changed - update NativeCacheInfo.cs and SIDFP_ABI_VERSION");
static_assert(sizeof(SidFpCompareInfo) == 288, "SidFpCompareInfo ABI changed - update NativeCompareInfo.cs and SIDFP_ABI_VERSION");

using sidfp::detail::SidFpPlayer;

namespace
{
    SidFpPlayer* asPlayer(SidFpHandle handle)
    {
        return reinterpret_cast<SidFpPlayer*>(handle);
    }

    // sidfp_create is the one export that cannot report through sidfp_last_error,
    // because a failure destroys the object that owns the error buffer. The real
    // cause is almost always the audio device, so keep it in a process-scoped slot.
    sidfp::detail::ErrorText createError;

    // Letting a C++ exception cross an extern "C" frame that the CLR called through
    // P/Invoke is undefined behaviour, and in practice kills the process with no
    // diagnostic. Every export funnels through here instead: a null handle gets
    // invalidHandle, an exception gets onException plus a message the managed side
    // can read with sidfp_last_error. reportException neither throws nor allocates,
    // so the handler cannot itself throw. Allocation failures in loadMemory, the
    // render paths and the cache are the realistic sources.
    template <typename R, typename Fn>
    R call(SidFpHandle handle, R invalidHandle, R onException, Fn&& body)
    {
        SidFpPlayer* player = asPlayer(handle);
        if (player == nullptr)
            return invalidHandle;

        try
        {
            return body(*player);
        }
        catch (const std::exception& ex)
        {
            player->reportException(ex.what());
        }
        catch (...)
        {
            player->reportException(nullptr);
        }
        return onException;
    }

    template <typename Fn>
    int32_t callResult(SidFpHandle handle, Fn&& body)
    {
        return call<int32_t>(handle, -1, SIDFP_RESULT_EXCEPTION, std::forward<Fn>(body));
    }
}

SIDFP_API int32_t sidfp_abi_version(void)
{
    return SIDFP_ABI_VERSION;
}

SIDFP_API int32_t sidfp_settings_size(void)
{
    return static_cast<int32_t>(sizeof(SidFpSettings));
}

SIDFP_API int32_t sidfp_tune_info_size(void)
{
    return static_cast<int32_t>(sizeof(SidFpTuneInfo));
}

SIDFP_API int32_t sidfp_debug_info_size(void)
{
    return static_cast<int32_t>(sizeof(SidFpDebugInfo));
}

SIDFP_API int32_t sidfp_cache_info_size(void)
{
    return static_cast<int32_t>(sizeof(SidFpCacheInfo));
}

SIDFP_API int32_t sidfp_compare_info_size(void)
{
    return static_cast<int32_t>(sizeof(SidFpCompareInfo));
}

SIDFP_API SidFpHandle sidfp_create(
    int32_t sampleRate,
    int32_t stereo,
    const uint8_t* kernalRom,
    int32_t kernalLength,
    const uint8_t* basicRom,
    int32_t basicLength,
    const uint8_t* chargenRom,
    int32_t chargenLength)
{
    try
    {
        auto* player = new SidFpPlayer(
            sampleRate,
            stereo != 0,
            sidfp::detail::RomImages::fromCaller(kernalRom, kernalLength, basicRom, basicLength, chargenRom, chargenLength));
        createError.clear();
        return reinterpret_cast<SidFpHandle>(player);
    }
    catch (const std::exception& ex)
    {
        createError.set(ex.what() != nullptr && *ex.what() != '\0' ? ex.what() : "Unknown native exception.");
        return nullptr;
    }
    catch (...)
    {
        createError.set("Unknown native exception.");
        return nullptr;
    }
}

SIDFP_API const char* sidfp_last_create_error(void)
{
    return createError.c_str();
}

SIDFP_API void sidfp_destroy(SidFpHandle handle)
{
    // Not routed through call(): the object is going away, so there is nowhere to
    // report to and nothing the caller could do.
    try { delete asPlayer(handle); } catch (...) { }
}

SIDFP_API int32_t sidfp_load_memory(SidFpHandle handle, const uint8_t* sidData, int32_t sidDataLength, int32_t subtune)
{
    return callResult(handle, [&](SidFpPlayer& p) { return p.loadMemory(sidData, sidDataLength, subtune); });
}

SIDFP_API int32_t sidfp_get_tune_info(SidFpHandle handle, SidFpTuneInfo* info)
{
    return callResult(handle, [&](SidFpPlayer& p) { return p.getTuneInfo(info); });
}

SIDFP_API int32_t sidfp_get_chip_info(SidFpHandle handle, uint32_t chip, uint16_t* base, int32_t* requested, int32_t* effective)
{
    return callResult(handle, [&](SidFpPlayer& p) { return p.getChipInfo(chip, base, requested, effective); });
}

SIDFP_API int32_t sidfp_play(SidFpHandle handle)
{
    return callResult(handle, [](SidFpPlayer& p) { return p.play(); });
}

SIDFP_API int32_t sidfp_pause(SidFpHandle handle)
{
    return callResult(handle, [](SidFpPlayer& p) { return p.pause(); });
}

SIDFP_API int32_t sidfp_stop(SidFpHandle handle)
{
    return callResult(handle, [](SidFpPlayer& p) { return p.stop(); });
}

SIDFP_API int32_t sidfp_set_subtune(SidFpHandle handle, int32_t subtune)
{
    return callResult(handle, [&](SidFpPlayer& p) { return p.setSubtune(subtune); });
}

SIDFP_API int32_t sidfp_is_playing(SidFpHandle handle)
{
    return call<int32_t>(handle, 0, 0, [](SidFpPlayer& p) { return p.isPlaying(); });
}

SIDFP_API uint32_t sidfp_time_ms(SidFpHandle handle)
{
    return call<uint32_t>(handle, 0u, 0u, [](SidFpPlayer& p) { return p.timeMs(); });
}

SIDFP_API void sidfp_set_volume(SidFpHandle handle, float volume)
{
    call<int>(handle, 0, 0, [&](SidFpPlayer& p) { p.setVolume(volume); return 0; });
}

SIDFP_API int32_t sidfp_get_debug_info(SidFpHandle handle, SidFpDebugInfo* info)
{
    return callResult(handle, [&](SidFpPlayer& p) { return p.getDebugInfo(info); });
}

SIDFP_API int32_t sidfp_get_settings(SidFpHandle handle, SidFpSettings* settings)
{
    return callResult(handle, [&](SidFpPlayer& p) { return p.getSettings(settings); });
}

SIDFP_API int32_t sidfp_set_settings(SidFpHandle handle, const SidFpSettings* settings)
{
    return callResult(handle, [&](SidFpPlayer& p) { return p.setSettings(settings); });
}

SIDFP_API int32_t sidfp_cache_start(SidFpHandle handle, uint32_t targetMs, const char* wavPath)
{
    return callResult(handle, [&](SidFpPlayer& p) { return p.startCacheRender(targetMs, wavPath); });
}

SIDFP_API int32_t sidfp_cache_cancel(SidFpHandle handle)
{
    return callResult(handle, [](SidFpPlayer& p) { return p.cancelCache(); });
}

SIDFP_API int32_t sidfp_cache_get_info(SidFpHandle handle, SidFpCacheInfo* info)
{
    return callResult(handle, [&](SidFpPlayer& p) { return p.getCacheInfo(info); });
}

SIDFP_API int32_t sidfp_cache_get_last_export(SidFpHandle handle, SidFpCacheInfo* info)
{
    return callResult(handle, [&](SidFpPlayer& p) { return p.getLastExport(info); });
}

SIDFP_API int32_t sidfp_cache_seek_ms(SidFpHandle handle, uint32_t positionMs)
{
    return callResult(handle, [&](SidFpPlayer& p) { return p.seekCacheMs(positionMs); });
}

SIDFP_API int32_t sidfp_cache_set_playback(SidFpHandle handle, int32_t enabled)
{
    return callResult(handle, [&](SidFpPlayer& p) { return p.setCachePlayback(enabled); });
}

SIDFP_API int32_t sidfp_cache_take_over(SidFpHandle handle)
{
    return callResult(handle, [&](SidFpPlayer& p) { return p.takeOverCache(); });
}

SIDFP_API int32_t sidfp_set_muted_voices(SidFpHandle handle, uint32_t mask)
{
    return callResult(handle, [&](SidFpPlayer& p) { return p.setMutedVoices(mask & 0xfffu); });
}

SIDFP_API int32_t sidfp_set_muted_voices64(SidFpHandle handle, uint64_t mask)
{
    return callResult(handle, [&](SidFpPlayer& p) { return p.setMutedVoices(mask); });
}

SIDFP_API int32_t sidfp_compare_start(SidFpHandle handle, const SidFpSettings* other, uint32_t targetMs)
{
    return callResult(handle, [&](SidFpPlayer& p) { return p.startCompare(other, targetMs); });
}

SIDFP_API int32_t sidfp_compare_select(SidFpHandle handle, int32_t other)
{
    return callResult(handle, [&](SidFpPlayer& p) { return p.selectCompared(other != 0); });
}

SIDFP_API int32_t sidfp_compare_end(SidFpHandle handle)
{
    return callResult(handle, [](SidFpPlayer& p) { return p.endCompare(); });
}

SIDFP_API int32_t sidfp_compare_get_info(SidFpHandle handle, SidFpCompareInfo* info)
{
    return callResult(handle, [&](SidFpPlayer& p) { return p.getCompareInfo(info); });
}

SIDFP_API const char* sidfp_audio_backend(SidFpHandle handle)
{
    return call<const char*>(handle, "none", "none",
        [](SidFpPlayer& p) { return p.audioBackend(); });
}

SIDFP_API const char* sidfp_last_error(SidFpHandle handle)
{
    return call<const char*>(handle, "Invalid SID player handle.", "Could not read the last native error.",
        [](SidFpPlayer& p) { return p.lastError(); });
}
