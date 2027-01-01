#include "sid_player.h"

#include <algorithm>
#include <chrono>
#include <cmath>
#include <cstdio>
#include <cstring>
#include <exception>
#include <stdexcept>
#include <utility>

#include <sidplayfp/builders/residfp.h>
#include <sidplayfp/SidInfo.h>
#include <sidplayfp/SidTune.h>
#include <sidplayfp/SidTuneInfo.h>
#include <sidplayfp/sidbuilder.h>

#include "filter_gate.h"
#include "tune_info.h"

#ifdef _WIN32
#ifndef NOMINMAX
#define NOMINMAX
#endif
#include <windows.h>
#endif

namespace sidfp::detail
{
    namespace
    {
        // Only ever down: raising the quieter side could clip it.
        float attenuation(double db)
        {
            return db <= 0.0 ? 1.0f : static_cast<float>(std::pow(10.0, -db / 20.0));
        }

        /// subtune <= 0 means the tune's start song. Rejects rather than letting
        /// SidTune::selectSong clamp: that silently replaces an out-of-range
        /// request with the start song and returns it, never 0, so a check on its
        /// return value can never fire and a bad index used to report success
        /// while a different song played.
        bool resolveSubtune(const SidTuneInfo& info, int32_t subtune, unsigned int& resolved)
        {
            resolved = subtune <= 0 ? info.startSong() : static_cast<unsigned int>(subtune);
            return resolved != 0 && resolved <= info.songs();
        }
    }

    SidFpPlayer::SidFpPlayer(int sampleRate, bool stereo, RomImages roms)
        : format_{sampleRate > 0 ? sampleRate : 48000, stereo ? 2 : 1},
          roms_(std::move(roms)),
          cache_(format_),
          other_(format_)
    {
        recreateBuilder();
        roms_.applyTo(engine_);

        const int result = audio_.init(format_, &SidFpPlayer::audioCallback, this);
        lastDeviceStartResult_.store(result, std::memory_order_release);
        if (result != 0)
            throw std::runtime_error("miniaudio could not open an output device (ma_device_init returned " + std::to_string(result) + ").");

        // miniaudio's worker thread holds the device from init until uninit. If
        // anything after it throws, the constructor never completes, so the
        // destructor never runs, and sidfp_create's catch returns null while
        // operator delete reclaims storage that thread is still reading. Release
        // the device before letting the exception out.
        try
        {
            pcmThreadRun_.store(true, std::memory_order_release);
            pcmThread_ = std::thread(&SidFpPlayer::pcmThreadMain, this);
        }
        catch (...)
        {
            pcmThreadRun_.store(false, std::memory_order_release);
            audio_.uninit();
            throw;
        }
    }

    SidFpPlayer::~SidFpPlayer()
    {
        cache_.cancel();
        other_.cancel();
        stopDevice();

        // Stop the producer before anything it touches goes away.
        pcmThreadRun_.store(false, std::memory_order_release);
        if (pcmThread_.joinable())
            pcmThread_.join();

        audio_.uninit();
    }

    int SidFpPlayer::loadMemory(const uint8_t* sidData, int32_t sidDataLength, int32_t subtune)
    {
        if (sidData == nullptr || sidDataLength <= 0)
            return fail("No SID data was supplied.", -10);

        // Refuse before copying. libsidplayfp caps a tune at 65662 bytes, so a
        // mis-named large file was duplicated into the process only to be
        // rejected, and the copy was never released.
        if (sidDataLength > MaxSidDataLength)
            return fail("File is far too large to be a SID tune.", -17);

        // Parse and validate the new tune before touching the one that is
        // playing. A file libsidplayfp cannot read used to stop the current tune,
        // discard its PCM cache and unload it, all to report an error about a
        // different file. Parsing touches neither the engine nor the cache, and
        // the cache worker already builds SidTunes off this lock, so it needs none.
        std::vector<uint8_t> data(sidData, sidData + sidDataLength);
        auto tune = std::make_unique<SidTune>(data.data(), static_cast<uint_least32_t>(data.size()));
        if (!tune->getStatus())
            return fail(tune->statusString(), -11);

        const SidTuneInfo* info = tune->getInfo();
        if (info == nullptr)
            return fail("SidTune returned no metadata.", -12);

        unsigned int requested = 0;
        if (!resolveSubtune(*info, subtune, requested))
            return fail("Invalid subtune selection.", -16);

        // A BASIC tune runs the C64's BASIC interpreter, for which libsidplayfp has
        // no stand-in: without the ROM image its bank holds whatever the heap held,
        // and the tune played that as garbage or silence while the screen said
        // Playing. The interpreter calls KERNAL routines too, which the built-in
        // KERNAL replacement does not provide. 402 HVSC tunes are BASIC.
        if (info->compatibility() == SidTuneInfo::COMPATIBILITY_BASIC && (roms_.basic.empty() || roms_.kernal.empty()))
            return fail("This tune is a C64 BASIC program and needs the KERNAL and BASIC ROMs (kernal-901227-03.bin, basic-901226-01.bin) in the roms folder.", -18);

        // From here on the old tune is replaced, and a failure leaves none loaded.
        // The device stops first: clearing the cache switches the source back to
        // the live ring, and a callback in between played its stale audio.
        const CallerLock guard(*this);
        stopDevice();
        clearCaches();

        resetRuntimeState();
        tuneLoaded_ = false;


        // Detach the previous tune before loading the next one.
        //
        // sidbuilder::remove() is not callable: class sidbuilder carries no
        // SID_EXTERN, so none of its out-of-line members are exported from the
        // DLL and linking against remove() fails. Note also that this does NOT
        // release the installed SIDs -- Player::load returns immediately for a
        // null tune. The engine keeps its sidemu pointers until the next
        // Player::config, which is why builders are retired rather than freed.
        engine_.load(nullptr);

        currentSidData_ = std::move(data);
        tune_ = std::move(tune);

        // Frees the copy on any failure below. clear() would keep the capacity,
        // so the rejected file stayed resident for the life of the handle.
        struct DataGuard
        {
            std::vector<uint8_t>* data;
            bool keep = false;
            ~DataGuard() { if (!keep) std::vector<uint8_t>().swap(*data); }
        } dataGuard{&currentSidData_};

        currentSubtune_ = tune_->selectSong(requested);
        mutedVoices_ = 0;
        voicesTouched_ = false;

        // A fresh random power-on delay for each tune, as libsidplayfp would draw
        // it, but one value for the live engine and every cache render of the
        // tune. Each engine drew its own, from a generator seeded with the time in
        // seconds, so the cache rendered a differently timed copy of what was
        // heard; with one delay they render the same samples, and M can take over
        // at the very sample being played.
        pinnedPowerOnDelay_ = std::uniform_int_distribution<int>(0, SidConfig::MAX_POWER_ON_DELAY)(powerOnRandom_);

        const int result = loadAndConfigure(-13);
        if (result < 0)
            return result;

        tuneLoaded_ = true;
        dataGuard.keep = true;
        lastError_.clear();
        return 0;
    }

