#pragma once

#include <atomic>
#include <chrono>
#include <cstdint>
#include <memory>
#include <mutex>
#include <random>
#include <string>
#include <thread>
#include <vector>

#include <sidplayfp/sidplayfp.h>

#include "audio_output.h"
#include "bridge_common.h"
#include "engine_setup.h"
#include "pcm_cache.h"
#include "pcm_ring.h"
#include "sidfp_bridge.h"

class SidTune;
class sidbuilder;

namespace sidfp::detail
{
    /// The object behind a SidFpHandle. Every public method maps 1:1 onto an
    /// export and returns that export's result code; see sidfp_bridge.h.
    ///
    /// Threads: P/Invoke callers (any thread), the render thread (pcmThreadMain),
    /// miniaudio's device thread (audioCallback) and the cache worker inside
    /// PcmCache. mutex_ guards the engine, the tune and the settings. The device
    /// callback never takes it.
    class SidFpPlayer
    {
    public:
        SidFpPlayer(int sampleRate, bool stereo, RomImages roms);
        ~SidFpPlayer();

        SidFpPlayer(const SidFpPlayer&) = delete;
        SidFpPlayer& operator=(const SidFpPlayer&) = delete;

        int loadMemory(const uint8_t* sidData, int32_t sidDataLength, int32_t subtune);
        int getTuneInfo(SidFpTuneInfo* target);
        int getChipInfo(uint32_t chip, uint16_t* base, int32_t* requested, int32_t* effective);
        int play();
        int pause();
        int stop();
        int setSubtune(int32_t subtune);
        int isPlaying() const;
        uint32_t timeMs() const;
        void setVolume(float volume);
        int getSettings(SidFpSettings* target);
        int setSettings(const SidFpSettings* source);
        int startCacheRender(uint32_t targetMs, const char* wavPath);
        int cancelCache();
        int getCacheInfo(SidFpCacheInfo* target);
        int getLastExport(SidFpCacheInfo* target);
        int seekCacheMs(uint32_t positionMs);
        int setCachePlayback(int enabled);
        int takeOverCache();
        int setMutedVoices(uint64_t mask);
        int startCompare(const SidFpSettings* other, uint32_t targetMs);
        int selectCompared(bool other);
        int endCompare();
        int getCompareInfo(SidFpCompareInfo* target);
        const char* audioBackend() const { return audio_.backendName(); }
        int getDebugInfo(SidFpDebugInfo* target);
        const char* lastError() const;

        /// Records a C++ exception caught at the ABI boundary. Never throws and
        /// never allocates, because it runs inside a catch block.
        void reportException(const char* what) noexcept;

    private:
        static void audioCallback(void* user, int16_t* out, uint32_t frameCount);
        void fillDeviceBuffer(int16_t* out, uint32_t frameCount);

        /// The largest magnitude among the samples just handed to the device,
        /// after volume scaling. Lock-free, for the device callback.
        void publishPeak(const int16_t* out, size_t count);

        /// settings_ with the pinned power-on delay in place of a random one, for
        /// the live engine and every cache render alike. Caller holds mutex_.
        SidFpSettings effectiveSettings() const;

        /// A render of the tune as it is loaded, with the settings and the length still
        /// to be filled in. Caller holds mutex_ and has made sure of a tune.
        CacheRenderJob makeRenderJob() const;

        /// Clamps the length and works out the samples. False when there are none.
        bool setRenderLength(CacheRenderJob& job, uint32_t targetMs) const;

        /// The cache that is playing, null while the live engine is.
        PcmCache* heardCache()
        {
            return other_.playbackActive() ? &other_ : cache_.playbackActive() ? &cache_ : nullptr;
        }
        const PcmCache* heardCache() const { return const_cast<SidFpPlayer*>(this)->heardCache(); }

        /// What is being heard, in samples from the tune's start.
        uint64_t heardPosition() const;

