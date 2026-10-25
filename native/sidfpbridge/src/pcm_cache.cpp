#include "pcm_cache.h"

#include <algorithm>
#include <cstring>
#include <exception>
#include <utility>

#include <sidplayfp/sidplayfp.h>
#include <sidplayfp/sidbuilder.h>
#include <sidplayfp/SidTune.h>

#include "wav_writer.h"

namespace sidfp::detail
{
    PcmCache::PcmCache(const AudioFormat& format)
        : format_(format)
    {
    }

    PcmCache::~PcmCache()
    {
        std::lock_guard<std::mutex> threadGuard(threadMutex_);
        cancelLocked();
    }

    void PcmCache::cancelLocked()
    {
        cancel_.store(true, std::memory_order_release);
        if (worker_.joinable())
            worker_.join();
        rendering_.store(false, std::memory_order_release);
    }

    void PcmCache::cancel()
    {
        std::lock_guard<std::mutex> threadGuard(threadMutex_);
        cancelLocked();
    }

    bool PcmCache::start(CacheRenderJob job)
    {
        std::lock_guard<std::mutex> threadGuard(threadMutex_);
        cancelLocked();

        // Swapped out and freed after the lock is released: clear() keeps the
        // capacity, which after a long render is hundreds of megabytes, and the
        // device callback must not wait on free().
        std::vector<int16_t> previous;
        {
            std::lock_guard<std::mutex> guard(mutex_);
            previous.swap(samples_);
            cursor_ = 0;
            targetMs_ = job.targetMs;
            targetSamples_ = job.totalSamples;
            wavPath_ = job.wavPath;
            std::memset(error_, 0, sizeof(error_));
            lastResult_.store(0, std::memory_order_release);
            complete_.store(false, std::memory_order_release);
            playback_.store(false, std::memory_order_release);
        }

        cancel_.store(false, std::memory_order_release);
        rendering_.store(true, std::memory_order_release);
        try
        {
            worker_ = std::thread(&PcmCache::workerMain, this, std::move(job));
        }
        catch (...)
        {
            // system_error when no thread is available, bad_alloc for its state.
            // Without this the flag stays true forever and the UI reports a render
            // that is not running.
            rendering_.store(false, std::memory_order_release);
            return false;
        }

        return true;
    }

    void PcmCache::clear()
    {
        std::lock_guard<std::mutex> threadGuard(threadMutex_);
        cancelLocked();

        std::vector<int16_t> previous;
        {
            std::lock_guard<std::mutex> guard(mutex_);
            playback_.store(false, std::memory_order_release);
            complete_.store(false, std::memory_order_release);
            rendering_.store(false, std::memory_order_release);
            cancel_.store(false, std::memory_order_release);
            previous.swap(samples_);
            cursor_ = 0;
            targetSamples_ = 0;
            targetMs_ = 0;
            wavPath_.clear();
            std::memset(error_, 0, sizeof(error_));
            lastResult_.store(0, std::memory_order_release);
        }
    }

    void PcmCache::fillInfo(SidFpCacheInfo& target) const
    {
        std::lock_guard<std::mutex> guard(mutex_);
        const bool rendering = rendering_.load(std::memory_order_acquire);
        target.enabled = !samples_.empty() || rendering ? 1 : 0;
        target.rendering = rendering ? 1 : 0;
        target.complete = complete_.load(std::memory_order_acquire) ? 1 : 0;
        target.playingFromCache = playback_.load(std::memory_order_acquire) ? 1 : 0;
        target.renderedSamples = static_cast<uint64_t>(samples_.size());
        target.totalSamples = targetSamples_;
        target.renderedMs = format_.samplesToMs(static_cast<uint64_t>(samples_.size()));
        target.totalMs = targetMs_;
        target.positionMs = format_.samplesToMs(cursor_);
        target.lastResult = lastResult_.load(std::memory_order_acquire);
        copyText(target.wavPath, wavPath_);
        static_assert(sizeof(target.lastError) == sizeof(error_), "cache error buffer must match SidFpCacheInfo.lastError");
        std::memcpy(target.lastError, error_, sizeof(error_));
    }