    int SidFpPlayer::getTuneInfo(SidFpTuneInfo* target)
    {
        const CallerLock guard(*this);

        if (target == nullptr)
            return fail("SidFpTuneInfo target was null.", -20);

        std::memset(target, 0, sizeof(SidFpTuneInfo));

        if (!tune_ || !tuneLoaded_)
            return 0;

        const SidTuneInfo* info = tune_->getInfo();
        if (info == nullptr)
            return fail("SidTune returned no active tune info.", -21);

        fillTuneInfo(*target, *tune_, *info, engine_.info());
        return 0;
    }

    int SidFpPlayer::getChipInfo(uint32_t chip, uint16_t* base, int32_t* requested, int32_t* effective)
    {
        const CallerLock guard(*this);
        if (!base || !requested || !effective)
            return fail("Chip information target was null.", -20);
        const SidTuneInfo* info = tune_ && tuneLoaded_ ? tune_->getInfo() : nullptr;
        if (!info || chip >= engine_.info().numberOfSIDs())
            return fail("That SID chip is not installed.", -21);

        const auto model = [](SidTuneInfo::model_t value) -> int32_t
        {
            switch (value)
            {
                case SidTuneInfo::SIDMODEL_6581: return 6581;
                case SidTuneInfo::SIDMODEL_8580: return 8580;
                case SidTuneInfo::SIDMODEL_ANY: return -1;
                default: return 0;
            }
        };
        *base = info->sidChipBase(chip);
        if (*base == 0 && (chip == 1 || chip == 2))
        {
            // libsidplayfp installs only nonzero extra addresses, in order.
            // With slot two empty, a third-slot override becomes chip two.
            const SidConfig& config = engine_.config();
            *base = chip == 1 && config.secondSidAddress != 0
                ? config.secondSidAddress : config.thirdSidAddress;
        }
        *requested = model(info->sidModel(chip));
        *effective = model(engine_.info().sidModel(chip));
        return 0;
    }

    int SidFpPlayer::primeLive()
    {
        // After a CPU halt only samples already in the ring are usable.
        // Another play(cycles) can otherwise emit frozen SID registers.
        if (liveExhausted_.load(std::memory_order_acquire))
            return pcmRing_.available() != 0 ? 0
                : fail("Live playback stopped after an emulation error. Press S to start the tune again.", -32);

        // A failed first Play has no audible tail, just like M completing a
        // cold background fill. Only preserve queued audio after a real read.
        preparedForReturn_ = pcmRing_.readCount() == 0;
        if (pcmRing_.prime(reserve_.prime, [this](auto& chunk) { return renderLive(chunk, liveError_); }))
        {
            preparedForReturn_ = false;
            return 0;
        }

        if (preparedForReturn_)
            pcmRing_.clear();
        liveExhausted_.store(true, std::memory_order_release);
        lastError_.set(liveError_);
        return -32;
    }

    int SidFpPlayer::play()
    {
        {
            const CallerLock guard(*this);

            if (!tune_ || !tuneLoaded_)
                return fail("No SID tune is loaded.", -30);

            if (PcmCache* heard = heardCache())
            {
                // Explicit cancellation during a voice change may have left
                // the new mix short of the cursor. Only Play, never Cancel,
                // relaunches that worker. The device waits at the held sample.
                const uint32_t resume = heard->resumeTarget();
                if (resume != 0)
                {
                    CacheRenderJob job = makeRenderJob();
                    if (!setRenderLength(job, resume) || cache_.start(std::move(job)) != PcmCache::Start::Ready)
                        return fail("Could not resume the PCM cache render.", -85);
                }
                else if (!heard->hasSamples() && !heard->extent().growing)
                    return fail("PCM cache is empty. Start cache rendering first.", -33);

                // A cache that has played to its end would end again in the first
                // device callback, so Space reported "Playing." over silence.
                // Start it over instead, as the live engine does after S.
                heard->rewindIfFinished();
            }
            else if (const int result = primeLive(); result < 0)
                return result;

            playing_.store(true, std::memory_order_release);
        }

        const int result = audio_.start();
        lastDeviceStartResult_.store(result, std::memory_order_release);
        if (result != 0)
        {
            playing_.store(false, std::memory_order_release);
            return fail("ma_device_start failed.", -31);
        }

        return 0;
    }

    int SidFpPlayer::pause()
    {
        const CallerLock guard(*this);
        stopDevice();
        return 0;
    }

    int SidFpPlayer::stop()
    {
        const CallerLock guard(*this);
        stopDevice();
        clearQueue();
        for (PcmCache* cache : {&cache_, &other_})
        {
            cache->setPlayback(false);
            cache->rewind();
        }

        const FilterGate gate(settings_);
        if (tune_ && tuneLoaded_ && !engine_.reset())
            return fail(engine_.error(), -40);

        applyAfterSidReset(builder_.get(), settings_);
        return 0;
    }

    int SidFpPlayer::setSubtune(int32_t subtune)
    {
        // Validate against the same tune we will change. A rejected selection
        // must not stop playback, discard a WAV export or drop either mix.
        const CallerLock guard(*this);

        if (!tune_ || !tuneLoaded_)
            return fail("No SID tune is loaded.", -50);

        const SidTuneInfo* info = tune_->getInfo();
        if (info == nullptr)
            return fail("SidTune returned no metadata.", -53);

        unsigned int requested = 0;
        if (!resolveSubtune(*info, subtune, requested))
            return fail("Invalid subtune selection.", -51);

        stopDevice();
        clearCaches();
        resetRuntimeState();
        currentSubtune_ = tune_->selectSong(requested);

        // A failed reload leaves the engine without a tune, so stop claiming one.
        // This path used to keep tuneLoaded_ true, unlike a failed load or a failed
        // settings change, and play() then rendered from the emptied engine.
        // Cleared before the attempt, not after a failure code, so an exception
        // out of Player::config (bad_alloc after sidRelease has already freed the
        // emus) leaves it false too.
        tuneLoaded_ = false;
        const int result = loadAndConfigure(-52);
        if (result < 0)
            return result;

        tuneLoaded_ = true;
        lastError_.clear();
        return 0;
    }

    int SidFpPlayer::isPlaying() const
    {
        return playing_.load(std::memory_order_acquire) ? 1 : 0;
    }

    uint32_t SidFpPlayer::timeMs() const
    {
        if (const PcmCache* heard = heardCache())
            return heard->positionMs();

        // What the device has played, counted from the tune's start: the ring is
        // cleared with the engine on every load, reset, subtune and settings
        // change, and both stand still while the cache plays. The engine's time
        // less what is still buffered gave the same, but read under the render
        // lock, so every clock read waited for the chunk being emulated.
        return format_.samplesToMs(static_cast<uint64_t>(pcmRing_.readCount()));
    }

    void SidFpPlayer::setVolume(float volume)
    {
        volume_.store(std::clamp(volume, 0.0f, 1.5f), std::memory_order_release);
    }

    int SidFpPlayer::getSettings(SidFpSettings* target)
    {
        if (target == nullptr)
            return fail("SidFpSettings target was null.", -70);

        const CallerLock guard(*this);
        *target = settings_;
        return 0;
    }

