#pragma once

// The PCM cache: a whole subtune prerendered into memory on a worker thread,
// optionally written out as a WAV, and played back with seeking.

#include <atomic>
#include <cstdint>
#include <functional>
#include <mutex>
#include <string>
#include <thread>
#include <vector>

#include "bridge_common.h"
#include "engine_setup.h"
#include "pcm_samples.h"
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
        uint64_t mutedVoices = 0;
        unsigned int sourceChips = 0;
        uint32_t targetMs = 0;
        uint64_t totalSamples = 0;
        std::string wavPath;   // empty: render to memory only
        std::function<bool()> liveRunningLow;
    };

    class PcmCache
    {
    public:
        explicit PcmCache(const AudioFormat& format);
        ~PcmCache();

        PcmCache(const PcmCache&) = delete;
        PcmCache& operator=(const PcmCache&) = delete;

        enum class Start { Ready, ExportBusy, ThreadFailure };

        /// Reuses a matching active or complete render, otherwise starts a new
        /// worker. A second destination cannot replace an attached export.
        ///
        /// A job with a WAV path whose tune, subtune, settings and length match the
        /// cache already complete in memory only writes that cache out: the samples,
        /// the cursor and the playback source are left as they are, so an export
        /// neither renders the tune a second time nor interrupts cache playback.
        ///
        /// A job that differs from the cache only in its muted voices does not
        /// interrupt playback either: the samples playing stay until the new ones
        /// have passed the cursor.
        Start start(CacheRenderJob job);

        /// A comparison may remix voices or adjust duration while B plays, but
        /// replacing its settings would discard its cursor and its audio.
        bool canRemix(const CacheRenderJob& job);

        /// Preserve the new mix's prefix, but never replay the old one after
        /// an explicit cancel. True when playback must wait at the cursor.
        bool cancel();
        uint32_t resumeTarget() const;

        /// Stops any running render, waits for it, then drops the samples and every
        /// status field. One operation, under the same lock start() takes, so a
        /// worker that another thread started in between can never be left
        /// writing a WAV out of a buffer this has just freed.
        void clear();

        void fillInfo(SidFpCacheInfo& target) const;
        void lastExport(SidFpCacheInfo& target) const;

        bool hasSamples() const;

        /// A voice change retains the seek range of the preceding render even
        /// after its mix is retired. The new mix may need time to reach it.
        bool seekMs(uint32_t positionMs);

        void rewind();

        /// Rewinds the cursor when it has reached the end of everything there will
        /// be: the render is complete or has stopped. Returns whether it did.
        bool rewindIfFinished();

        uint32_t positionMs() const;

        /// Whether the device callback plays from here instead of the live ring.
        bool playbackActive() const { return playback_.load(std::memory_order_acquire); }

        /// Switches the playback source. Turning it on fails when the cache is
        /// empty, checked under the same lock that clear() takes.
        bool setPlayback(bool enabled);

        /// Select the frame at sample only if it can be played. Recheck
        /// at the actual device boundary before committing either gain.
        /// A paused comparison may also select a shared final cursor.
        bool takeOverAt(uint64_t sample, float level, bool pausedEnd);

        /// How many samples have been rendered so far, how many the render is
        /// for, and whether more are coming: false once the render is complete
        /// or has stopped. Read under one lock, so a render that ends in between
        /// cannot pair a stale count with "no more".
        struct Extent
        {
            uint64_t samples;
            uint64_t target;
            bool growing;
            size_t loudnessSteps;
            uint64_t generation;
            bool releasedSolo;
            bool failed;
        };
        Extent extent() const;

        enum class Fill { Normal, Waiting, Underrun, End };
        struct Block { size_t samples; Fill status; };

        /// Device-callback side. Copies scaled samples into out and advances the
        /// cursor; anything not written is left for the caller's silence. When
        /// every rendered sample has been played and no more are coming, clears
        /// playing and raises endOfStream while still holding the lock: a seek and
        /// play that slipped in after an unlocked end-of-stream decision would
        /// otherwise be undone by it.
        Block fill(int16_t* out, size_t requestedSamples, float volume,
                   std::atomic<bool>& playing, std::atomic<bool>& endOfStream);

        /// Mixes this cache's samples from <paramref name="sample"/> on into a block that
        /// another source has filled, fading them out: <paramref name="left"/> of
        /// <paramref name="total"/> samples of the fade are still to come. The cursor stays.
        void fadeOut(int16_t* out, size_t count, uint64_t sample, float volume, size_t left, size_t total) const;

        /// The cursor, in samples from the tune's start.
        uint64_t position() const;

        /// What this cache is scaled by on top of the volume, to match another's loudness.
        void setGain(float gain) { gain_.store(gain, std::memory_order_release); }
        float gain() const { return gain_.load(std::memory_order_acquire); }

        /// How much louder than <paramref name="other"/> this render is, in dB, over the
        /// stretch that both have. False while there is nothing to compare.
        bool louderThan(const PcmCache& other, size_t common, double& db) const;

    private:
        /// What the samples in a complete cache were rendered from. Guarded by
        /// threadMutex_; only start() reads or writes it.
        struct Source
        {
            std::vector<uint8_t> sidData;
            SidFpSettings settings{};
            unsigned int subtune = 0;
            uint64_t mutedVoices = 0;
            uint64_t totalSamples = 0;
        };

        bool sameSource(const CacheRenderJob& job) const;
        bool sameTune(const CacheRenderJob& job) const;
        /// Whether the new render may take over from previous_. Caller holds mutex_.
        bool caughtUp() const;
        const PcmSamples& active() const { return playPrevious_ ? previous_ : samples_; }
        void shorten(const CacheRenderJob& job);
        Start startExport(CacheRenderJob job);
        Start spawn(void (PcmCache::*body)(CacheRenderJob), CacheRenderJob job);

        void workerMain(CacheRenderJob job);
        void exportMain(CacheRenderJob job);
        /// Runs a worker's work and publishes how it ended; body is
        /// int(std::string& error, std::string& wavPath).
        template <typename Body>
        void runAndPublish(const CacheRenderJob& job, Body body);
        /// Renders the job; wavPath receives the WAV path it wrote, if any.
        int render(const CacheRenderJob& job, std::string& error, std::string& wavPath);
        void publish(int result, const char* error, const CacheRenderJob& job, std::string wavPath);

        /// Cancel and join. Caller holds threadMutex_.
        void cancelLocked();

        const AudioFormat format_;

        // Guards the samples, the cursor and the status fields below. The device
        // callback takes it in cache playback mode, so nothing slow happens under it.
        mutable std::mutex mutex_;
        PcmSamples samples_;
        // The energy of every 100 ms of samples_, see LoudnessMeter.
        std::vector<float> steps_;
        uint64_t generation_ = 0;
        bool releasedSolo_ = false;
        // What plays while a render with other voices muted catches up with the
        // cursor, while playPrevious_ is set.
        PcmSamples previous_;
        bool playPrevious_ = false;
        bool resumeOnPlay_ = false;
        bool waitingForSeek_ = false; // seek or explicit resume ahead of available audio
        uint64_t seekLimit_ = 0;
        uint64_t cursor_ = 0;
        uint64_t targetSamples_ = 0;
        uint32_t targetMs_ = 0;
        std::string wavPath_;
        void fillInfoLocked(SidFpCacheInfo& target) const;
        SidFpCacheInfo lastExport_{};
        // Set once the worker has read wavPath_ to write it. Until then start()
        // may attach an export to the render that is running.
        bool wavPathTaken_ = false;
        char error_[256]{};

        std::atomic<float> gain_{1.0f};
        float lastGain_ = 1.0f;   // gain at the end of the last block, guarded by mutex_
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
        Source source_;
    };
}