    bool PcmCache::hasSamples() const
    {
        std::lock_guard<std::mutex> guard(mutex_);
        return !samples_.empty();
    }

    bool PcmCache::seekMs(uint32_t positionMs)
    {
        std::lock_guard<std::mutex> guard(mutex_);
        if (samples_.empty())
            return false;

        const uint64_t channels = static_cast<uint64_t>(format_.channels);
        uint64_t requested = format_.msToSamples(positionMs);
        requested -= requested % channels;
        const uint64_t rendered = static_cast<uint64_t>(samples_.size());
        if (requested > rendered)
            requested = rendered - (rendered % channels);

        cursor_ = requested;
        return true;
    }

    void PcmCache::rewind()
    {
        std::lock_guard<std::mutex> guard(mutex_);
        cursor_ = 0;
    }

    uint32_t PcmCache::positionMs() const
    {
        std::lock_guard<std::mutex> guard(mutex_);
        return format_.samplesToMs(cursor_);
    }

    bool PcmCache::setPlayback(bool enabled)
    {
        if (!enabled)
        {
            playback_.store(false, std::memory_order_release);
            return true;
        }

        std::lock_guard<std::mutex> guard(mutex_);
        if (samples_.empty())
            return false;

        playback_.store(true, std::memory_order_release);
        return true;
    }

    size_t PcmCache::fill(int16_t* out, size_t requestedSamples, float volume,
                          std::atomic<bool>& playing, std::atomic<bool>& endOfStream)
    {
        size_t written = 0;

        std::lock_guard<std::mutex> guard(mutex_);
        while (written < requestedSamples)
        {
            if (cursor_ >= samples_.size())
            {
                // The end of the stream once nothing more can arrive: either the
                // render finished, or it stopped early (cancelled, or failed after
                // rendering, e.g. a WAV write error). Testing complete_ alone left
                // a partial cache playing silence forever with the device held.
                // rendering_ is cleared only after the worker's final append and
                // unlock, so seeing it false here means every sample is in.
                if (complete_.load(std::memory_order_acquire) || !rendering_.load(std::memory_order_acquire))
                {
                    playing.store(false, std::memory_order_release);
                    endOfStream.store(true, std::memory_order_release);
                }
                break;
            }

            const size_t available = static_cast<size_t>(std::min<uint64_t>(
                static_cast<uint64_t>(samples_.size()) - cursor_,
                static_cast<uint64_t>(requestedSamples - written)));

            const int16_t* source = samples_.data() + static_cast<size_t>(cursor_);
            for (size_t i = 0; i < available; i++)
                out[written + i] = scaleSample(source[i], volume);

            cursor_ += available;
            written += available;
        }

        return written;
    }

    void PcmCache::workerMain(CacheRenderJob job)
    {
        int result = 0;
        std::string error;
        // Text for the catch blocks, which must not allocate: the likeliest
        // exception here is bad_alloc, and a second one thrown from a handler
        // would leave this thread function and call std::terminate.
        char caught[256]{};

        try
        {
            result = render(job, error);
        }
        catch (const std::exception& ex)
        {
            result = -97;
            copyText(caught, ex.what());
        }
        catch (...)
        {
            result = -98;
            copyText(caught, "Unknown exception in background PCM cache renderer.");
        }

        publish(result, caught[0] != '\0' ? caught : error.c_str(), job, std::move(job.wavPath));
    }

