#pragma once

// A thin owner of one miniaudio playback device. It keeps miniaudio.h, all
// 95,000 lines of it, out of every other translation unit.

#include <atomic>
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

        /// Returns miniaudio's ma_result, 0 on success. On PulseAudio a stream
        /// that has been idle long enough for the server to suspend its sink is
        /// reopened first; see audio_output.cpp.
        int start();

        /// Blocks until the callback has returned and will not be called again
        /// before the next start(). Safe to call when not started or not open.
        void stop();

        /// Closes and reopens a device that is started but does not keep time, and
        /// starts it again. Does nothing once playing is false: whoever cleared it
        /// is about to stop the device, or has. True when the device was reopened.
        bool restart(const std::atomic<bool>& playing);

        /// Releases the device and its context. Idempotent.
        void uninit();

        /// miniaudio's name for the backend the device was last opened on:
        /// "WASAPI", "PulseAudio", "ALSA", ... "Null" when no real device could be
        /// opened and playback is silent, "none" before the first open. Static.
        const char* backendName() const;

    private:
        struct Device;
        std::unique_ptr<Device> device_;
    };
}
