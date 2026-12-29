#include "engine_setup.h"

#include <algorithm>

#include "residfp_compat.h"
#include <sidplayfp/sidbuilder.h>
#include <sidplayfp/SidTune.h>
#include <sidplayfp/SidTuneInfo.h>
#include <sidplayfp/builders/residfp.h>
#include <sidplayfp/builders/sidlite.h>

#include "bridge_common.h"


namespace sidfp::detail
{
    // Field by field rather than memcmp, so a padding byte or a future field
    // cannot make two different configurations look alike unnoticed. A NaN
    // never compares equal, which only costs a re-render.
    bool sameSettings(const SidFpSettings& a, const SidFpSettings& b)
    {
        return a.emulationEngine == b.emulationEngine
            && a.defaultC64Model == b.defaultC64Model
            && a.forceC64Model == b.forceC64Model
            && a.defaultSidModel == b.defaultSidModel
            && a.forceSidModel == b.forceSidModel
            && a.digiBoost == b.digiBoost
            && a.ciaModel == b.ciaModel
            && a.samplingMethod == b.samplingMethod
            && a.powerOnDelay == b.powerOnDelay
            && a.secondSidAddress == b.secondSidAddress
            && a.thirdSidAddress == b.thirdSidAddress
            && a.filter6581Curve == b.filter6581Curve
            && a.filter6581Range == b.filter6581Range
            && a.filter8580Curve == b.filter8580Curve
            && a.caps6581 == b.caps6581
            && a.combinedWaveformsStrength == b.combinedWaveformsStrength
            && a.dacLeakage == b.dacLeakage
            && a.offset6581 == b.offset6581
            && a.dcbRes == b.dcbRes
            && a.noiseLevel == b.noiseLevel
            && a.strongPulseSaw == b.strongPulseSaw
            && a.filterEnabled == b.filterEnabled
            && a.clearXyBeforeInit == b.clearXyBeforeInit;
    }

    // Every field is listed above. A new one has to be added there as well.
    static_assert(sizeof(SidFpSettings) == 112, "SidFpSettings changed - update sameSettings");

    namespace
    {
        double clampUnit(double value)
        {
            if (value < 0.0) return 0.0;
            if (value > 1.0) return 1.0;
            return value;
        }

        bool isSupportedExtraSidAddress(uint16_t address)
        {
            if (address == 0)
                return true;

            // libsidplayfp accepts extra SID base addresses on 0x20-byte boundaries.
            // Keep the selectable range conservative and aligned with common PSID/RSID usage.
            const bool aligned = (address & 0x001f) == 0;
            if (!aligned)
                return false;

            if (address >= 0xd420 && address <= 0xd7e0)
                return true;

            if (address >= 0xde00 && address <= 0xdfe0)
                return true;

            return false;
        }

        uint16_t normalizeExtraSidAddress(uint16_t address)
        {
            return isSupportedExtraSidAddress(address) ? address : 0;
        }

        SidConfig::c64_model_t toC64Model(int value)
        {
            switch (value)
            {
                case 1: return SidConfig::NTSC;
                case 2: return SidConfig::OLD_NTSC;
                case 3: return SidConfig::DREAN;
                case 4: return SidConfig::PAL_M;
                case 0:
                default: return SidConfig::PAL;
            }
        }

        SidConfig::sid_model_t toSidModel(int value)
        {
            return value == 1 ? SidConfig::MOS8580 : SidConfig::MOS6581;
        }

        SidConfig::cia_model_t toCiaModel(int value)
        {
            switch (value)
            {
                case 1: return SidConfig::MOS8521;
                case 2: return SidConfig::MOS6526W4485;
                case 0:
                default: return SidConfig::MOS6526;
            }
        }

        SidConfig::sid_cw_t toCombinedWaveformStrength(int value)
        {
            switch (value)
            {
                case 1: return SidConfig::WEAK;
                case 2: return SidConfig::STRONG;
                case 0:
                default: return SidConfig::AVERAGE;
            }
        }

        SidConfig::sid_caps_t toCaps6581(int value)
        {
            switch (value)
            {
                case 1: return SidConfig::C2200PF;
                case 2: return SidConfig::C330PF;
                case 0:
                default: return SidConfig::C470PF;
            }
        }