    int SidFpPlayer::setSettings(const SidFpSettings* source)
    {
        if (source == nullptr)
            return fail("SidFpSettings source was null.", -71);

        const CallerLock guard(*this);
        const auto normalized = normalizeSettings(*source);
        if (sameSettings(settings_, normalized))
            return 0; // keep the current position, both mixes and any export

        // Restarting is the caller's, as after a subtune change.
        stopDevice();
        clearCaches();
        settings_ = normalized;
        clearQueue();

        if (tune_ && tuneLoaded_)
        {
            // Re-load the current tune so C64/SID model and SID emulation backend
            // changes are applied consistently. sidbuilder::remove() is not
            // exported from the DLL, and this call releases no SIDs anyway; the
            // retired-builder list is what keeps that safe.
            engine_.load(nullptr);
            tuneLoaded_ = false;
            recreateBuilder();

            const int result = loadAndConfigure(-72);
            if (result < 0)
                return result;

            tuneLoaded_ = true;
        }

        lastError_.clear();
        return 0;
    }

    int SidFpPlayer::startCacheRender(uint32_t targetMs, const char* wavPath)
    {
        // No cancel here: PcmCache::start decides whether the running render is
        // replaced, or kept and given the WAV path to write when it finishes.
        CacheRenderJob job;
        {
            const CallerLock guard(*this);
            if (!tune_ || !tuneLoaded_ || currentSidData_.empty())
                return fail("No SID tune is loaded.", -80);
            job = makeRenderJob();
        }
        job.wavPath = wavPath != nullptr ? wavPath : "";

        if (!setRenderLength(job, targetMs))
            return fail("Invalid PCM cache target length.", -81);

        const auto started = cache_.start(std::move(job));
        if (started == PcmCache::Start::ExportBusy)
            return fail("Another WAV destination is already being written. Wait for it or cancel the export first.", -89);
        if (started != PcmCache::Start::Ready)
            return fail("Could not start the PCM cache render thread.", -85);

        lastError_.clear();
        return 0;
    }

    CacheRenderJob SidFpPlayer::makeRenderJob() const
    {
        CacheRenderJob job;
        job.sidData = currentSidData_;
        job.roms = roms_;
        job.settings = effectiveSettings();
        job.subtune = currentSubtune_;
        job.mutedVoices = mutedVoices_;
        job.sourceChips = engine_.installedSIDs();
        // Both workers are joined before their player or its ring goes away.
        // Leave the live producer room to refill before the first underrun.
        job.liveRunningLow = [this, reserve = reserve_]() mutable
        {
            const bool live = playing_.load(std::memory_order_acquire) && heardCache() == nullptr
                && !liveExhausted_.load(std::memory_order_acquire);
            return reserve.defer(live, pcmRing_.available());
        };
        return job;
    }

    bool SidFpPlayer::setRenderLength(CacheRenderJob& job, uint32_t targetMs) const
    {
        if (targetMs == 0)
            targetMs = 180000;
        // Clamp upwards too. targetMs is uint32, so an unclamped value asks for
        // roughly 800 GB of int16 samples and thrashes the machine until the
        // worker's bad_alloc handler finally reports failure.
        if (targetMs > MaxCacheRenderMs)
            targetMs = MaxCacheRenderMs;

        job.targetMs = targetMs;
        // Fractional frames (e.g. 1005 ms at 44.1 kHz) must never leave a
        // single channel's sample dangling at the end of a stereo WAV.
        job.totalSamples = format_.msToSamples(targetMs);
        return job.totalSamples != 0;
    }

    int SidFpPlayer::cancelCache()
    {
        const CallerLock guard(*this);
        // An ordinary partial render still plays to the end of its prefix.
        // A cancelled voice change outside that prefix instead holds the
        // cursor until Play resumes it. Never jump back to live or stop B.
        if (cache_.cancel() && heardCache() == &cache_)
        {
            stopDevice();
            return 1;
        }
        return 0;
    }

    int SidFpPlayer::getCacheInfo(SidFpCacheInfo* target)
    {
        if (target == nullptr)
            return fail("SidFpCacheInfo target was null.", -82);

        std::memset(target, 0, sizeof(SidFpCacheInfo));
        cache_.fillInfo(*target);
        if (other_.playbackActive())
        {
            target->playingFromCache = 1;
            target->positionMs = other_.positionMs();
        }
        return 0;
    }

    int SidFpPlayer::getLastExport(SidFpCacheInfo* target)
    {
        if (target == nullptr)
            return fail("SidFpCacheInfo target was null.", -82);
        cache_.lastExport(*target);
        return 0;
    }

    int SidFpPlayer::seekCacheMs(uint32_t positionMs)
    {
        PcmCache* heard = heardCache();
        if (!(heard != nullptr ? *heard : cache_).seekMs(positionMs))
            return fail("PCM cache is empty. Start cache rendering first.", -83);

        return 0;
    }

    int SidFpPlayer::setCachePlayback(int enabled)
    {
        const CallerLock guard(*this);
        if (enabled == 0)
        {
            if (heardCache() == nullptr)
                return 0;

            // A failed speculative render has no live tail to play out.
            // Even while paused, keep the usable PCM source selected.
            if (preparedForReturn_ && liveExhausted_.load(std::memory_order_acquire))
                return fail("Live preparation failed. Press S to reset the tune.", -32);
            // A later failure can still have a playable tail. Once that
            // tail has been consumed even a paused M must keep PCM selected.
            if (liveExhausted_.load(std::memory_order_acquire) && pcmRing_.available() == 0)
                return fail("Live playback stopped after an emulation error. Press S to start the tune again.", -32);

            // Finish any outstanding prefill before handing the device to
            // live. A failed prime leaves the cache playing. While paused,
            // Play will prime before it starts the device instead.
            const bool wasPlaying = playing_.load(std::memory_order_acquire);
            if (wasPlaying)
            {
                if (const int result = primeLive(); result < 0)
                    return result;
            }
            switchTarget_ = nullptr;
            switchAtBoundary();

            // A short cache may have ended while we were priming. The device
            // is still open: the producer can only consume its stop request
            // under our lock. Respect a pause or an end *before* M was pressed.
            if (wasPlaying && endOfStream_.exchange(false, std::memory_order_acq_rel))
                playing_.store(true, std::memory_order_release);
            return 0;
        }
        else if (other_.playbackActive())
            return 0;   // already from a cache, the one with the other settings

        if (!cache_.setPlayback(true))
            return fail("PCM cache is empty. Start cache rendering first.", -84);

        return 0;
    }

    int SidFpPlayer::takeOverCache()
    {
        const CallerLock guard(*this);
        if (heardCache() != nullptr)
            return 0;

        // No fade: it holds the very samples the live stream goes on with.
        return switchTo(cache_, 1.0f, 1.0f, false, 0, "The PCM cache");
    }

    uint64_t SidFpPlayer::heardPosition() const
    {
        // Of the live stream, what the device has taken: the ring is cleared with the
        // engine on every load, subtune and settings change, and the engine stands
        // still while a cache plays.
        const PcmCache* heard = heardCache();
        return heard != nullptr ? heard->position() : static_cast<uint64_t>(pcmRing_.readCount());
    }

