#pragma once

#include <stdint.h>

#ifdef _WIN32
#define SIDFP_API __declspec(dllexport)
#else
#define SIDFP_API __attribute__((visibility("default")))
#endif

#ifdef __cplusplus
extern "C" {
#endif

typedef struct SidFpAudioDevice SidFpAudioDevice;

// Runs on the playback thread. Fill every interleaved sample and return without
// calling any device functions. The buffer is valid only during the callback.
typedef void (*SidFpFill)(void* user, int16_t* output, uint32_t samples);

SIDFP_API SidFpAudioDevice* sidfp_audio_open(int rate, int channels, int nullDevice, SidFpFill fill, void* user);
SIDFP_API int sidfp_audio_start(SidFpAudioDevice* device);
SIDFP_API void sidfp_audio_stop(SidFpAudioDevice* device);
SIDFP_API int sidfp_audio_restart(SidFpAudioDevice* device);
SIDFP_API const char* sidfp_audio_backend(SidFpAudioDevice* device);
// Joins the device thread. Neither fill nor user is accessed after this returns.
SIDFP_API void sidfp_audio_close(SidFpAudioDevice* device);

#ifdef __cplusplus
}
#endif