        std::vector<uint8_t> romOrEmpty(const uint8_t* data, int32_t length, size_t expected)
        {
            if (data == nullptr || length < 0 || static_cast<size_t>(length) != expected)
                return {};

            return std::vector<uint8_t>(data, data + length);
        }

        const uint8_t* dataOrNull(const std::vector<uint8_t>& rom)
        {
            return rom.empty() ? nullptr : rom.data();
        }
    }

    SidFpSettings defaultSettings()
    {
        SidFpSettings settings{};
        settings.emulationEngine = 0;
        settings.defaultC64Model = 0;
        settings.forceC64Model = 0;
        settings.defaultSidModel = 0;
        settings.forceSidModel = 0;
        settings.digiBoost = 0;
        settings.ciaModel = 0;
        settings.samplingMethod = 1;
        settings.powerOnDelay = -1;
        settings.secondSidAddress = 0;
        settings.thirdSidAddress = 0;
        settings.filter6581Curve = 0.5;
        settings.filter6581Range = 0.5;
        settings.filter8580Curve = 0.5;
        settings.caps6581 = 0;
        settings.combinedWaveformsStrength = 0;
        // These must match ReSIDfpBuilder's own defaults. Leaving them at the
        // zero-initialised 0.0 would mean "no DAC leakage" and "average digis",
        // which silently changes the sound of every tune.
        settings.dacLeakage = 1.0;
        settings.offset6581 = 1.0;
        settings.dcbRes = 0.0;
        // libresidfp's own default, Noise::defLevel.
        settings.noiseLevel = 5;
        settings.strongPulseSaw = 0;
        settings.filterEnabled = 1;
        settings.clearXyBeforeInit = 0;
        return settings;
    }

    SidFpSettings normalizeSettings(SidFpSettings settings)
    {
        settings.emulationEngine = std::clamp(settings.emulationEngine, 0, 1);
        settings.defaultC64Model = std::clamp(settings.defaultC64Model, 0, 4);
        settings.forceC64Model = settings.forceC64Model != 0 ? 1 : 0;
        settings.defaultSidModel = std::clamp(settings.defaultSidModel, 0, 1);
        settings.forceSidModel = settings.forceSidModel != 0 ? 1 : 0;
        settings.digiBoost = settings.digiBoost != 0 ? 1 : 0;
        settings.ciaModel = std::clamp(settings.ciaModel, 0, 2);
        settings.samplingMethod = std::clamp(settings.samplingMethod, 0, 1);
        if (settings.powerOnDelay >= 0)
            settings.powerOnDelay = std::clamp(settings.powerOnDelay, 0, static_cast<int>(SidConfig::MAX_POWER_ON_DELAY));
        else
            settings.powerOnDelay = -1;
        // The two slots are independent in libsidplayfp: each falls back to the
        // tune's own base separately, so a third-SID override is meaningful even
        // when the second is left on auto.
        settings.secondSidAddress = normalizeExtraSidAddress(settings.secondSidAddress);
        settings.thirdSidAddress = normalizeExtraSidAddress(settings.thirdSidAddress);
        if (settings.thirdSidAddress == settings.secondSidAddress)
            settings.thirdSidAddress = 0;
        settings.filter6581Curve = clampUnit(settings.filter6581Curve);
        settings.filter6581Range = clampUnit(settings.filter6581Range);
        settings.filter8580Curve = clampUnit(settings.filter8580Curve);
        settings.caps6581 = std::clamp(settings.caps6581, 0, 2);
        settings.combinedWaveformsStrength = std::clamp(settings.combinedWaveformsStrength, 0, 2);
        settings.dacLeakage = clampUnit(settings.dacLeakage);
        settings.offset6581 = clampUnit(settings.offset6581);
        settings.dcbRes = clampUnit(settings.dcbRes);
        settings.noiseLevel = std::clamp(settings.noiseLevel, 0, 8);
        settings.strongPulseSaw = settings.strongPulseSaw != 0 ? 1 : 0;
        settings.filterEnabled = settings.filterEnabled != 0 ? 1 : 0;
        settings.clearXyBeforeInit = settings.clearXyBeforeInit != 0 ? 1 : 0;
        return settings;
    }