    int SidFpPlayer::switchTo(PcmCache& target, float ownGain, float otherGain, bool fade, uint64_t reserve, const char* name)
    {
        // A render just started has no samples either, but will: that is "not yet".
        const PcmCache::Extent cached = target.extent();
        if (cached.samples == 0 && !cached.growing)
            return fail("PCM cache is empty. Start cache rendering first.", -84);

        const auto unavailable = [&](PcmCache::Extent extent)
        {
            // Still rendering, and the render's length reaches what is being heard
            // (or is not known, which no render started here leaves it).
            char message[200];
            if (extent.growing && heardPosition() < extent.target)
            {
                std::snprintf(message, sizeof(message), "%s has not yet reached the position being played. Try again in a moment.", name);
                return fail(message, -86);
            }

            // Playback has gone past where the render ends or will end: a tune
            // without a known length prerenders three minutes and plays on, and
            // rendering it again gives the same three minutes.
            const uint32_t endMs = format_.samplesToMs(extent.growing ? extent.target : extent.samples);
            char time[32];
            if (endMs < 1000)
                std::snprintf(time, sizeof(time), "00:00.%03u", static_cast<unsigned>(endMs));
            else
                std::snprintf(time, sizeof(time), "%02u:%02u",
                    static_cast<unsigned>(endMs / 60000u), static_cast<unsigned>((endMs / 1000u) % 60u));
            std::snprintf(message, sizeof(message),
                extent.growing
                    ? "%s will end at %s, at or before the position being played."
                    : "%s ends at %s, at or before the position being played, and renders no further.",
                name, time);
            return fail(message, -87);
        };

        const uint64_t heard = heardPosition();
        // At the common end of A and B the user can still choose which
        // mix Space will replay. Never allow this for live, a short target
        // or a device that is still playing. A new draft may need time to
        // render to the same end before it can be selected.
        bool pausedEnd = false;
        if (heard != 0 && (heard == cached.target || cached.failed) && !playing_.load(std::memory_order_acquire))
        {
            const auto* from = heardCache();
            if (from && from != &target)
            {
                const auto source = from->extent();
                if (heard == source.target && heard == cached.target)
                {
                    if (source.growing || cached.growing)
                        return fail("Waiting for both mixes to reach the end.", -86);
                    pausedEnd = heard == source.samples && heard == cached.samples;
                }
                // Two emulations can halt on the same instruction. Their
                // common playable prefix ends before the scheduled length.
                // A cancelled or still growing mix is not a terminal failure.
                else if (source.failed && cached.failed)
                    pausedEnd = heard == source.samples && heard == cached.samples;
            }
        }
        if (!pausedEnd && (heard >= cached.samples || (cached.growing && heard + reserve > cached.samples)))
            return unavailable(cached);

        switchTarget_ = &target;
        switchOwnGain_ = ownGain;
        switchOtherGain_ = otherGain;
        switchFade_ = fade;
        if (pausedEnd)
            performSwitch(true);
        else
            switchAtBoundary();
        return switchAccepted_ ? 0 : unavailable(target.extent());
    }

    void SidFpPlayer::switchAtBoundary()
    {
        if (playing_.load(std::memory_order_acquire))
        {
            // The device callback switches at a block boundary, so the first sample
            // it takes from the target is exactly the one the source had next.
            // Switching from here, between two blocks of an unknown size, repeated
            // or skipped whatever the device played meanwhile.
            switchState_.store(SwitchState::Asked, std::memory_order_release);
            // A deadline rather than 250 sleeps of 1 ms: at Windows' default timer
            // resolution each of those can last 15.6 ms, which made a stalled
            // device hold the UI for about four seconds.
            const auto deadline = std::chrono::steady_clock::now() + std::chrono::milliseconds(250);
            while (switchState_.load(std::memory_order_acquire) == SwitchState::Asked
                && playing_.load(std::memory_order_acquire) && std::chrono::steady_clock::now() < deadline)
                std::this_thread::sleep_for(std::chrono::milliseconds(1));

            // None only once the switch is complete: anything read after this
            // returns sees it.
            SwitchState asked = SwitchState::Asked;
            if (!switchState_.compare_exchange_strong(asked, SwitchState::None, std::memory_order_acq_rel))
            {
                while (switchState_.load(std::memory_order_acquire) != SwitchState::None)
                    std::this_thread::yield();
                return;
            }
            // No callback for a quarter of a second: the device has stalled, and
            // there is nothing being heard to stay in step with.
        }

        performSwitch();
    }

    void SidFpPlayer::performSwitch(bool pausedEnd)
    {
        PcmCache* from = heardCache();
        if (!switchTarget_)
        {
            fadeLeft_.store(0, std::memory_order_release);
            if (from != nullptr)
                from->setPlayback(false);
            return;
        }
        const uint64_t position = heardPosition();
        const float gain = switchTarget_ == &cache_ ? switchOwnGain_ : switchOtherGain_;
        switchAccepted_ = switchTarget_->takeOverAt(position, gain, pausedEnd);
        if (!switchAccepted_)
            return;

        if (switchFade_ && playing_.load(std::memory_order_acquire))
        {
            // The cache holds what the live engine would have gone on with.
            fadeFrom_ = from != nullptr ? from : &cache_;
            fadeGain_ = from != nullptr ? from->gain() : 1.0f;
            fadePosition_ = position;
            fadeLeft_.store(static_cast<size_t>(format_.msToSamples(SwitchFadeMs)), std::memory_order_release);
        }

        cache_.setGain(switchOwnGain_);
        other_.setGain(switchOtherGain_);
        if (from != nullptr && from != switchTarget_)
            from->setPlayback(false);
    }

    void SidFpPlayer::clearCaches()
    {
        comparing_ = false;
        fadeLeft_.store(0, std::memory_order_release);
        cache_.clear();
        other_.clear();
    }

    int SidFpPlayer::startCompare(const SidFpSettings* other, uint32_t targetMs)
    {
        if (other == nullptr)
            return fail("SidFpSettings source was null.", -100);

        const CallerLock guard(*this);
        if (!tune_ || !tuneLoaded_ || currentSidData_.empty())
            return fail("No SID tune is loaded.", -80);

        CacheRenderJob job = makeRenderJob();
        const int32_t ownDelay = job.settings.powerOnDelay;
        job.settings = normalizeSettings(*other);
        if (job.settings.powerOnDelay < 0)
            job.settings.powerOnDelay = ownDelay;

        if (!setRenderLength(job, targetMs))
            return fail("Invalid PCM cache target length.", -81);
        if (other_.playbackActive() && !other_.canRemix(job))
            return fail("Select A before replacing the settings of B.", -103);
        if (other_.start(std::move(job)) != PcmCache::Start::Ready)
            return fail("Could not start the PCM cache render thread.", -85);

        // A voice change restarts both renders without another selectCompared.
        gainPending_ = comparing_ && heardCache() != nullptr;
        lastGainSteps_ = 0;
        comparing_ = true;
        lastError_.clear();
        return 0;
    }

