#pragma once

// The PCM cache: a whole subtune prerendered into memory on a worker thread,
// optionally written out as a WAV, and played back with seeking.

#include <atomic>
#include <cstdint>
#include <mutex>
#include <string>
#include <thread>
#include <vector>

#include "bridge_common.h"
#include "engine_setup.h"
#include "sidfp_bridge.h"

namespace sidfp::detail
{
    /// Everything the worker needs, copied out of the player so the render runs
    /// against its own engine without touching live state.
    struct CacheRenderJob
    {
        std::vector<uint8_t> sidData;
        RomImages roms;
        SidFpSettings settings{};
        unsigned int subtune = 0;
        uint32_t targetMs = 0;
        uint64_t totalSamples = 0;
        std::string wavPath;   // empty: render to memory only
    };

    class PcmCache
    {
    public:
        explicit PcmCache(const AudioFormat& format);
        ~PcmCache();

        PcmCache(const PcmCache&) = delete;
        PcmCache& operator=(const PcmCache&) = delete;

        /// Cancels any running render, resets the cache for the job and starts the
        /// worker. Returns false if the thread could not be started, in which case
        /// nothing is rendering.
        bool start(CacheRenderJob job);

        /// Stops a running render and waits for the worker to finish. Leaves
        /// whatever was already rendered in place.
        void cancel();

        /// Stops any running render, waits for it, then drops the samples and every
        /// status field. One operation, under the same lock start() takes, so a
        /// worker that another thread started in between can never be left
        /// writing a WAV out of a buffer this has just freed.
        void clear();

        void fillInfo(SidFpCacheInfo& target) const;

        bool hasSamples() const;

        /// Moves the playback cursor, clamped to what has been rendered. False when
        /// the cache is empty.
        bool seekMs(uint32_t positionMs);

        void rewind();
        uint32_t positionMs() const;

        /// Whether the device callback plays from here instead of the live ring.
        bool playbackActive() const { return playback_.load(std::memory_order_acquire); }

        /// Switches the playback source. Turning it on fails when the cache is
        /// empty, checked under the same lock that clear() takes.
        bool setPlayback(bool enabled);

        /// Device-callback side. Copies scaled samples into out and advances the
        /// cursor; anything not written is left for the caller's silence. When
        /// every rendered sample has been played and no more are coming, clears
        /// playing and raises endOfStream while still holding the lock: a seek and
        /// play that slipped in after an unlocked end-of-stream decision would
        /// otherwise be undone by it. Returns the number of samples written.
        size_t fill(int16_t* out, size_t requestedSamples, float volume,
                    std::atomic<bool>& playing, std::atomic<bool>& endOfStream);

    private:
        void workerMain(CacheRenderJob job);
        int render(const CacheRenderJob& job, std::string& error);
        void publish(int result, const char* error, const CacheRenderJob& job, std::string wavPath);

        /// Cancel and join. Caller holds threadMutex_.
        void cancelLocked();

        const AudioFormat format_;

        // Guards the samples, the cursor and the status fields below. The device
        // callback takes it in cache playback mode, so nothing slow happens under it.
        mutable std::mutex mutex_;
        std::vector<int16_t> samples_;
        uint64_t cursor_ = 0;
        uint64_t targetSamples_ = 0;
        uint32_t targetMs_ = 0;
        std::string wavPath_;
        char error_[256]{};

        std::atomic<bool> playback_{false};
        std::atomic<bool> rendering_{false};
        std::atomic<bool> complete_{false};
        std::atomic<bool> cancel_{false};
        std::atomic<int> lastResult_{0};

        // Serialises starting and cancelling the worker. A cancel that released
        // the lock before the next spawn let two callers both see a joinable
        // thread, and assigning over a joinable std::thread calls std::terminate.
        std::mutex threadMutex_;
        std::thread worker_;
    };
}