    std::unique_ptr<sidbuilder> createSidBuilder(const SidFpSettings& settings)
    {
        std::unique_ptr<sidbuilder> builder;
        if (settings.emulationEngine == 1)
            builder = std::make_unique<SIDLiteBuilder>("SIDLite/cRSID");
        else
            builder = std::make_unique<ReSIDfpBuilder>("ReSIDfp/libresidfp");

        applyReSidBuilderSettings(builder.get(), settings);
        return builder;
    }

    void applyReSidBuilderSettings(sidbuilder* builder, const SidFpSettings& settings)
    {
        auto* resid = dynamic_cast<ReSIDfpBuilder*>(builder);
        if (resid == nullptr)
            return;

        resid->filter6581Curve(settings.filter6581Curve);
        resid->filter6581Range(settings.filter6581Range);
        resid->filter8580Curve(settings.filter8580Curve);
        resid->set6581caps(toCaps6581(settings.caps6581));
        resid->setNoiseLevel(settings.noiseLevel);
        resid->enableStrongPS(settings.strongPulseSaw != 0);
        resid->combinedWaveformsStrength(toCombinedWaveformStrength(settings.combinedWaveformsStrength));
        resid->dacLeakage(settings.dacLeakage);
        resid->offset6581(settings.offset6581);
        resid->dcbRes(settings.dcbRes);
    }

    void applyAfterSidReset(sidbuilder* builder, const SidFpSettings& settings)
    {
        if (auto* resid = dynamic_cast<ReSIDfpBuilder*>(builder))
            resid->enableStrongPS(settings.strongPulseSaw != 0);
    }

    void applyMutedVoices(sidplayfp& engine, uint64_t mask)
    {
        // The header says true turns a voice on; the library mutes with true.
        const auto count = std::min(engine.installedSIDs(), MaxSidChips);
        for (unsigned int chip = 0; chip < count; chip++)
            for (unsigned int voice = 0; voice < 4; voice++)
                engine.mute(chip, voice, ((mask >> (chip * 4 + voice)) & 1u) != 0);
    }

    SetupStatus loadConfigured(sidplayfp& engine, sidbuilder& builder, SidTune& tune,
                               const SidFpSettings& settings, int sampleRate, uint64_t mutedVoices,
                               unsigned int sourceChips, bool* releasedSolo)
    {
        // Configured with no tune loaded, then loaded: Player::config powers a loaded
        // tune up before it stores the configuration it was given, so an explicit
        // power-on delay would take effect one load late.
        engine.load(nullptr);
        engine.zeroXyHack(settings.clearXyBeforeInit != 0);
        auto config = makeSidConfig(settings, sampleRate, &builder);
        // A declared SID takes priority over an override. Do not install
        // two devices at the same address when the file supplies SID two
        // and the user selected that address for SID three. Keep the saved
        // preference for the next tune. Both live and PCM use this path.
        if (const auto* info = tune.getInfo(); info && info->sidChipBase(1) == config.thirdSidAddress)
            config.thirdSidAddress = 0;
        if (!engine.config(config))
            return SetupStatus::ConfigFailed;
        if (!engine.load(&tune))
            return SetupStatus::LoadFailed;

        applyAfterSidReset(&builder, settings);
        // B can install fewer SIDs than A. As in VoiceSet.WithChips, release
        // a solo that vanished with its chip. Preserve a deliberate mute-all.
        const auto installed = engine.installedSIDs();
        bool lostSolo = false;
        if (sourceChips > installed && sourceChips <= MaxSidChips)
        {
            const auto heard = ~mutedVoices & ((uint64_t{1} << (sourceChips * 4)) - 1);
            lostSolo = heard != 0 && (heard & (heard - 1)) == 0 && (heard >> (installed * 4)) != 0;
        }
        if (releasedSolo)
            *releasedSolo = lostSolo;
        applyMutedVoices(engine, lostSolo ? 0 : mutedVoices);
        for (unsigned int chip = 0; chip < engine.installedSIDs(); chip++)
            engine.filter(chip, settings.filterEnabled != 0);
        return SetupStatus::Ready;
    }