    int SidFpPlayer::selectCompared(bool other)
    {
        const CallerLock guard(*this);
        if (!comparing_)
            return fail("No comparison was started.", -101);

        // Live playback has the player's own settings too.
        if (other == other_.playbackActive())
            return 0;

        double db = 0.0;
        const bool measured = measureDifference(db);
        const int result = switchTo(other ? other_ : cache_, attenuation(-db), attenuation(db),
            true, format_.msToSamples(250), other ? "The render with the other settings" : "The PCM cache");
        if (result == 0)
        {
            gainPending_ = !measured;
            lastGainSteps_ = 0;
        }
        return result;
    }

    // Both renderers only append within a generation. Repeated polls of the
    // same common prefix therefore need neither copies nor a fresh LUFS pass.
    bool SidFpPlayer::measureDifference(double& db)
    {
        const auto a = cache_.extent();
        const auto b = other_.extent();
        // A's solo may contain only chip noise. Matching the restored
        // voices in B to that residual noise would silence them again.
        if (b.releasedSolo)
        {
            db = 0.0;
            return false;
        }
        const size_t common = std::min(a.loudnessSteps, b.loudnessSteps);
        if (a.generation != difference_.a || b.generation != difference_.b || common != difference_.steps)
        {
            Difference next{a.generation, b.generation, common, false, 0.0};
            next.measured = other_.louderThan(cache_, common, next.db);
            difference_ = next;
        }
        db = difference_.db;
        return difference_.measured;
    }

    void SidFpPlayer::matchPendingGain()
    {
        // Switching needs 250 ms in hand, measuring needs at least 400 ms
        // above the silence gate. Retry only after both meters have more data.
        const auto a = cache_.extent();
        const auto b = other_.extent();
        if (b.releasedSolo)
        {
            // A voice change can restart both renders without a new switch.
            cache_.setGain(1.0f);
            other_.setGain(1.0f);
            gainPending_ = false;
            return;
        }
        const size_t steps = std::min(a.loudnessSteps, b.loudnessSteps);
        if (steps == lastGainSteps_)
            return;

        lastGainSteps_ = steps;
        double db = 0.0;
        if (measureDifference(db))
        {
            cache_.setGain(attenuation(-db));
            other_.setGain(attenuation(db));
            gainPending_ = false;
        }
        else if (!a.growing && !b.growing)
            gainPending_ = false;
    }

    int SidFpPlayer::endCompare()
    {
        const CallerLock guard(*this);
        if (!comparing_)
            return 0;

        // Where the player's own render cannot go on, its live engine does, from
        // where it was left.
        if (other_.playbackActive() && selectCompared(false) < 0)
        {
            if (const int result = setCachePlayback(0); result < 0)
                return result;
        }

        const auto deadline = std::chrono::steady_clock::now() + std::chrono::milliseconds(100);
        while (playing_.load(std::memory_order_acquire) && fadeLeft_.load(std::memory_order_acquire) > 0
            && std::chrono::steady_clock::now() < deadline)
            std::this_thread::sleep_for(std::chrono::milliseconds(1));

        comparing_ = false;
        other_.clear();
        cache_.setGain(1.0f);
        lastError_.clear();
        return 0;
    }

    int SidFpPlayer::getCompareInfo(SidFpCompareInfo* target)
    {
        if (target == nullptr)
            return fail("SidFpCompareInfo target was null.", -102);

        std::memset(target, 0, sizeof(SidFpCompareInfo));
        const CallerLock guard(*this);
        if (!comparing_)
            return 0;

        SidFpCacheInfo render{};
        other_.fillInfo(render);
        target->active = 1;
        target->heardOther = other_.playbackActive() ? 1 : 0;
        target->rendering = render.rendering;
        target->complete = render.complete;
        target->renderedMs = render.renderedMs;
        target->lastResult = render.lastResult;
        std::memcpy(target->lastError, render.lastError, sizeof(target->lastError));

        double db = 0.0;
        target->measured = measureDifference(db) ? 1 : 0;
        target->differenceDb = static_cast<float>(db);
        return 0;
    }

    int SidFpPlayer::setMutedVoices(uint64_t mask)
    {
        const CallerLock guard(*this);
        if (!tune_ || !tuneLoaded_)
            return fail("No SID tune is loaded.", -88);

        mask &= (uint64_t{1} << (MaxSidChips * 4)) - 1;
        if (preparedForReturn_ && mask != mutedVoices_)
        {
            // The device is still reading PCM or has stopped, and live
            // never advanced beyond its starting point. Discard only this
            // speculative prefix. Never rewind an already heard live tune.
            const FilterGate gate(settings_);
            clearQueue();
            if (!engine_.reset())
            {
                liveError_.set(engine_.error());
                liveExhausted_.store(true, std::memory_order_release);
                return fail(engine_.error(), -40);
            }
            applyAfterSidReset(builder_.get(), settings_);
        }
        mutedVoices_ = mask;
        if (!voicesTouched_)
        {
            voicesTouched_ = true;
            voiceLead_ = reserve_.lead;
            voiceLeadFilled_ = false;
            voiceUnderruns_ = underrunCount_.load(std::memory_order_acquire);
        }
        applyMutedVoices(engine_, mutedVoices_);
        return 0;
    }

    int SidFpPlayer::getDebugInfo(SidFpDebugInfo* target)
    {
        if (target == nullptr)
            return fail("SidFpDebugInfo target was null.", -60);

        const CallerLock guard(*this);
        std::memset(target, 0, sizeof(SidFpDebugInfo));

        target->callbackCount = callbackCount_.load(std::memory_order_acquire);
        target->renderChunkCount = renderChunkCount_.load(std::memory_order_acquire);
        target->lastPlayFrames = lastPlayFrames_.load(std::memory_order_acquire);
        target->lastMixedSamples = lastMixedSamples_.load(std::memory_order_acquire);
        target->lastBufferBytes = lastBufferBytes_.load(std::memory_order_acquire);
        target->lastDeviceStartResult = lastDeviceStartResult_.load(std::memory_order_acquire);
        target->playing = isPlaying();
        target->installedSids = engine_.installedSIDs();
        target->queueSamples = static_cast<uint32_t>(std::min<std::size_t>(pcmRing_.available(), UINT32_MAX));
        target->underruns = static_cast<uint32_t>(std::min<uint64_t>(underrunCount_.load(std::memory_order_acquire), UINT32_MAX));
        target->outputPeak = outputPeak_.load(std::memory_order_relaxed);
        target->deviceRestarts = deviceRestarts_.load(std::memory_order_acquire);
        target->maxCallbackGapUs = maxCallbackGapUs_.load(std::memory_order_relaxed);
        target->maxLiveRenderUs = maxLiveRenderUs_;
        target->pcmWaits = pcmWaits_.load(std::memory_order_relaxed);
        target->pcmUnderruns = pcmUnderruns_.load(std::memory_order_relaxed);
        target->pcmEnds = pcmEnds_.load(std::memory_order_relaxed);
        // While a live failure is playing out, or once it has, its reason is what
        // the debug line must show. It has its own slot because lastError_ is
        // cleared by the next successful call, and the prerender that follows
        // every load usually makes one before anyone has read the failure.
        (liveExhausted_.load(std::memory_order_acquire) ? liveError_ : lastError_).copyTo(target->lastError);

        return 0;
    }

