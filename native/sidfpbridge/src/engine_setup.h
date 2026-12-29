#pragma once

// Everything that configures or drives a sidplayfp engine without owning one.
// The live player and the PCM cache worker each run their own engine; both go
// through these functions so the two cannot drift apart and render the WAV cache
// with different settings from what live playback sounds like.

#include <cstdint>
#include <memory>
#include <string>
#include <vector>

#include <sidplayfp/SidConfig.h>

#include "sidfp_bridge.h"

class sidbuilder;
class sidplayfp;
class SidTune;

namespace sidfp::detail
{
    SidFpSettings defaultSettings();

    /// Clamps every field into the range libsidplayfp accepts.
    SidFpSettings normalizeSettings(SidFpSettings settings);
    bool sameSettings(const SidFpSettings& a, const SidFpSettings& b);

    /// A fresh SIDLite or ReSIDfp builder for settings.emulationEngine, with the
    /// ReSIDfp filter and DAC tunables applied when it is ReSIDfp.
    std::unique_ptr<sidbuilder> createSidBuilder(const SidFpSettings& settings);

    /// Re-applies the ReSIDfp tunables to an existing builder. No-op for SIDLite.
    void applyReSidBuilderSettings(sidbuilder* builder, const SidFpSettings& settings);

    /// Sets again what a SID reset clears: libresidfp forgets the strong pulse+saw
    /// flag in WaveformGenerator::reset, and every load and reset of a tune resets
    /// the chips after the builder has configured them. Call after each.
    void applyAfterSidReset(sidbuilder* builder, const SidFpSettings& settings);

    constexpr unsigned int MaxSidChips = 15; // PSID v5, four bits per chip

    /// Mutes the voices of <paramref name="mask"/>, see sidfp_set_muted_voices64,
    /// and turns the others on.
    void applyMutedVoices(sidplayfp& engine, uint64_t mask);

    enum class SetupStatus { Ready, ConfigFailed, LoadFailed };

    /// Configures the engine and loads the tune into it, with everything that has to
    /// be set again on the chips a load installs. Live playback and the cache worker
    /// both go through here, so a cache holds what is heard live. engine.error() says
    /// why it failed.
    SetupStatus loadConfigured(sidplayfp& engine, sidbuilder& builder, SidTune& tune,
                               const SidFpSettings& settings, int sampleRate, uint64_t mutedVoices,
                               unsigned int sourceChips = 0, bool* releasedSolo = nullptr);

    /// The SidConfig loadConfigured uses.
    SidConfig makeSidConfig(const SidFpSettings& settings, int sampleRate, sidbuilder* builder);

    /// The three C64 ROM images, each either exactly the size libsidplayfp copies
    /// or empty.
    ///
    /// libsidplayfp's romBank<N>::set does memcpy(rom, src, N) with N of 0x2000,
    /// 0x2000 and 0x1000 and never sees a length, so a shorter buffer would be a
    /// heap over-read. Validating once here means every engine that receives these
    /// gets the same, safe answer.
    struct RomImages
    {
        std::vector<uint8_t> kernal;
        std::vector<uint8_t> basic;
        std::vector<uint8_t> chargen;

        static RomImages fromCaller(
            const uint8_t* kernal, int32_t kernalLength,
            const uint8_t* basic, int32_t basicLength,
            const uint8_t* chargen, int32_t chargenLength);

        void applyTo(sidplayfp& engine) const;
    };

    enum class RenderStatus
    {
        Ok,
        PlayFailed,     // engine.play() returned a negative frame count; engine.error() says why
        MixOverrun,     // mix() reported more samples than the scratch buffer holds
        Empty           // a whole chunk produced no samples
    };

    /// What the live renderer shows on the debug line. Not filled for the cache.
    struct RenderStats
    {
        int lastPlayFrames = 0;
        int lastMixedSamples = 0;
    };

    /// Renders one chunk of RenderCyclesPerChunk cycles into output, replacing its
    /// contents but reusing its capacity. scratch is the mix buffer; it only ever
    /// grows, and is not re-zeroed, because mix() writes what it reports and
    /// nothing reads beyond that. stats, when given, is updated after every step.
    RenderStatus renderChunk(
        sidplayfp& engine,
        int channels,
        std::vector<int16_t>& scratch,
        std::vector<int16_t>& output,
        RenderStats* stats);
}
