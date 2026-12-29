#pragma once

// Constants and small helpers shared by every part of the bridge.

#include <algorithm>
#include <chrono>
#include <cstddef>
#include <cstdint>
#include <cstring>
#include <mutex>
#include <string>

namespace sidfp::detail
{
    // libsidplayfp's own frontend drives the new play(cycles) API in small chunks.
    // 2000 C64 cycles gives frequent mixer updates and avoids huge internal bursts.
    constexpr unsigned int PlayCyclesPerStep = 2000;
    constexpr unsigned int RenderCyclesPerChunk = 20000;

    // One hour of stereo 48 kHz int16 is about 660 MB of cache. Beyond that a
    // prerender is not a sensible thing to ask for.
    constexpr uint32_t MaxCacheRenderMs = 3600000;

    // 1.37 s of stereo 48 kHz audio. The render thread tops it up whenever
    // PcmChunkHeadroom is free, so about 1.2 s is buffered: enough to ride out
    // scheduler jitter on that thread. Loads and subtune and settings changes
    // flush it, so its size delays none of them. It is also how far ahead of the
    // heard position the engine runs; timeMs() therefore counts what the device
    // has taken from the ring, not what the engine has emulated.
    constexpr size_t PcmRingCapacity = 1u << 17;

    // Buffer filled before the device is started: roughly 250 ms at 48 kHz stereo.
    // Half of it would start a tune 20 ms sooner, which nobody notices, and leave a
    // busy machine half the time to get the render thread going.
    constexpr size_t PcmPrimeSamples = 24000;

    // Free space the render thread requires before rendering another chunk. One
    // chunk of RenderCyclesPerChunk is on the order of 2000 samples; this leaves
    // generous room so a write is never truncated.
    constexpr size_t PcmChunkHeadroom = 16384;

    // Lead over the device, twice the prime, above which the render thread pauses
    // after every chunk. Below it the thread pauses only when a caller waits.
    constexpr size_t PcmYieldLead = 2 * PcmPrimeSamples;

    // How far ahead the engine runs once voices have been muted for a tune: a
    // change is heard only when what was rendered before it has played out, more
    // than a second with the ring full. A quarter second was too short on
    // busy machines even with the background render stopped. Keep half a
    // second at 48 kHz stereo, increasing it under pressure.
    constexpr size_t PcmVoiceLead = 2 * PcmPrimeSamples;

    // One instance per background renderer. Once the device consumes its
    // reserve faster than the live producer can replenish it, wait for a
    // higher watermark before competing for CPU and the shared filter again.
    struct LiveReserve
    {
        static constexpr size_t low = PcmVoiceLead * 3 / 4;
        static constexpr size_t recovered = PcmVoiceLead * 7 / 8;
        bool waiting = false;

        bool defer(bool live, size_t samples)
        {
            waiting = live && samples < (waiting ? recovered : low);
            return waiting;
        }
    };

    // How long a comparison takes to fade from one setting to the other.
    constexpr uint32_t SwitchFadeMs = 10;

    // The playing device is judged over windows of this length, long enough for any
    // device to start, wireless ones included. One that took less than a quarter
    // of the audio the time called for is reopened.
    constexpr std::chrono::milliseconds DeviceWatchWindow{1500};
    constexpr int DeviceSlowDivisor = 4;

    // What libsidplayfp's romBank<N>::set copies out of each ROM pointer.
    constexpr size_t KernalRomBytes = 0x2000;
    constexpr size_t BasicRomBytes = 0x2000;
    constexpr size_t ChargenRomBytes = 0x1000;

    // A SID tune is at most 65662 bytes by libsidplayfp's own ceiling. This is the
    // point at which the bridge refuses to copy the caller's buffer at all, so a
    // mis-named 500 MB file cannot be duplicated into the process first.
    constexpr int32_t MaxSidDataLength = 1 << 20;

    template <size_t N>
    void copyText(char (&destination)[N], const char* source) noexcept
    {
        std::memset(destination, 0, N);
        if (source == nullptr)
            return;

        std::strncpy(destination, source, N - 1);
    }