    const char* SidFpPlayer::lastError() const
    {
        return lastError_.c_str();
    }

    void SidFpPlayer::reportException(const char* what) noexcept
    {
        if (what != nullptr && *what != '\0')
            lastError_.set("Native exception: ", what);
        else
            lastError_.set("Unknown native exception.");
    }

    void SidFpPlayer::audioCallback(void* user, int16_t* out, uint32_t frameCount)
    {
        static_cast<SidFpPlayer*>(user)->fillDeviceBuffer(out, frameCount);
    }

    void SidFpPlayer::fillDeviceBuffer(int16_t* out, uint32_t frameCount)
    {
        callbackCount_.fetch_add(1, std::memory_order_acq_rel);
        framesRequested_.fetch_add(frameCount, std::memory_order_acq_rel);

        const size_t requestedSamples = static_cast<size_t>(frameCount) * static_cast<size_t>(format_.channels);
        std::memset(out, 0, requestedSamples * sizeof(int16_t));

        if (!playing_.load(std::memory_order_acquire))
        {
            outputPeak_.store(0, std::memory_order_relaxed);
            return;
        }

        // Only this callback writes the maximum. No logging or locks here.
        using namespace std::chrono;
        const int64_t now = duration_cast<microseconds>(steady_clock::now().time_since_epoch()).count();
        const int64_t last = lastCallbackUs_.exchange(now, std::memory_order_relaxed);
        if (last != 0 && now - last > maxCallbackGapUs_.load(std::memory_order_relaxed))
            maxCallbackGapUs_.store(static_cast<uint32_t>(std::min<int64_t>(now - last, UINT32_MAX)), std::memory_order_relaxed);

        const float volume = volume_.load(std::memory_order_acquire);

        // The change to another source happens here, between two blocks, at exactly the
        // sample this block would have started with.
        SwitchState asked = SwitchState::Asked;
        if (switchState_.compare_exchange_strong(asked, SwitchState::Taken, std::memory_order_acq_rel))
        {
            performSwitch();
            switchState_.store(SwitchState::None, std::memory_order_release);
        }

        if (PcmCache* heard = heardCache())
        {
            const auto block = heard->fill(out, requestedSamples, volume, playing_, endOfStream_);
            switch (block.status)
            {
                case PcmCache::Fill::Normal: break;
                case PcmCache::Fill::Waiting: pcmWaits_.fetch_add(1, std::memory_order_relaxed); break;
                case PcmCache::Fill::Underrun: pcmUnderruns_.fetch_add(1, std::memory_order_relaxed); break;
                case PcmCache::Fill::End: pcmEnds_.fetch_add(1, std::memory_order_relaxed); break;
            }
            const size_t filled = block.samples;
            if (const size_t left = fadeLeft_.load(std::memory_order_acquire); left > 0)
            {
                fadeFrom_->fadeOut(out, filled, fadePosition_, volume * fadeGain_, left, static_cast<size_t>(format_.msToSamples(SwitchFadeMs)));
                fadePosition_ += filled;
                fadeLeft_.store(left - std::min(left, filled), std::memory_order_release);
            }
            publishPeak(out, requestedSamples);
            return;
        }

        // Realtime section: a few atomics and a memcpy. No lock, no allocation, no
        // emulation. The render thread keeps the ring fed.
        const size_t read = pcmRing_.read(out, requestedSamples);
        if (read < requestedSamples)
        {
            if (liveExhausted_.load(std::memory_order_acquire))
            {
                // Everything rendered before the failure has now been played.
                // The render thread sees the flags and releases the device.
                playing_.store(false, std::memory_order_release);
                endOfStream_.store(true, std::memory_order_release);
            }
            else
            {
                underrunCount_.fetch_add(1, std::memory_order_acq_rel);
            }
        }

        if (volume != 1.0f)
        {
            for (size_t i = 0; i < read; i++)
                out[i] = scaleSample(out[i], volume);
        }

        // Anything not filled stays as the silence memset above, so an underrun
        // is a short gap rather than a stalled device.
        publishPeak(out, read);
    }

    void SidFpPlayer::publishPeak(const int16_t* out, size_t count)
    {
        int peak = 0;
        for (size_t i = 0; i < count; i++)
        {
            const int magnitude = out[i] < 0 ? -static_cast<int>(out[i]) : static_cast<int>(out[i]);
            if (magnitude > peak)
                peak = magnitude;
        }
        outputPeak_.store(peak, std::memory_order_relaxed);
    }

    SidFpSettings SidFpPlayer::effectiveSettings() const
    {
        SidFpSettings effective = settings_;
        if (effective.powerOnDelay < 0)
            effective.powerOnDelay = pinnedPowerOnDelay_;
        return effective;
    }

    namespace
    {
        /// The smallest tune there is: init and play are the same RTS.
        const std::vector<uint8_t>& silentTune()
        {
            static const std::vector<uint8_t> tune = []
            {
                std::vector<uint8_t> data(0x7c, 0);
                const uint8_t head[] = {'P', 'S', 'I', 'D', 0, 2, 0, 0x7c, 0x10, 0, 0x10, 0, 0x10, 0, 0, 1, 0, 1};
                std::copy(std::begin(head), std::end(head), data.begin());
                data.insert(data.end(), 2, 0x60);   // one byte alone is refused as truncated
                return data;
            }();
            return tune;
        }

        /// libresidfp computes its filter and waveform tables, shared by every chip
        /// in the process, when the first one is made: a quarter of a second, more
        /// on a busy machine, that the first tune had to wait for. Made here, while
        /// the program is still starting. A load that comes sooner waits for the
        /// rest of it inside the library.
        ///
        /// The builder is given no settings at all, not even the defaults: the
        /// library keeps the 6581's filter range and capacitors once for the whole
        /// process, and setting them here could undo what the user has chosen for
        /// a tune that is already loading.
        void warmUpEmulation(int sampleRate)
        {
            sidplayfp engine;   // outlives the builder, as in a cache render
            ReSIDfpBuilder builder("warm-up");
            SidTune tune(silentTune().data(), static_cast<uint_least32_t>(silentTune().size()));
            if (!tune.getStatus())
                return;
            tune.selectSong(0);
            engine.config(makeSidConfig(defaultSettings(), sampleRate, &builder));
            engine.load(&tune);
        }
    }