        /// Changes over to a cache at the position being heard, between two device
        /// blocks. Caller holds mutex_. <paramref name="reserve"/> is how many samples a
        /// render that is still running must be ahead.
        int switchTo(PcmCache& target, float ownGain, float otherGain, bool fade, uint64_t reserve, const char* name);
        void switchAtBoundary();

        /// The change itself, by the device callback or, with the device standing still,
        /// by the caller.
        void performSwitch(bool pausedEnd = false);

        /// A comparison switched before the first measurable passage. Called
        /// by the render thread with mutex_ held, never in the audio callback.
        void matchPendingGain();
        bool measureDifference(double& db);

        /// Drops both renders and the comparison. After stopDevice().
        void clearCaches();

        void pcmThreadMain();

        /// Reopens an output device that plays in slow motion or not at all; for the render
        /// thread, with mutex_ not held.
        void watchDevice();

        /// Prepare the live source before starting or switching to it.
        int primeLive();

        /// Renders one live chunk. Must be called with mutex_ held. On failure the
        /// reason has been written to error.
        bool renderLive(std::vector<int16_t>& output, ErrorText& error);

        void recreateBuilder();
        void releaseUnusedBuilders();
        int configureEngineForLoadedTune();
        int loadAndConfigure(int loadFailCode);

        void stopDevice();
        void clearQueue();
        void resetRuntimeState();

        int fail(const char* message, int code);
        int fail(const std::string& message, int code);

        const AudioFormat format_;
        const LiveReserve reserve_{static_cast<size_t>(format_.sampleRate), static_cast<size_t>(format_.channels)};
        const RomImages roms_;

        sidplayfp engine_;
        std::unique_ptr<sidbuilder> builder_;
        // Builders the engine may still hold sidemu pointers into. Freed only once
        // the engine has let go of every emu they created.
        std::vector<std::unique_ptr<sidbuilder>> retiredBuilders_;
        int activeEmulationEngine_ = -1;
        std::unique_ptr<SidTune> tune_;
        bool tuneLoaded_ = false;
        std::vector<uint8_t> currentSidData_;
        // Guarded by mutex_; see sidfp_set_muted_voices64.
        uint64_t mutedVoices_ = 0;
        // Voices were changed for this tune: keep the lead short.
        bool voicesTouched_ = false;
        // That lead, and the underruns it was last judged by: a machine too busy for
        // it gets a longer one.
        size_t voiceLead_ = reserve_.lead;
        bool voiceLeadFilled_ = false;
        uint64_t voiceUnderruns_ = 0;
        unsigned int currentSubtune_ = 0;
        SidFpSettings settings_ = defaultSettings();


        mutable std::recursive_mutex mutex_;
        // Callers waiting for mutex_. A mutex goes to whoever asks first, and the
        // render thread asked again the moment it let go, so a call made while the
        // ring filled waited for all of it, a tenth of a second after every load.
        // The thread pauses between two chunks while this is not zero.
        mutable std::atomic<int> callersWaiting_{0};

        /// mutex_ for everything but the render thread.
        class CallerLock
        {
        public:
            explicit CallerLock(const SidFpPlayer& player)
                : guard_(player.mutex_, std::defer_lock)
            {
                player.callersWaiting_.fetch_add(1, std::memory_order_acq_rel);
                try { guard_.lock(); }
                catch (...) { player.callersWaiting_.fetch_sub(1, std::memory_order_acq_rel); throw; }
                player.callersWaiting_.fetch_sub(1, std::memory_order_acq_rel);
            }

        private:
            std::unique_lock<std::recursive_mutex> guard_;
        };
        std::atomic<bool> playing_{false};
        std::atomic<float> volume_{1.0f};

