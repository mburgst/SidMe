#pragma once

// A thin owner of one miniaudio playback device. It keeps miniaudio.h, all
// 95,000 lines of it, out of every other translation unit.

#include <cstdint>
#include <memory>

#include "bridge_common.h"

namespace sidfp::detail
{
    class AudioOutput
    {
    public:
        /// Called on miniaudio's device thread for every buffer. out holds
        /// frameCount frames of interleaved int16 and must be filled completely.
        using Callback = void (*)(void* user, int16_t* out, uint32_t frameCount);

        AudioOutput();
        ~AudioOutput();

        AudioOutput(const AudioOutput&) = delete;
        AudioOutput& operator=(const AudioOutput&) = delete;

        /// Opens the default playback device. Returns miniaudio's ma_result,
        /// 0 on success. The callback may run as soon as start() succeeds.
        int init(const AudioFormat& format, Callback callback, void* user);

        /// Returns miniaudio's ma_result, 0 on success.
        int start();

        /// Blocks until the callback has returned and will not be called again
        /// before the next start(). Safe to call when not started or not open.
        void stop();

        /// Releases the device. Idempotent.
        void uninit();

    private:
        struct Device;
        std::unique_ptr<Device> device_;
    };
}