    template <size_t N>
    void copyText(char (&destination)[N], const std::string& source) noexcept
    {
        copyText(destination, source.c_str());
    }

    /// Output format shared by the live device, the PCM cache and the WAV writer.
    struct AudioFormat
    {
        int sampleRate;
        int channels;

        uint64_t msToSamples(uint32_t ms) const
        {
            const uint64_t samples = (static_cast<uint64_t>(ms) * static_cast<uint64_t>(sampleRate) * static_cast<uint64_t>(channels)) / 1000ull;
            return samples - (samples % static_cast<uint64_t>(channels));
        }

        uint32_t samplesToMs(uint64_t samples) const
        {
            const uint64_t denominator = static_cast<uint64_t>(sampleRate) * static_cast<uint64_t>(channels);
            if (denominator == 0)
                return 0;
            // Invert the frame truncation in msToSamples. Report the last
            // integer millisecond whose start frame has been reached. At
            // 44.1 kHz, for example, 1 ms starts at frame 44, not frame 45.
            return static_cast<uint32_t>((samples * 1000ull + 999ull * static_cast<uint64_t>(channels)) / denominator);
        }
    };

    /// Scales and saturates one int16 sample. Multiplying by 1.0f is exact, so
    /// callers that skip the loop at unity gain get the same output either way.
    inline int16_t scaleSample(int16_t sample, float volume)
    {
        const int scaled = static_cast<int>(static_cast<float>(sample) * volume);
        return static_cast<int16_t>(std::clamp(scaled, -32768, 32767));
    }

    /// A fixed-size, mutex-guarded error message.
    ///
    /// Every operation is noexcept and none allocates. The exception guard at the
    /// ABI boundary records into one of these from inside a catch block, and the
    /// most likely exception there is bad_alloc; an allocating error path would
    /// throw again and carry the second exception out of an extern "C" frame.
    /// The buffer's address never changes, so c_str() is safe to hand across the
    /// C ABI: the worst a concurrent set() can do is change the text under the
    /// reader.
    class ErrorText
    {
    public:
        static constexpr size_t Capacity = 256;

        void set(const char* message) noexcept
        {
            std::lock_guard<std::mutex> guard(mutex_);
            copyText(text_, message != nullptr ? message : "Unknown error.");
        }

        void set(const std::string& message) noexcept { set(message.c_str()); }

        /// Copies another message whole. Not through set(const char*): strncpy
        /// from a buffer of the same size is what -Wstringop-truncation flags.
        void set(const ErrorText& other) noexcept
        {
            char copy[Capacity];
            other.copyTo(copy);
            std::lock_guard<std::mutex> guard(mutex_);
            std::memcpy(text_, copy, Capacity);
        }

        /// Writes prefix + detail, truncating rather than allocating.
        void set(const char* prefix, const char* detail) noexcept
        {
            std::lock_guard<std::mutex> guard(mutex_);
            copyText(text_, prefix);
            const size_t used = std::strlen(text_);
            std::strncat(text_, detail, sizeof(text_) - 1 - used);
        }

        /// Zeroes the whole buffer, not just the first byte: copyTo copies all of
        /// it into the ABI struct, and stale text after the terminator would
        /// reach any consumer that reads the full field.
        void clear() noexcept
        {
            std::lock_guard<std::mutex> guard(mutex_);
            std::memset(text_, 0, Capacity);
        }

        const char* c_str() const noexcept
        {
            std::lock_guard<std::mutex> guard(mutex_);
            return text_;
        }

        /// Copies the whole buffer, terminator included, into an ABI field of the
        /// same size.
        void copyTo(char (&destination)[Capacity]) const noexcept
        {
            std::lock_guard<std::mutex> guard(mutex_);
            std::memcpy(destination, text_, Capacity);
        }

    private:
        mutable std::mutex mutex_;
        char text_[Capacity]{};
    };
}