    /// Core Audio can play in slow motion without reporting anything: on Apple
    /// silicon virtual machines it was seen to ask for audio 1.5 times a second in
    /// place of 100, from the start or from the middle of a song, and the clock and
    /// auto-advance crawled along. Reopening the device is the remedy. The live ring
    /// and the cache cursor move only in the callback, so playback goes on at the
    /// very sample where it was.
    void SidFpPlayer::watchDevice()
    {
        using std::chrono::milliseconds;
        const auto now = std::chrono::steady_clock::now();
        const uint64_t frames = framesRequested_.load(std::memory_order_acquire);

        const auto startWindow = [&]
        {
            windowFrames_ = frames;
            windowTime_ = milliseconds(0);
        };

        // Capped, so time this thread did not run, a suspended computer or a
        // stopped debugger, does not count against the device.
        const milliseconds passed = std::min(milliseconds(100),
            std::chrono::duration_cast<milliseconds>(now - watchedAt_));
        if (!playing_.load(std::memory_order_acquire))
        {
            watchedAt_ = now;
            startWindow();
            return;
        }
        if (passed <= milliseconds(0))
            return;

        watchedAt_ = now;
        windowTime_ += passed;
        if (windowTime_ < windowLength_)
            return;

        const uint64_t due = static_cast<uint64_t>(format_.sampleRate) * static_cast<uint64_t>(windowTime_.count()) / 1000;
        const bool slow = (frames - windowFrames_) * DeviceSlowDivisor < due;
        startWindow();
        if (!slow)
        {
            windowLength_ = DeviceWatchWindow;
            return;
        }

        // A device that stays slow is reopened less and less often.
        windowLength_ = std::min(windowLength_ * 2, DeviceWatchWindow * 16);
        if (audio_.restart(playing_))
            deviceRestarts_.fetch_add(1, std::memory_order_acq_rel);
    }

    /// Producer for pcmRing_. A cache started before the first live block
    /// can prepare one initial reserve here. Once full, the engine idles.
    void SidFpPlayer::pcmThreadMain()
    {
        try { warmUpEmulation(format_.sampleRate); }
        catch (...) { /* only a head start: a load reports what is wrong */ }

#ifdef _WIN32
        // Keep the live producer ahead of ordinary workers (including both
        // cache jobs) during CPU contention. This is a relative, non-realtime
        // priority for this thread only. Correctness does not depend on it.
        SetThreadPriority(GetCurrentThread(), THREAD_PRIORITY_ABOVE_NORMAL);
#endif

        std::vector<int16_t> chunk;

        while (pcmThreadRun_.load(std::memory_order_acquire))
        {
            bool rendered = false;
            bool wanted = false;
            bool leadReached = false;
            bool preparing = false;

            // An exception leaving a std::thread's function calls std::terminate,
            // which takes the whole .NET process with it. Every export is guarded;
            // this thread must be too. bad_alloc from the chunk buffers is the
            // realistic case. It ends playback the way a render failure does.
            try
            {
                {
                    std::lock_guard<std::recursive_mutex> guard(mutex_);

                    if (comparing_ && gainPending_)
                        matchPendingGain();

                    // Re-check under the lock: callers clear playing_ before
                    // flushing the ring under this mutex. Never append stale
                    // samples to a ring that was just flushed.
                    const bool cached = heardCache() != nullptr;
                    preparing = cached && pcmRing_.readCount() == 0 && pcmRing_.available() < reserve_.prime;
                    wanted = playing_.load(std::memory_order_acquire)
                        && (!cached || preparing)
                        && !liveExhausted_.load(std::memory_order_acquire)
                        && tune_ && tuneLoaded_;

                    if (wanted && !preparing && voicesTouched_)
                    {
                        const uint64_t underruns = underrunCount_.load(std::memory_order_acquire);
                        const size_t available = pcmRing_.available();
                        // Increase the reserve on a near miss too, while there
                        // is still enough live audio to cover the next block.
                        // The initial prime is deliberately smaller. Only
                        // judge a drop from the normal lead after reaching it.
                        if (available >= reserve_.recovered)
                            voiceLeadFilled_ = true;
                        if (underruns != voiceUnderruns_ || available < reserve_.prime / 2
                            || (voiceLeadFilled_ && available < reserve_.low))
                        {
                            voiceLead_ = std::min(voiceLead_ * 2, pcmRing_.capacity());
                            voiceLeadFilled_ = false;
                        }
                        voiceUnderruns_ = underruns;
                        leadReached = available >= voiceLead_;
                    }
                    if (wanted && !leadReached && pcmRing_.space() >= PcmChunkHeadroom)
                    {
                        preparedForReturn_ = preparing;
                        // Caught here, inside the lock, like the failure branch
                        // below. A handler outside it ran after unwinding had
                        // released the mutex, so a play() that got in between was
                        // silently stopped again.
                        bool ok = false;
                        try
                        {
                            ok = renderLive(chunk, liveError_);
                        }
                        catch (const std::exception& ex)
                        {
                            liveError_.set("Native exception: ", ex.what() != nullptr ? ex.what() : "");
                        }
                        catch (...)
                        {
                            liveError_.set("Unknown native exception.");
                        }

                        if (ok)
                        {
                            pcmRing_.write(chunk.data(), chunk.size());
                            rendered = true;
                        }
                        else
                        {
                            // renderLive or the handler above recorded why. What is
                            // already in the ring was rendered correctly, so the
                            // device plays it out and the callback ends the stream
                            // when it runs dry, as PcmCache::fill does. Stopping here
                            // threw away up to 1.2 s of the tune before the failure.
                            // No live block has been heard during a cold
                            // prefill. Never switch to a failed prefix.
                            if (preparing)
                                pcmRing_.clear();
                            liveExhausted_.store(true, std::memory_order_release);
                        }
                    }
                }

                watchDevice();

                // Release the output device once playback has ended by itself.
                // Without this it stayed in the started state forever, holding the
                // stream open and, on Windows, the raised timer resolution.
                if (endOfStream_.load(std::memory_order_acquire))
                {
                    std::lock_guard<std::recursive_mutex> guard(mutex_);
                    if (endOfStream_.exchange(false, std::memory_order_acq_rel)
                        && !playing_.load(std::memory_order_acquire))
                        stopDevice();
                }
            }
            catch (const std::exception& ex)
            {
                // What is left out here is lock acquisition and the device stop,
                // which can throw std::system_error. Recording it is all there is
                // to do; the thread must not die.
                reportException(ex.what());
            }
            catch (...)
            {
                reportException(nullptr);
            }

            // Back off hard when there is nothing to do. Sitting in the file
            // browser used to cost 500 wakeups a second, each taking the mutex
            // that every P/Invoke entry point also needs, with miniaudio holding
            // the system timer at 1 ms resolution the whole time.
            if (!rendered)
            {
                // Waiting for room: sleep until the device has freed a chunk's
                // headroom, about 20 ms, instead of waking every 2 ms, some 500
                // times a second for 50 renders. The ring holds over a second,
                // so oversleeping a few milliseconds costs nothing.
                int waitMs = 25;
                if (wanted)
                {
                    const size_t space = pcmRing_.space();
                    const size_t missing = space < PcmChunkHeadroom ? PcmChunkHeadroom - space : 0;
                    waitMs = leadReached ? 5 : std::clamp(static_cast<int>(format_.samplesToMs(missing)), 2, 50);
                }
                std::this_thread::sleep_for(std::chrono::milliseconds(waitMs));
            }

            // Rendering back to back re-took the mutex the moment it was released,
            // so a query waited for the whole burst: after every load the clock and
            // the debug line froze while the ring filled, and auto-advance with
            // them, for about 0.15 s on an idle machine and up to a second on a
            // busy one. With the device a good half second ahead, a pause between
            // chunks costs nothing and lets them in.
            else if (pcmRing_.available() >= reserve_.lead || (callersWaiting_.load(std::memory_order_acquire) > 0
                && (preparing || pcmRing_.available() >= reserve_.low)))
                std::this_thread::sleep_for(std::chrono::milliseconds(1));
            else if (callersWaiting_.load(std::memory_order_acquire) > 0)
                std::this_thread::yield();
        }
    }