        PcmRing pcmRing_{PcmRingCapacity};
        // A speculative prefix at position zero, never consumed by the device.
        // Guarded by mutex_, like the engine that produced it.
        bool preparedForReturn_ = false;
        std::vector<int16_t> renderBuffer_;
        std::thread pcmThread_;
        std::atomic<bool> pcmThreadRun_{false};
        std::atomic<uint64_t> underrunCount_{0};
        std::atomic<uint32_t> pcmWaits_{0};
        std::atomic<uint32_t> pcmUnderruns_{0};
        std::atomic<uint32_t> pcmEnds_{0};
        // Raised when playback runs out on its own. The device callback must never
        // call ma_device_stop itself; miniaudio documents that as a deadlock.
        std::atomic<bool> endOfStream_{false};
        // Set when live rendering failed. Nothing more is rendered, and the device
        // callback ends the stream once the ring has played out. clearQueue()
        // resets it, on every path that resets or reloads the engine.
        std::atomic<bool> liveExhausted_{false};

        PcmCache cache_;
        // The render with the other settings of a comparison.
        PcmCache other_;
        bool comparing_ = false;   // guarded by mutex_
        bool gainPending_ = false;
        size_t lastGainSteps_ = 0;
        // Protected by mutex_. A fresh render can have exactly as many
        // measurements as its predecessor and a different loudness.
        struct Difference
        {
            uint64_t a = 0, b = 0;
            size_t steps = 0;
            bool measured = false;
            double db = 0.0;
        } difference_;

        std::atomic<uint64_t> callbackCount_{0};
        std::atomic<int64_t> lastCallbackUs_{0};
        std::atomic<uint32_t> maxCallbackGapUs_{0};
        uint32_t maxLiveRenderUs_ = 0; // guarded by mutex_
        std::atomic<uint32_t> deviceRestarts_{0};
        // The render thread's own: see watchDevice().
        std::atomic<uint64_t> framesRequested_{0};
        uint64_t windowFrames_ = 0;
        std::chrono::steady_clock::time_point watchedAt_{};
        std::chrono::milliseconds windowTime_{0};
        std::chrono::milliseconds windowLength_{DeviceWatchWindow};
        std::atomic<uint64_t> renderChunkCount_{0};
        std::atomic<int> lastPlayFrames_{0};
        std::atomic<int> lastMixedSamples_{0};
        std::atomic<int> lastBufferBytes_{0};
        std::atomic<int> lastDeviceStartResult_{0};
        // What the device was last given, for the checks and the debug line.
        std::atomic<int> outputPeak_{0};

        // A change of source asked for by switchTo() and made by the device callback at a
        // block boundary, at exactly the next sample. The fields after the state belong
        // to whoever holds it: the caller while None, the callback once it is Taken.
        enum class SwitchState { None, Asked, Taken };
        std::atomic<SwitchState> switchState_{SwitchState::None};
        PcmCache* switchTarget_ = nullptr; // null selects the primed live engine
        bool switchAccepted_ = false;
        float switchOwnGain_ = 1.0f;
        float switchOtherGain_ = 1.0f;
        bool switchFade_ = false;

        // The last moment of the source just left, faded out under the new one: two
        // settings meet at different sample values, which would click. The callback's
        // own, or the caller's while the device stands still.
        const PcmCache* fadeFrom_ = nullptr;
        uint64_t fadePosition_ = 0;
        float fadeGain_ = 1.0f;
        std::atomic<size_t> fadeLeft_{0};

        // The power-on delay the live engine and every cache render use while the
        // settings ask for a random one, drawn once per load. Guarded by mutex_.
        int32_t pinnedPowerOnDelay_ = 0;
        std::minstd_rand powerOnRandom_{static_cast<unsigned int>(std::chrono::steady_clock::now().time_since_epoch().count())};

        ErrorText lastError_;
        // Why live rendering stopped, reported in place of lastError_ while
        // liveExhausted_ is set. Written under mutex_, by the render thread and by
        // play() when priming fails.
        ErrorText liveError_;

        // Declared last so it is constructed after, and destroyed before, every
        // member the device callback reads. The destructor does not rely on that:
        // it stops and releases the device explicitly, in order.
        AudioOutput audio_;
    };
}