    SidConfig makeSidConfig(const SidFpSettings& settings, int sampleRate, sidbuilder* builder)
    {
        // Start with libsidplayfp's defaults, then override only what the user
        // explicitly set.
        SidConfig config;
        config.frequency = static_cast<uint_least32_t>(sampleRate);
        config.samplingMethod = settings.samplingMethod == 0
            ? SidConfig::INTERPOLATE
            : SidConfig::RESAMPLE_INTERPOLATE;
        config.defaultC64Model = toC64Model(settings.defaultC64Model);
        config.forceC64Model = settings.forceC64Model != 0;
        config.defaultSidModel = toSidModel(settings.defaultSidModel);
        config.forceSidModel = settings.forceSidModel != 0;
        config.digiBoost = settings.digiBoost != 0;
        config.ciaModel = toCiaModel(settings.ciaModel);
        config.powerOnDelay = settings.powerOnDelay < 0
            ? SidConfig::DEFAULT_POWER_ON_DELAY
            : static_cast<uint_least16_t>(settings.powerOnDelay);

        // 0 means "use whatever the tune declares". That is exactly how libsidplayfp
        // reads these fields: Player::config takes tuneInfo->sidChipBase(n) when it
        // is non-zero and only falls back to the config value otherwise, then pushes
        // the address only when it is non-zero. So a tune that declares its own bases
        // always wins, and leaving the default 0 is the documented "no extra SID"
        // value rather than an invalid one. The addresses this bridge can produce
        // are a subset of what c64::addExtraSid accepts ($d400-$d7ff, $de00-$dfff).
        if (settings.secondSidAddress != 0)
            config.secondSidAddress = settings.secondSidAddress;
        if (settings.thirdSidAddress != 0)
            config.thirdSidAddress = settings.thirdSidAddress;

        config.sidEmulation = builder;
        return config;
    }

    RomImages RomImages::fromCaller(
        const uint8_t* kernal, int32_t kernalLength,
        const uint8_t* basic, int32_t basicLength,
        const uint8_t* chargen, int32_t chargenLength)
    {
        return RomImages
        {
            romOrEmpty(kernal, kernalLength, KernalRomBytes),
            romOrEmpty(basic, basicLength, BasicRomBytes),
            romOrEmpty(chargen, chargenLength, ChargenRomBytes)
        };
    }

    void RomImages::applyTo(sidplayfp& engine) const
    {
        engine.setRoms(dataOrNull(kernal), dataOrNull(basic), dataOrNull(chargen));
    }

    RenderStatus renderChunk(
        sidplayfp& engine,
        int channels,
        std::vector<int16_t>& scratch,
        std::vector<int16_t>& output,
        RenderStats* stats)
    {
        output.clear();
        if (stats != nullptr)
            *stats = RenderStats{};

        for (unsigned int cyclesDone = 0; cyclesDone < RenderCyclesPerChunk; cyclesDone += PlayCyclesPerStep)
        {
            const int producedFrames = engine.play(PlayCyclesPerStep);
            if (stats != nullptr)
                stats->lastPlayFrames = producedFrames;

            if (producedFrames < 0)
                return RenderStatus::PlayFailed;

            if (producedFrames == 0)
                break;

            // Grow only when needed, and do not re-zero: mix() writes what it
            // reports and nothing reads beyond mixedSamples. This used to
            // allocate and zero-fill once per inner iteration.
            const size_t capacity = static_cast<size_t>(producedFrames) * static_cast<size_t>(channels) + 64u;
            if (scratch.size() < capacity)
                scratch.resize(capacity);

            const unsigned int mixedSamples = engine.mix(scratch.data(), static_cast<unsigned int>(producedFrames));
            if (stats != nullptr)
                stats->lastMixedSamples = static_cast<int>(mixedSamples);

            if (mixedSamples > scratch.size())
                return RenderStatus::MixOverrun;

            if (mixedSamples > 0)
                output.insert(output.end(), scratch.begin(), scratch.begin() + mixedSamples);
        }

        return output.empty() ? RenderStatus::Empty : RenderStatus::Ok;
    }
}