    int PcmCache::render(const CacheRenderJob& job, std::string& error)
    {
        sidplayfp engine;
        job.roms.applyTo(engine);

        std::unique_ptr<sidbuilder> builder = createSidBuilder(job.settings);

        SidTune tune(job.sidData.data(), static_cast<uint_least32_t>(job.sidData.size()));
        if (!tune.getStatus())
        {
            error = tune.statusString();
            return -90;
        }

        tune.selectSong(job.subtune);

        if (!engine.load(&tune))
        {
            error = engine.error();
            return -91;
        }

        if (!engine.config(makeSidConfig(job.settings, format_.sampleRate, builder.get())))
        {
            error = engine.error();
            return -92;
        }

        engine.initMixer(format_.channels == 2);
        if (engine.installedSIDs() == 0)
        {
            error = "libsidplayfp installed zero SID emulation devices.";
            return -92;
        }

        {
            // The total length is known before the render starts, so reserve once.
            // Growing geometrically meant copying the whole buffer on every
            // doubling, up to hundreds of MB, while holding the mutex the device
            // callback needs when it is playing from the cache. A bad_alloc here
            // is reported as -97.
            std::lock_guard<std::mutex> guard(mutex_);
            samples_.reserve(static_cast<size_t>(job.totalSamples));
        }

        std::vector<int16_t> chunk;
        std::vector<int16_t> scratch;
        chunk.reserve(static_cast<size_t>(std::min<uint64_t>(job.totalSamples, 48000ull * static_cast<uint64_t>(format_.channels))));

        while (!cancel_.load(std::memory_order_acquire))
        {
            {
                std::lock_guard<std::mutex> guard(mutex_);
                if (samples_.size() >= job.totalSamples)
                    break;
            }

            switch (renderChunk(engine, format_.channels, scratch, chunk, nullptr))
            {
                case RenderStatus::Ok:
                    break;
                case RenderStatus::PlayFailed:
                    error = engine.error();
                    return -93;
                case RenderStatus::MixOverrun:
                    error = "libsidplayfp mixed more samples than allocated during cache render.";
                    return -94;
                case RenderStatus::Empty:
                    error = "libsidplayfp produced no samples during cache render.";
                    return -95;
            }

            std::lock_guard<std::mutex> guard(mutex_);
            const uint64_t remaining = job.totalSamples > samples_.size()
                ? job.totalSamples - static_cast<uint64_t>(samples_.size())
                : 0;
            const size_t toAppend = static_cast<size_t>(std::min<uint64_t>(remaining, chunk.size()));
            samples_.insert(samples_.end(), chunk.begin(), chunk.begin() + toAppend);
        }

        if (cancel_.load(std::memory_order_acquire))
            return 0;

        // Rendering has finished and cancel_ is false, so this thread is the only
        // writer and samples_ is stable. Taking a full copy doubled peak memory
        // and, worse, held the mutex across a multi-megabyte memcpy that the
        // device callback needs when it is playing from the cache.
        if (!writeWavFile(job.wavPath, samples_, format_, error, &cancel_))
            return -96;

        return 0;
    }

    void PcmCache::publish(int result, const char* error, const CacheRenderJob& job, std::string wavPath)
    {
        {
            std::lock_guard<std::mutex> guard(mutex_);
            if (cancel_.load(std::memory_order_acquire))
            {
                copyText(error_, "Cache render cancelled.");
                lastResult_.store(1, std::memory_order_release);
                complete_.store(false, std::memory_order_release);
            }
            else if (result == 0)
            {
                // Re-stamped rather than trusted: a clear() from another thread
                // during the render zeroes them, and a completed cache must still
                // report its length.
                std::memset(error_, 0, sizeof(error_));
                lastResult_.store(0, std::memory_order_release);
                complete_.store(true, std::memory_order_release);
                targetMs_ = job.targetMs;
                targetSamples_ = job.totalSamples;
                wavPath_ = std::move(wavPath);
            }
            else
            {
                copyText(error_, error != nullptr && *error != '\0' ? error : "PCM cache render failed.");
                lastResult_.store(result, std::memory_order_release);
                complete_.store(false, std::memory_order_release);
            }
        }

        rendering_.store(false, std::memory_order_release);
    }
}