    bool SidFpPlayer::renderLive(std::vector<int16_t>& output, ErrorText& error)
    {
        renderChunkCount_.fetch_add(1, std::memory_order_acq_rel);

        const int bufferBytes = engine_.getBufSize(RenderCyclesPerChunk);
        lastBufferBytes_.store(bufferBytes, std::memory_order_release);
        if (bufferBytes <= 0)
        {
            error.set("libsidplayfp returned no mixer buffer size.");
            return false;
        }

        // Published from a destructor, so the debug line also shows the step that
        // failed when renderChunk throws rather than returns.
        struct StatsPublisher
        {
            SidFpPlayer& player;
            RenderStats stats;
            ~StatsPublisher()
            {
                player.lastPlayFrames_.store(stats.lastPlayFrames, std::memory_order_release);
                player.lastMixedSamples_.store(stats.lastMixedSamples, std::memory_order_release);
            }
        } publisher{*this, {}};

        using namespace std::chrono;
        const auto started = steady_clock::now();
        const FilterGate gate(settings_);
        const RenderStatus status = renderChunk(engine_, format_.channels, renderBuffer_, output, &publisher.stats);
        const auto elapsed = duration_cast<microseconds>(steady_clock::now() - started).count();
        maxLiveRenderUs_ = std::max(maxLiveRenderUs_, static_cast<uint32_t>(std::min<int64_t>(elapsed, UINT32_MAX)));

        switch (status)
        {
            case RenderStatus::Ok:
                return true;
            case RenderStatus::PlayFailed:
                error.set(engine_.error());
                return false;
            case RenderStatus::MixOverrun:
                error.set("libsidplayfp mixed more samples than the allocated buffer.");
                return false;
            case RenderStatus::Empty:
                error.set("libsidplayfp produced zero PCM samples. Check installed SID emulation and config/load order.");
                return false;
        }

        return false;
    }

    void SidFpPlayer::recreateBuilder()
    {
        if (activeEmulationEngine_ == settings_.emulationEngine && builder_)
            return;

        // Do not destroy the outgoing builder here. libsidplayfp's Player keeps
        // raw sidemu pointers owned by it, and engine_.load(nullptr) does not
        // release them: Player::load returns immediately for a null tune. They
        // are released by the next Player::config, which starts with
        // sidRelease() -> s->builder()->unlock(s) and so dereferences both the
        // emu and the builder. Freeing it now is a use-after-free on the next
        // config. Retire it instead and drop it once a config has installed
        // emus from the new builder.
        if (builder_)
            retiredBuilders_.push_back(std::move(builder_));

        builder_ = createSidBuilder(settings_);
        activeEmulationEngine_ = settings_.emulationEngine;
    }

    // Frees retired builders the engine has actually let go of, rather than
    // assuming a successful config() released them. sidbuilder::usedDevices() is
    // inline in the public header, and sidbuilder::unlock() erases the emu from
    // that list, so a count of zero is exactly "nothing points here any more".
    void SidFpPlayer::releaseUnusedBuilders()
    {
        retiredBuilders_.erase(
            std::remove_if(
                retiredBuilders_.begin(),
                retiredBuilders_.end(),
                [](const std::unique_ptr<sidbuilder>& builder)
                {
                    return builder == nullptr || builder->usedDevices() == 0;
                }),
            retiredBuilders_.end());
    }

    int SidFpPlayer::loadAndConfigure(int loadFailCode)
    {
        const FilterGate gate(settings_);
        recreateBuilder();

        // The cache worker builds its builder through the same functions, so the
        // WAV cache renders with exactly the filter/DAC settings heard live.
        applyReSidBuilderSettings(builder_.get(), settings_);

        switch (loadConfigured(engine_, *builder_, *tune_, effectiveSettings(), format_.sampleRate, mutedVoices_))
        {
            case SetupStatus::Ready:
                break;
            case SetupStatus::ConfigFailed:
                releaseUnusedBuilders();
                return fail(engine_.error(), -14);
            case SetupStatus::LoadFailed:
                // A failed load runs sidRelease() in config's own catch, so retired
                // builders can usually be freed here too; prune rather than leak one
                // per failed attempt.
                releaseUnusedBuilders();
                return fail(engine_.error(), loadFailCode);
        }

        return configureEngineForLoadedTune();
    }

    int SidFpPlayer::configureEngineForLoadedTune()
    {
        releaseUnusedBuilders();

        // New libsidplayfp mixer API: initMixer() must happen after the tune is loaded
        // and after config() has installed the SID emulation instances.
        engine_.initMixer(format_.channels == 2);

        if (engine_.installedSIDs() == 0)
            return fail("libsidplayfp installed zero SID emulation devices. The selected SID emulation backend could not be installed.", -15);

        const int bufferBytes = engine_.getBufSize(RenderCyclesPerChunk);
        lastBufferBytes_.store(bufferBytes, std::memory_order_release);
        if (bufferBytes <= 0)
            return fail("libsidplayfp mixer did not return a usable buffer size after initMixer().", -16);

        return 0;
    }

    void SidFpPlayer::stopDevice()
    {
        playing_.store(false, std::memory_order_release);
        audio_.stop();
        endOfStream_.store(false, std::memory_order_release);
        lastCallbackUs_.store(0, std::memory_order_relaxed);

        // The callback that would zero it on seeing playing_ false normally never
        // comes once the device stops, so a paused or stopped player kept showing
        // the level of its last block. No callback runs after audio_.stop().
        outputPeak_.store(0, std::memory_order_relaxed);
    }

    /// All callers hold mutex_ and the live consumer is stopped. A prepared
    /// prefix may also be discarded while the device is reading PCM.
    void SidFpPlayer::clearQueue()
    {
        pcmRing_.clear();
        preparedForReturn_ = false;
        voiceLeadFilled_ = false;

        // Every caller is about to reset, reload or reconfigure the engine, which
        // also revives a CPU that had halted, so live rendering may resume.
        liveExhausted_.store(false, std::memory_order_release);
    }

    void SidFpPlayer::resetRuntimeState()
    {
        clearQueue();
        callbackCount_.store(0, std::memory_order_release);
        renderChunkCount_.store(0, std::memory_order_release);
        underrunCount_.store(0, std::memory_order_release);
        pcmWaits_.store(0, std::memory_order_relaxed);
        pcmUnderruns_.store(0, std::memory_order_relaxed);
        pcmEnds_.store(0, std::memory_order_relaxed);
        lastPlayFrames_.store(0, std::memory_order_release);
        lastMixedSamples_.store(0, std::memory_order_release);
        lastBufferBytes_.store(0, std::memory_order_release);
    }

    int SidFpPlayer::fail(const char* message, int code)
    {
        lastError_.set(message);
        return code;
    }

    int SidFpPlayer::fail(const std::string& message, int code)
    {
        lastError_.set(message);
        return code;
    }
}
