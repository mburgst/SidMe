#include "pcm_cache.h"

#include <algorithm>
#include <cstring>
#include <exception>
#include <utility>

#include <sidplayfp/sidplayfp.h>
#include <sidplayfp/sidbuilder.h>
#include <sidplayfp/SidTune.h>

#include "filter_gate.h"
#include "loudness.h"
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

    bool PcmCache::cancel()
    {
        std::lock_guard<std::mutex> threadGuard(threadMutex_);
        cancelLocked();
        // The old voices were a stopgap while the new ones caught up. Once
        // the worker stops, playing them to their end would contradict the
        // mute controls. Keep the requested position even past the prefix.
        PcmSamples retired;
        std::lock_guard<std::mutex> guard(mutex_);
        retired.swap(previous_);
        playPrevious_ = false;
        resumeOnPlay_ = playback_.load(std::memory_order_acquire) && seekLimit_ != 0
            && cursor_ >= samples_.size() && samples_.size() < targetSamples_;
        return resumeOnPlay_;
    }

    uint32_t PcmCache::resumeTarget() const
    {
        std::lock_guard<std::mutex> guard(mutex_);
        return resumeOnPlay_ ? targetMs_ : 0;
    }

    bool PcmCache::sameSource(const CacheRenderJob& job) const
    {
        return job.mutedVoices == source_.mutedVoices && job.totalSamples == source_.totalSamples && sameTune(job);
    }

    bool PcmCache::caughtUp() const
    {
        // A quarter of a second past the cursor, so playback cannot overtake it again.
        const uint64_t margin = format_.msToSamples(250);
        return samples_.size() >= targetSamples_
            || static_cast<uint64_t>(samples_.size()) >= cursor_ + margin;
    }

    bool PcmCache::sameTune(const CacheRenderJob& job) const
    {
        return job.subtune == source_.subtune
            && job.sidData == source_.sidData
            && sameSettings(job.settings, source_.settings);
    }

    PcmCache::Start PcmCache::spawn(void (PcmCache::*body)(CacheRenderJob), CacheRenderJob job)
    {
        cancel_.store(false, std::memory_order_release);
        rendering_.store(true, std::memory_order_release);
        try
        {
            worker_ = std::thread(body, this, std::move(job));
        }
        catch (...)
        {
            // system_error when no thread is available, bad_alloc for its state.
            // Without this the flag stays true forever and the UI reports a render
            // that is not running.
            rendering_.store(false, std::memory_order_release);
            return Start::ThreadFailure;
        }

        return Start::Ready;
    }

    PcmCache::Start PcmCache::startExport(CacheRenderJob job)
    {
        {
            std::lock_guard<std::mutex> guard(mutex_);
            wavPath_ = job.wavPath;
            std::memset(error_, 0, sizeof(error_));
            lastResult_.store(0, std::memory_order_release);
        }

        return spawn(&PcmCache::exportMain, std::move(job));
    }

    bool PcmCache::canRemix(const CacheRenderJob& job)
    {
        std::lock_guard<std::mutex> threadGuard(threadMutex_);
        return sameTune(job);
    }

    // Only the length has changed. Reuse whole blocks and one partial
    // block without replaying the emulation or copying the audio. The worker
    // has been joined and threadMutex_ protects source_ throughout.
    void PcmCache::shorten(const CacheRenderJob& job)
    {
        PcmSamples prefix;
        prefix.prepare(static_cast<size_t>(job.totalSamples));
        std::lock_guard<std::mutex> guard(mutex_);
        prefix.takePrefix(samples_);
        prefix.swap(samples_);
        source_.totalSamples = targetSamples_ = job.totalSamples;
        targetMs_ = job.targetMs;
        cursor_ = std::min(cursor_, targetSamples_);
        seekLimit_ = std::min(seekLimit_, targetSamples_);
        waitingForSeek_ = false;

        // Only whole 100 ms steps contribute to A/B loudness.
        const size_t step = static_cast<size_t>(std::max(1, format_.sampleRate / 10)) * format_.channels;
        steps_.resize(std::min(steps_.size(), samples_.size() / step));
        ++generation_;
        wavPath_.clear(); // the old WAV covered a different duration
        wavPathTaken_ = false;
        std::memset(error_, 0, sizeof(error_));
        lastResult_.store(0, std::memory_order_release);
    }

    PcmCache::Start PcmCache::start(CacheRenderJob job)
    {
        std::lock_guard<std::mutex> threadGuard(threadMutex_);

        // A memory-only request adds no work to a matching render, including
        // one writing a WAV. A partial failed or cancelled render still needs
        // the resume path below. Read rendering first: publish sets it last.
        if (job.wavPath.empty() && sameSource(job)
            && (rendering_.load(std::memory_order_acquire) || complete_.load(std::memory_order_acquire)))
            return Start::Ready;

        // A worker already busy with this very cache. Checked under the lock,
        // which the worker takes to read its path.
        if (!job.wavPath.empty() && worker_.joinable()
            && rendering_.load(std::memory_order_acquire)
            && sameSource(job))
        {
            std::lock_guard<std::mutex> guard(mutex_);

            // K again while this file is being written, by the render that was
            // given it or by an export of the complete cache: it is already being
            // done. Falling through cancelled the write and started it over. A
            // failed or cancelled write clears the path, so it never matches.
            if (wavPath_ == job.wavPath)
                return Start::Ready;
            if (!wavPath_.empty() && rendering_.load(std::memory_order_acquire))
                return Start::ExportBusy;

            // K while the prerender is still running: hand it the WAV path to
            // write when it finishes. Starting the same render over threw away the
            // samples already made and, while they were playing, dropped playback
            // back to wherever the live engine had stopped. Too late once the
            // worker has read its path.
            if (!complete_.load(std::memory_order_acquire) && !wavPathTaken_)
            {
                wavPath_ = job.wavPath;
                return Start::Ready;
            }
        }

        const bool canShorten = !rendering_.load(std::memory_order_acquire)
            && complete_.load(std::memory_order_acquire)
            && job.totalSamples < source_.totalSamples && job.mutedVoices == source_.mutedVoices
            && sameTune(job);
        cancelLocked();
        if (canShorten)
        {
            shorten(job);
            return job.wavPath.empty() ? Start::Ready : startExport(std::move(job));
        }

        // K used to throw away a cache identical to the one it was about to
        // render: the user waited for the whole tune a second time, M and the
        // seek keys failed meanwhile, and cache playback dropped back to live.
        // complete_ is only ever set for the job recorded in source_ below, and
        // start() and clear() are the only writers of samples_ besides the worker,
        // which cancelLocked() has just joined.
        if (!job.wavPath.empty() && complete_.load(std::memory_order_acquire) && sameSource(job))
            return startExport(std::move(job));

        // A cancelled render of this exact source has a usable prefix. The
        // fresh engine must replay it to recover its state, but neither a seek
        // nor a WAV export needs to throw the prefix or cursor away.
        const bool resume = !complete_.load(std::memory_order_acquire) && sameSource(job);
        const bool compatible = sameTune(job);

        source_ = Source{job.sidData, job.settings, job.subtune, job.mutedVoices, job.totalSamples};

        // Free old blocks after releasing the lock. The device callback
        // must never wait for the release of a whole mix.
        PcmSamples previous;
        PcmSamples older;
        {
            std::lock_guard<std::mutex> guard(mutex_);
            const bool playOn = compatible && playback_.load(std::memory_order_acquire);
            if (!resume)
            {
                // Keep at most the audible source and the incoming mix. Track
                // the old seek range separately so repeated voice switches
                // cannot shorten it or bring a retired voice back.
                const auto range = std::max<uint64_t>(seekLimit_, active().size());
                seekLimit_ = playOn ? std::min(job.totalSamples, range) : 0;
                if (playOn && job.totalSamples > targetSamples_)
                    seekLimit_ = job.totalSamples; // a longer catalogue entry supersedes the old end
                if (!playOn || !playPrevious_)
                {
                    older.swap(previous_);
                    if (playOn)
                        previous_.swap(samples_);
                }
                playPrevious_ = playOn && !previous_.empty();
                previous.swap(samples_);
                steps_.clear();
                releasedSolo_ = false;
                ++generation_;
            }
            cursor_ = playOn ? std::min(cursor_, job.totalSamples) : 0;
            waitingForSeek_ = playOn && (waitingForSeek_ || resumeOnPlay_) && cursor_ >= active().size();
            resumeOnPlay_ = false;
            targetMs_ = job.targetMs;
            targetSamples_ = job.totalSamples;
            wavPath_ = job.wavPath;
            wavPathTaken_ = false;
            std::memset(error_, 0, sizeof(error_));
            lastResult_.store(0, std::memory_order_release);
            complete_.store(false, std::memory_order_release);
            if (!playOn)
                playback_.store(false, std::memory_order_release);
            rendering_.store(true, std::memory_order_release);   // before the callback can look
        }

        return spawn(&PcmCache::workerMain, std::move(job));
    }

    void PcmCache::clear()
    {
        std::lock_guard<std::mutex> threadGuard(threadMutex_);
        cancelLocked();

        PcmSamples previous;
        PcmSamples older;
        {
            std::lock_guard<std::mutex> guard(mutex_);
            older.swap(previous_);
            playPrevious_ = false;
            resumeOnPlay_ = false;
            seekLimit_ = 0;
            waitingForSeek_ = false;
            ++generation_;
            playback_.store(false, std::memory_order_release);
            complete_.store(false, std::memory_order_release);
            rendering_.store(false, std::memory_order_release);
            cancel_.store(false, std::memory_order_release);
            previous.swap(samples_);
            steps_.clear();
            releasedSolo_ = false;
            gain_.store(1.0f, std::memory_order_release);
            lastGain_ = 1.0f;
            cursor_ = 0;
            targetSamples_ = 0;
            targetMs_ = 0;
            wavPath_.clear();
            wavPathTaken_ = false;
            std::memset(error_, 0, sizeof(error_));
            lastResult_.store(0, std::memory_order_release);
        }
    }

    void PcmCache::fillInfo(SidFpCacheInfo& target) const
    {
        std::lock_guard<std::mutex> guard(mutex_);
        fillInfoLocked(target);
    }

    void PcmCache::lastExport(SidFpCacheInfo& target) const
    {
        std::lock_guard<std::mutex> guard(mutex_);
        target = lastExport_;
    }

    void PcmCache::fillInfoLocked(SidFpCacheInfo& target) const
    {
        const bool rendering = rendering_.load(std::memory_order_acquire);
        target.enabled = !active().empty() || rendering || resumeOnPlay_ ? 1 : 0;
        target.rendering = rendering ? 1 : 0;
        target.complete = complete_.load(std::memory_order_acquire) ? 1 : 0;
        target.playingFromCache = playback_.load(std::memory_order_acquire) ? 1 : 0;
        target.renderedSamples = static_cast<uint64_t>(samples_.size());
        target.totalSamples = targetSamples_;
        target.renderedMs = samples_.size() == targetSamples_ ? targetMs_ : format_.samplesToMs(samples_.size());
        target.totalMs = targetMs_;
        target.positionMs = cursor_ == targetSamples_ ? targetMs_ : format_.samplesToMs(cursor_);
        target.lastResult = lastResult_.load(std::memory_order_acquire);
        copyText(target.wavPath, wavPath_);
        static_assert(sizeof(target.lastError) == sizeof(error_), "cache error buffer must match SidFpCacheInfo.lastError");
        std::memcpy(target.lastError, error_, sizeof(error_));
    }

    bool PcmCache::hasSamples() const
    {
        std::lock_guard<std::mutex> guard(mutex_);
        return !active().empty();
    }

    bool PcmCache::seekMs(uint32_t positionMs)
    {
        std::lock_guard<std::mutex> guard(mutex_);
        const uint64_t prior = rendering_.load(std::memory_order_acquire) ? seekLimit_ : 0;
        const uint64_t rendered = std::min(targetSamples_, std::max<uint64_t>(prior, std::max(samples_.size(), active().size())));
        if (rendered == 0)
            return false;

        cursor_ = std::min(format_.msToSamples(positionMs), rendered);
        if (cursor_ < samples_.size())
            resumeOnPlay_ = false;
        if (playPrevious_ && caughtUp())
            playPrevious_ = false;
        waitingForSeek_ = cursor_ >= active().size() && cursor_ < targetSamples_;
        return true;
    }

    void PcmCache::rewind()
    {
        std::lock_guard<std::mutex> guard(mutex_);
        cursor_ = 0;
        waitingForSeek_ = false;
    }

    bool PcmCache::rewindIfFinished()
    {
        std::lock_guard<std::mutex> guard(mutex_);
        // The final cursor is the end even while a replacement mix is
        // growing. A cursor parked at its temporary frontier must wait.
        const bool finished = complete_.load(std::memory_order_acquire) || !rendering_.load(std::memory_order_acquire);
        if (targetSamples_ == 0 || (cursor_ < targetSamples_ && (!finished || cursor_ < active().size())))
            return false;

        cursor_ = 0;
        // An explicit restart is a chance to use the requested voices
        // immediately, even when the new mix has yet to publish its first block.
        playPrevious_ = false;
        waitingForSeek_ = samples_.empty() && !finished;
        return true;
    }

    uint32_t PcmCache::positionMs() const
    {
        std::lock_guard<std::mutex> guard(mutex_);
        return cursor_ == targetSamples_ ? targetMs_ : format_.samplesToMs(cursor_);
    }

    bool PcmCache::setPlayback(bool enabled)
    {
        std::lock_guard<std::mutex> guard(mutex_);
        if (!enabled)
        {
            playback_.store(false, std::memory_order_release);
            playPrevious_ = false;
            resumeOnPlay_ = false;
            waitingForSeek_ = false;
            return true;
        }

        if (active().empty() && !playback_.load(std::memory_order_acquire))
            return false;

        playback_.store(true, std::memory_order_release);
        return true;
    }

    bool PcmCache::takeOverAt(uint64_t sample, float level, bool pausedEnd)
    {
        std::lock_guard<std::mutex> guard(mutex_);
        // The device can advance after switchTo validated the request.
        // A real handover always needs a playable frame. At a shared,
        // paused end the next Play will rewind the selected mix instead.
        if (sample >= samples_.size())
        {
            if (!pausedEnd || sample != samples_.size())
                return false;
            const bool full = sample == targetSamples_ && complete_.load(std::memory_order_acquire);
            const bool failed = !rendering_.load(std::memory_order_acquire)
                && lastResult_.load(std::memory_order_acquire) < 0;
            if (!full && !failed)
                return false;
        }

        const uint64_t channels = static_cast<uint64_t>(format_.channels);
        sample -= sample % channels;
        playPrevious_ = false;
        resumeOnPlay_ = false;
        cursor_ = sample;
        waitingForSeek_ = false;
        setGain(level);
        lastGain_ = level;   // the source switch itself already has a crossfade
        playback_.store(true, std::memory_order_release);
        return true;
    }

    PcmCache::Extent PcmCache::extent() const
    {
        std::lock_guard<std::mutex> guard(mutex_);
        // The same "nothing more is coming" test fill() and rewindIfFinished() use.
        const bool rendering = rendering_.load(std::memory_order_acquire);
        const bool complete = complete_.load(std::memory_order_acquire);
        const bool failed = !rendering && !complete && lastResult_.load(std::memory_order_acquire) < 0;
        return Extent{ static_cast<uint64_t>(samples_.size()), targetSamples_, rendering && !complete,
            steps_.size(), generation_, releasedSolo_, failed };
    }

    PcmCache::Block PcmCache::fill(int16_t* out, size_t requestedSamples, float volume,
                                   std::atomic<bool>& playing, std::atomic<bool>& endOfStream)
    {
        size_t written = 0;
        std::lock_guard<std::mutex> guard(mutex_);
        const float targetGain = gain();
        if (resumeOnPlay_)
            return {0, Fill::Normal}; // the device is stopping at this position
        const PcmSamples& source_samples = active();
        const uint64_t end = std::min<uint64_t>(source_samples.size(), targetSamples_);
        while (written < requestedSamples)
        {
            if (cursor_ >= end)
            {
                // The end of the stream once nothing more can arrive: either the
                // render finished, or it stopped early (cancelled, or failed after
                // rendering, e.g. a WAV write error). Testing complete_ alone left
                // a partial cache playing silence forever with the device held.
                // rendering_ is cleared only after the worker's final append and
                // unlock, so seeing it false here means every sample is in.
                if (cursor_ >= targetSamples_ || complete_.load(std::memory_order_acquire) || !rendering_.load(std::memory_order_acquire))
                {
                    playing.store(false, std::memory_order_release);
                    endOfStream.store(true, std::memory_order_release);
                    return {written, Fill::End};
                }
                return {written, waitingForSeek_ ? Fill::Waiting : Fill::Underrun};
            }

            const size_t available = static_cast<size_t>(std::min<uint64_t>(
                end - cursor_,
                static_cast<uint64_t>(requestedSamples - written)));

            if (lastGain_ == targetGain)
            {
                const float level = volume * targetGain;
                for (size_t pos = 0; pos < available; )
                {
                    const auto run = source_samples.read(static_cast<size_t>(cursor_) + pos, available - pos);
                    for (size_t i = 0; i < run.count; ++i)
                        out[written + pos + i] = scaleSample(run.data[i], level);
                    pos += run.count;
                }
            }
            else
            {
                // A late loudness measurement arrived. Ramp over one device
                // block, with the same gain for both channels of a frame.
                const size_t channels = static_cast<size_t>(format_.channels);
                const float step = (targetGain - lastGain_) / static_cast<float>(available);
                for (size_t i = 0; i < available; i++)
                {
                    const float level = lastGain_ + step * static_cast<float>(i - i % channels);
                    out[written + i] = scaleSample(source_samples[static_cast<size_t>(cursor_) + i], volume * level);
                }
                lastGain_ = targetGain;
            }

            waitingForSeek_ = false;
            cursor_ += available;
            written += available;
        }

        return {written, Fill::Normal};
    }

    void PcmCache::fadeOut(int16_t* out, size_t count, uint64_t sample, float volume, size_t left, size_t total) const
    {
        std::lock_guard<std::mutex> guard(mutex_);
        const PcmSamples& from = active();
        const size_t channels = static_cast<size_t>(format_.channels);
        for (size_t i = 0; i < count && i < left && sample + i < from.size(); i++)
        {
            // The same weight for both channels of a frame.
            const float weight = static_cast<float>(left - (i - i % channels)) / static_cast<float>(total);
            const float old = static_cast<float>(from[static_cast<size_t>(sample) + i]) * volume;
            const float mixed = static_cast<float>(out[i]) * (1.0f - weight) + old * weight;
            out[i] = static_cast<int16_t>(std::clamp(static_cast<int>(mixed), -32768, 32767));
        }
    }

    uint64_t PcmCache::position() const
    {
        std::lock_guard<std::mutex> guard(mutex_);
        return cursor_;
    }

    bool PcmCache::louderThan(const PcmCache& other, size_t common, double& db) const
    {
        // Copied one after the other: never two caches' locks at once.
        if (common < 4)
            return false;
        std::vector<float> mine(common), theirs(common);
        {
            std::lock_guard<std::mutex> guard(mutex_);
            if (steps_.size() < common)
                return false;
            std::copy_n(steps_.begin(), common, mine.begin());
        }
        {
            std::lock_guard<std::mutex> guard(other.mutex_);
            if (other.steps_.size() < common)
                return false;
            std::copy_n(other.steps_.begin(), common, theirs.begin());
        }

        double mineLufs = 0.0;
        double theirLufs = 0.0;
        if (!loudnessOf(mine, common, mineLufs) || !loudnessOf(theirs, common, theirLufs))
            return false;
        db = mineLufs - theirLufs;
        return true;
    }

    template <typename Body>
    void PcmCache::runAndPublish(const CacheRenderJob& job, Body body)
    {
        int result = 0;
        std::string error;
        std::string written;
        // Text for the catch blocks, which must not allocate: the likeliest
        // exception here is bad_alloc, and a second one thrown from a handler
        // would leave this thread function and call std::terminate.
        char caught[256]{};

        try
        {
            result = body(error, written);
        }
        catch (const std::exception& ex)
        {
            result = -97;
            copyText(caught, ex.what());
        }
        catch (...)
        {
            result = -98;
            copyText(caught, "Unknown exception in the PCM cache worker.");
        }

        publish(result, caught[0] != '\0' ? caught : error.c_str(), job, std::move(written));
    }

    void PcmCache::workerMain(CacheRenderJob job)
    {
        runAndPublish(job, [&](std::string& error, std::string& written) { return render(job, error, written); });
    }

    void PcmCache::exportMain(CacheRenderJob job)
    {
        runAndPublish(job, [&](std::string& error, std::string& written)
        {
            // samples_ is stable: complete_ is set, nothing appends, and start()
            // and clear() join this thread before they touch it. The device
            // callback only reads it, under mutex_.
            written = job.wavPath;
            return writeWavFile(written, samples_, format_, error, &cancel_) ? 0 : -96;
        });
    }

    int PcmCache::render(const CacheRenderJob& job, std::string& error, std::string& wavPath)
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

        SetupStatus setup;
        bool releasedSolo = false;
        {
            const FilterGate gate(job.settings);
            setup = loadConfigured(engine, *builder, tune, job.settings, format_.sampleRate, job.mutedVoices,
                                   job.sourceChips, &releasedSolo);
        }
        if (setup != SetupStatus::Ready)
        {
            error = engine.error();
            return setup == SetupStatus::ConfigFailed ? -92 : -91;
        }

        engine.initMixer(format_.channels == 2);
        if (engine.installedSIDs() == 0)
        {
            error = "libsidplayfp installed zero SID emulation devices.";
            return -92;
        }

        // Only the worker appends; the callback reads the published prefix.
        // At startup only the block directory needs space for the whole tune.
        samples_.prepare(static_cast<size_t>(job.totalSamples));
        size_t replay;
        {
            std::lock_guard<std::mutex> guard(mutex_);
            releasedSolo_ = releasedSolo;
            replay = samples_.size();
            steps_.reserve(static_cast<size_t>(job.targetMs / 100u + 1u));
        }

        std::vector<int16_t> chunk;
        std::vector<int16_t> scratch;
        LoudnessMeter meter(format_);
        std::vector<float> steps;
        chunk.reserve(static_cast<size_t>(std::min<uint64_t>(job.totalSamples, 48000ull * static_cast<uint64_t>(format_.channels))));

        while (!cancel_.load(std::memory_order_acquire))
        {
            {
                std::lock_guard<std::mutex> guard(mutex_);
                if (samples_.size() >= job.totalSamples)
                    break;
            }

            // Yield outside all locks. Recheck cancellation between sleeps
            // and let a slow live engine make progress without starving WAV
            // exports or B indefinitely, even if the device never recovers.
            for (int retry = 0; retry < 4 && job.liveRunningLow && job.liveRunningLow(); ++retry)
            {
                std::this_thread::sleep_for(std::chrono::milliseconds(4));
                if (cancel_.load(std::memory_order_acquire))
                    return 0;
            }

            RenderStatus status;
            {
                const FilterGate gate(job.settings);
                status = renderChunk(engine, format_.channels, scratch, chunk, nullptr);
            }
            switch (status)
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

            steps.clear();
            if (replay != 0)
            {
                // An interrupted prefix consists of whole render chunks.
                // The power-on delay and settings are identical on restart.
                if (chunk.size() > replay)
                {
                    error = "PCM render changed while resuming a partial cache.";
                    return -95;
                }
                meter.add(chunk.data(), chunk.size(), steps);
                replay -= chunk.size();
                continue;
            }

            // Only the worker appends. Count exactly the samples kept, even
            // if the last chunk would cross a loudness block boundary.
            const uint64_t remaining = job.totalSamples - samples_.size();
            const size_t toAppend = static_cast<size_t>(std::min<uint64_t>(remaining, chunk.size()));
            meter.add(chunk.data(), toAppend, steps);
            samples_.stage(chunk.data(), toAppend);
            PcmSamples heard;   // freed after the lock is released
            std::lock_guard<std::mutex> guard(mutex_);
            samples_.publish();
            steps_.insert(steps_.end(), steps.begin(), steps.end());
            if (!previous_.empty() && (!playPrevious_ || caughtUp() || samples_.size() >= previous_.size()))
            {
                heard.swap(previous_);
                playPrevious_ = false;
            }
        }

        if (cancel_.load(std::memory_order_acquire))
            return 0;

        // Rendering has finished and cancel_ is false, so this thread is the only
        // writer and samples_ is stable. Taking a full copy doubled peak memory
        // and, worse, held the mutex across a multi-megabyte memcpy that the
        // device callback needs when it is playing from the cache.
        // The path is read only now: an export requested while this render ran
        // was attached to it by start(), which checks wavPathTaken_ to know
        // whether it is still in time.
        {
            std::lock_guard<std::mutex> guard(mutex_);
            wavPathTaken_ = true;
            wavPath = wavPath_;
        }

        if (!writeWavFile(wavPath, samples_, format_, error, &cancel_))
            return -96;

        return 0;
    }

    void PcmCache::publish(int result, const char* error, const CacheRenderJob& job, std::string wavPath)
    {
        {
            std::lock_guard<std::mutex> guard(mutex_);

            // Once the loop has rendered every sample the cache is complete,
            // whatever then happens to the WAV: a cancel or a failed write loses
            // only the file, as with the export of a cache that was already
            // complete. The samples used to go with it, so K pressed again during
            // the write rendered the whole tune a second time, X dropped the cache
            // M was playing from, and a WAV that could not be created took a good
            // cache down with it.
            const bool rendered = job.totalSamples > 0 && samples_.size() >= job.totalSamples;
            complete_.store(rendered, std::memory_order_release);
            if (rendered)
            {
                // Re-stamped rather than trusted: a clear() from another thread
                // during the render zeroes them, and a completed cache must still
                // report its length.
                targetMs_ = job.targetMs;
                targetSamples_ = job.totalSamples;
            }

            const bool exporting = !wavPath_.empty();
            // Success first: a cancel that arrived after the file had been renamed
            // into place cannot undo it, and reporting it cancelled would hide a
            // file that was replaced. A file not written is not named. A render stopped
            // by a cancel returns 0 too, so 0 alone is not success.
            if (rendered && result == 0)
            {
                std::memset(error_, 0, sizeof(error_));
                lastResult_.store(0, std::memory_order_release);
                wavPath_ = std::move(wavPath);
            }
            else if (cancel_.load(std::memory_order_acquire) || result == 0)
            {
                copyText(error_, rendered ? "WAV export cancelled." : "Cache render cancelled.");
                lastResult_.store(1, std::memory_order_release);
                wavPath_.clear();
            }
            else
            {
                copyText(error_, error != nullptr && *error != '\0' ? error : "PCM cache render failed.");
                lastResult_.store(result, std::memory_order_release);
                wavPath_.clear();
            }
            // A load may take long enough to finish the write between the
            // session's last observation and clear(). Only this worker knows
            // which side of the final rename won. Memory renders leave it alone.
            if (exporting)
            {
                fillInfoLocked(lastExport_);
                lastExport_.rendering = 0;
            }
            rendering_.store(false, std::memory_order_release);
        }
    }
}
