#include "sidfp_bridge.h"

#include <algorithm>
#include <atomic>
#include <cassert>
#include <cstddef>
#include <cstring>
#include <memory>
#include <stdexcept>
#include <mutex>
#include <string>
#include <vector>
#include <thread>
#include <fstream>
#include <filesystem>

#include <sidplayfp/sidplayfp.h>
#include <sidplayfp/SidConfig.h>
#include <sidplayfp/SidInfo.h>
#include <sidplayfp/SidTune.h>
#include <sidplayfp/SidTuneInfo.h>
#include <sidplayfp/sidbuilder.h>
#include <sidplayfp/builders/residfp.h>
#include <sidplayfp/builders/sidlite.h>

// <sidplayfp/sidplayfp.h> pulls in <sidplayfp/sidversion.h>, which cannot be
// included directly. dacLeakage/offset6581/dcbRes were added to ReSIDfpBuilder
// in libsidplayfp 3.1, so keep building against 3.0 by compiling those calls out.
#if !defined(LIBSIDPLAYFP_VERSION_MAJ)
#  error "LIBSIDPLAYFP_VERSION_MAJ missing - <sidplayfp/sidplayfp.h> must be included first"
#endif
#if (LIBSIDPLAYFP_VERSION_MAJ > 3) || (LIBSIDPLAYFP_VERSION_MAJ == 3 && LIBSIDPLAYFP_VERSION_MIN >= 1)
#  define SIDFP_HAVE_RESIDFP31_TUNABLES 1
#else
#  define SIDFP_HAVE_RESIDFP31_TUNABLES 0
#endif

// The managed NativeSidSettings mirrors this layout field for field.
static_assert(sizeof(SidFpSettings) == 96, "SidFpSettings ABI changed - update NativeSidSettings.cs and SIDFP_ABI_VERSION");
static_assert(offsetof(SidFpSettings, dacLeakage) == 72, "SidFpSettings tail moved - update NativeSidSettings.cs");
static_assert(sizeof(SidFpTuneInfo) == 1684, "SidFpTuneInfo ABI changed - update NativeTuneInfo.cs and SIDFP_ABI_VERSION");
static_assert(sizeof(SidFpDebugInfo) == 304, "SidFpDebugInfo ABI changed - update NativeDebugInfo.cs and SIDFP_ABI_VERSION");
static_assert(sizeof(SidFpCacheInfo) == 824, "SidFpCacheInfo ABI changed - update NativeCacheInfo.cs and SIDFP_ABI_VERSION");

#define MINIAUDIO_IMPLEMENTATION
#include "miniaudio.h"

namespace
{
    // libsidplayfp's own frontend drives the new play(cycles) API in small chunks.
    // 2000 C64 cycles gives frequent mixer updates and avoids huge internal bursts.
    constexpr unsigned int PlayCyclesPerStep = 2000;
    constexpr unsigned int RenderCyclesPerChunk = 20000;

    // One hour of stereo 48 kHz int16 is about 660 MB of cache. Beyond that a
    // prerender is not a sensible thing to ask for.
    constexpr uint32_t MaxCacheRenderMs = 3600000;

    // About 1.3 s of stereo 48 kHz audio. Large enough to ride out scheduler jitter
    // on the render thread, small enough that a settings change is heard promptly.
    constexpr size_t PcmRingCapacity = 1u << 17;

    // Buffer filled before the device is started: roughly 250 ms at 48 kHz stereo.
    constexpr size_t PcmPrimeSamples = 24000;

    // Free space the render thread requires before rendering another chunk. One
    // chunk of RenderCyclesPerChunk is on the order of 2000 samples; this leaves
    // generous room so a write is never truncated.
    constexpr size_t PcmChunkHeadroom = 16384;

    // What libsidplayfp's romBank<N>::set copies out of each ROM pointer.
    constexpr size_t KernalRomBytes = 0x2000;
    constexpr size_t BasicRomBytes = 0x2000;
    constexpr size_t ChargenRomBytes = 0x1000;

    // A SID tune is at most 65662 bytes by libsidplayfp's own ceiling. This is the
    // point at which the bridge refuses to copy the caller's buffer at all, so a
    // mis-named 500 MB file cannot be duplicated into the process first.
    constexpr int32_t MaxSidDataLength = 1 << 20;

    /// Single-producer single-consumer ring of int16 samples.
    ///
    /// The device callback is the consumer and touches nothing but two atomics and a
    /// memcpy: no lock, no allocation, no emulation. Rendering used to happen inside
    /// the callback under a mutex that the UI also polled, so a UI frame could stall
    /// the audio device and a device callback could stall the UI.
    class PcmRing
    {
    public:
        explicit PcmRing(size_t capacity)
            : buffer_(capacity), mask_(capacity - 1)
        {
            // Power of two, so the wrap is a mask rather than a modulo.
            assert((capacity & (capacity - 1)) == 0 && capacity >= 2);
        }

        size_t capacity() const { return buffer_.size(); }

        /// Safe to call from a third thread, not just the producer or consumer:
        /// the reader position is loaded FIRST, so a concurrently advancing
        /// consumer can only make the result an underestimate. Loading the writer
        /// first lets readPos overtake the stale writePos and the unsigned
        /// subtraction wraps to near SIZE_MAX.
        size_t available() const
        {
            const size_t read = readPos_.load(std::memory_order_acquire);
            const size_t write = writePos_.load(std::memory_order_acquire);
            return write - read;
        }

        size_t space() const { return capacity() - available(); }

        /// Producer side.
        size_t write(const int16_t* source, size_t count)
        {
            const size_t writePos = writePos_.load(std::memory_order_relaxed);
            const size_t free = capacity() - (writePos - readPos_.load(std::memory_order_acquire));
            count = std::min(count, free);

            for (size_t i = 0; i < count; )
            {
                const size_t offset = (writePos + i) & mask_;
                const size_t run = std::min(count - i, capacity() - offset);
                std::memcpy(buffer_.data() + offset, source + i, run * sizeof(int16_t));
                i += run;
            }

            writePos_.store(writePos + count, std::memory_order_release);
            return count;
        }

        /// Consumer side. Called from the realtime device callback.
        size_t read(int16_t* destination, size_t count)
        {
            const size_t readPos = readPos_.load(std::memory_order_relaxed);
            const size_t ready = writePos_.load(std::memory_order_acquire) - readPos;
            count = std::min(count, ready);

            for (size_t i = 0; i < count; )
            {
                const size_t offset = (readPos + i) & mask_;
                const size_t run = std::min(count - i, capacity() - offset);
                std::memcpy(destination + i, buffer_.data() + offset, run * sizeof(int16_t));
                i += run;
            }

            readPos_.store(readPos + count, std::memory_order_release);
            return count;
        }

        /// Only safe while the consumer is known to be stopped, which every caller
        /// guarantees by calling ma_device_stop first.
        void clear()
        {
            readPos_.store(0, std::memory_order_relaxed);
            writePos_.store(0, std::memory_order_release);
        }

    private:
        std::vector<int16_t> buffer_;
        size_t mask_;
        std::atomic<size_t> writePos_{0};
        std::atomic<size_t> readPos_{0};
    };

    static SidFpSettings defaultSettings()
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
        settings.enableOld6581Caps = 0;
        settings.combinedWaveformsStrength = 0;
        // These must match ReSIDfpBuilder's own defaults. Leaving them at the
        // zero-initialised 0.0 would mean "no DAC leakage" and "average digis",
        // which silently changes the sound of every tune.
        settings.dacLeakage = 1.0;
        settings.offset6581 = 1.0;
        settings.dcbRes = 0.0;
        return settings;
    }

    static double clampUnit(double value)
    {
        if (value < 0.0) return 0.0;
        if (value > 1.0) return 1.0;
        return value;
    }

    static bool isSupportedExtraSidAddress(uint16_t address)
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

    static uint16_t normalizeExtraSidAddress(uint16_t address)
    {
        return isSupportedExtraSidAddress(address) ? address : 0;
    }

    static SidFpSettings normalizeSettings(SidFpSettings settings)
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
        settings.filter6581Curve = clampUnit(settings.filter6581Curve);
        settings.filter6581Range = clampUnit(settings.filter6581Range);
        settings.filter8580Curve = clampUnit(settings.filter8580Curve);
        settings.enableOld6581Caps = settings.enableOld6581Caps != 0 ? 1 : 0;
        settings.combinedWaveformsStrength = std::clamp(settings.combinedWaveformsStrength, 0, 2);
        settings.dacLeakage = clampUnit(settings.dacLeakage);
        settings.offset6581 = clampUnit(settings.offset6581);
        settings.dcbRes = clampUnit(settings.dcbRes);
        return settings;
    }

    static SidConfig::c64_model_t toC64Model(int value)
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

    static SidConfig::sid_model_t toSidModel(int value)
    {
        return value == 1 ? SidConfig::MOS8580 : SidConfig::MOS6581;
    }

    static SidConfig::cia_model_t toCiaModel(int value)
    {
        switch (value)
        {
            case 1: return SidConfig::MOS8521;
            case 2: return SidConfig::MOS6526W4485;
            case 0:
            default: return SidConfig::MOS6526;
        }
    }

    static SidConfig::sid_cw_t toCombinedWaveformStrength(int value)
    {
        switch (value)
        {
            case 1: return SidConfig::WEAK;
            case 2: return SidConfig::STRONG;
            case 0:
            default: return SidConfig::AVERAGE;
        }
    }

    template <size_t N>
    void copyText(char (&destination)[N], const char* source)
    {
        std::memset(destination, 0, N);
        if (source == nullptr)
            return;

        std::strncpy(destination, source, N - 1);
    }

    template <size_t N>
    void copyText(char (&destination)[N], const std::string& source)
    {
        copyText(destination, source.c_str());
    }

    std::vector<uint8_t> copyBytes(const uint8_t* data, int32_t length)
    {
        if (data == nullptr || length <= 0)
            return {};

        return std::vector<uint8_t>(data, data + length);
    }


    std::unique_ptr<sidbuilder> createSidBuilder(const SidFpSettings& settings)
    {
        if (settings.emulationEngine == 1)
            return std::make_unique<SIDLiteBuilder>("SIDLite/cRSID");

        return std::make_unique<ReSIDfpBuilder>("ReSIDfp/libresidfp");
    }

    void applyReSidBuilderSettings(sidbuilder* builder, const SidFpSettings& settings)
    {
        auto* resid = dynamic_cast<ReSIDfpBuilder*>(builder);
        if (resid == nullptr)
            return;

        resid->filter6581Curve(settings.filter6581Curve);
        resid->filter6581Range(settings.filter6581Range);
        resid->filter8580Curve(settings.filter8580Curve);
        resid->enableOld6581caps(settings.enableOld6581Caps != 0);
        resid->combinedWaveformsStrength(toCombinedWaveformStrength(settings.combinedWaveformsStrength));
#if SIDFP_HAVE_RESIDFP31_TUNABLES
        resid->dacLeakage(settings.dacLeakage);
        resid->offset6581(settings.offset6581);
        resid->dcbRes(settings.dcbRes);
#endif
    }

    // 0 means "use whatever the tune declares". That is exactly how libsidplayfp
    // reads these fields: Player::config takes tuneInfo->sidChipBase(n) when it is
    // non-zero and only falls back to the config value otherwise, then pushes the
    // address only when it is non-zero. So a tune that declares its own bases always
    // wins, and writing 0 is the documented "no extra SID" value rather than an
    // invalid one. The addresses this bridge can produce are a subset of what
    // c64::addExtraSid accepts ($d400-$d7ff and $de00-$dfff).
    void applyExtraSidAddresses(SidConfig& config, const SidFpSettings& settings)
    {
        if (settings.secondSidAddress != 0)
            config.secondSidAddress = settings.secondSidAddress;
        if (settings.thirdSidAddress != 0)
            config.thirdSidAddress = settings.thirdSidAddress;
    }

    int configureEngineInstance(
        sidplayfp& engine,
        sidbuilder* builder,
        const SidFpSettings& settings,
        int sampleRate,
        bool stereo,
        std::string& error)
    {
        SidConfig config;
        config.frequency = static_cast<uint_least32_t>(sampleRate > 0 ? sampleRate : 48000);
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
        applyExtraSidAddresses(config, settings);
        config.sidEmulation = builder;

        if (!engine.config(config))
        {
            error = engine.error();
            return -1;
        }

        engine.initMixer(stereo);
        if (engine.installedSIDs() == 0)
        {
            error = "libsidplayfp installed zero SID emulation devices.";
            return -2;
        }

        return 0;
    }

    void writeLE16(std::ofstream& stream, uint16_t value)
    {
        char bytes[2]
        {
            static_cast<char>(value & 0xff),
            static_cast<char>((value >> 8) & 0xff)
        };
        stream.write(bytes, sizeof(bytes));
    }

    void writeLE32(std::ofstream& stream, uint32_t value)
    {
        char bytes[4]
        {
            static_cast<char>(value & 0xff),
            static_cast<char>((value >> 8) & 0xff),
            static_cast<char>((value >> 16) & 0xff),
            static_cast<char>((value >> 24) & 0xff)
        };
        stream.write(bytes, sizeof(bytes));
    }

    bool writeWavFile(
        const std::string& path,
        const std::vector<int16_t>& samples,
        int sampleRate,
        int channels,
        std::string& error,
        const std::atomic<bool>* cancel = nullptr)
    {
        if (path.empty())
            return true;

        const uint64_t dataBytes64 = static_cast<uint64_t>(samples.size()) * sizeof(int16_t);
        if (dataBytes64 > 0xffffffffull - 44ull)
        {
            error = "WAV export would exceed classic RIFF/WAV 4 GB size limit.";
            return false;
        }

        // The managed side marshals this as UTF-8, but a narrow std::ofstream goes
        // through fopen, which reads the bytes in the process ANSI code page. On a
        // profile such as C:\Users\Mueller (with an umlaut) the open simply failed.
        // A filesystem::path carries the wide form on Windows, and is a no-op
        // everywhere else.
        std::ofstream stream(std::filesystem::u8path(path), std::ios::binary | std::ios::trunc);
        if (!stream)
        {
            error = "Could not create WAV cache file: " + path;
            return false;
        }

        const uint32_t dataBytes = static_cast<uint32_t>(dataBytes64);
        const uint32_t riffSize = 36u + dataBytes;
        const uint16_t audioFormatPcm = 1;
        const uint16_t bitsPerSample = 16;
        const uint16_t blockAlign = static_cast<uint16_t>(channels * sizeof(int16_t));
        const uint32_t byteRate = static_cast<uint32_t>(sampleRate * blockAlign);

        stream.write("RIFF", 4);
        writeLE32(stream, riffSize);
        stream.write("WAVE", 4);
        stream.write("fmt ", 4);
        writeLE32(stream, 16);
        writeLE16(stream, audioFormatPcm);
        writeLE16(stream, static_cast<uint16_t>(channels));
        writeLE32(stream, static_cast<uint32_t>(sampleRate));
        writeLE32(stream, byteRate);
        writeLE16(stream, blockAlign);
        writeLE16(stream, bitsPerSample);
        stream.write("data", 4);
        writeLE32(stream, dataBytes);
        // Write in chunks and honour cancellation between them. A single blocking
        // write of up to 691 MB made every caller of cancelCacheThread() -- the X
        // key, loading a tune, changing subtune or settings, and shutdown -- block
        // for its whole duration.
        constexpr std::streamsize WavChunkBytes = 4 << 20;
        bool cancelled = false;
        for (std::streamsize offset = 0; offset < static_cast<std::streamsize>(dataBytes); )
        {
            if (cancel != nullptr && cancel->load(std::memory_order_acquire))
            {
                cancelled = true;
                break;
            }

            const std::streamsize run = std::min(WavChunkBytes, static_cast<std::streamsize>(dataBytes) - offset);
            stream.write(reinterpret_cast<const char*>(samples.data()) + offset, run);
            if (!stream)
                break;

            offset += run;
        }

        if (cancelled)
        {
            // Close before removing: on Windows the delete fails while the handle
            // is open, which would leave a truncated file whose header claims the
            // full length.
            stream.close();
            std::error_code ignored;
            std::filesystem::remove(std::filesystem::u8path(path), ignored);
            error = "WAV export cancelled.";
            return false;
        }

        // flush() forces the final buffer out; without it a full disk surfaced only
        // when the stream was destroyed, long after this reported success.
        stream.flush();
        if (!stream)
        {
            error = "Failed while writing WAV cache file: " + path;
            return false;
        }

        return true;
    }

    const char* clockToString(SidTuneInfo::clock_t clock)
    {
        switch (clock)
        {
            case SidTuneInfo::CLOCK_PAL: return "PAL";
            case SidTuneInfo::CLOCK_NTSC: return "NTSC";
            case SidTuneInfo::CLOCK_ANY: return "ANY";
            case SidTuneInfo::CLOCK_UNKNOWN:
            default: return "UNKNOWN";
        }
    }

    const char* compatibilityToString(SidTuneInfo::compatibility_t compatibility)
    {
        switch (compatibility)
        {
            case SidTuneInfo::COMPATIBILITY_C64: return "C64";
            case SidTuneInfo::COMPATIBILITY_PSID: return "PSID";
            case SidTuneInfo::COMPATIBILITY_R64: return "Real C64";
            case SidTuneInfo::COMPATIBILITY_BASIC: return "BASIC";
            default: return "UNKNOWN";
        }
    }

    const char* modelToString(SidTuneInfo::model_t model)
    {
        switch (model)
        {
            case SidTuneInfo::SIDMODEL_6581: return "6581";
            case SidTuneInfo::SIDMODEL_8580: return "8580";
            case SidTuneInfo::SIDMODEL_ANY: return "ANY";
            case SidTuneInfo::SIDMODEL_UNKNOWN:
            default: return "UNKNOWN";
        }
    }

    class SidFpPlayer
    {
    public:
        SidFpPlayer(
            int sampleRate,
            bool stereo,
            const uint8_t* kernalRom,
            int kernalLength,
            const uint8_t* basicRom,
            int basicLength,
            const uint8_t* chargenRom,
            int chargenLength)
            : sampleRate_(sampleRate > 0 ? sampleRate : 48000),
              channels_(stereo ? 2 : 1),
              stereo_(stereo),
              kernalRom_(copyBytes(kernalRom, kernalLength)),
              basicRom_(copyBytes(basicRom, basicLength)),
              chargenRom_(copyBytes(chargenRom, chargenLength))
        {
            recreateBuilder();
            setRoms();
            initAudioDevice();

            // ma_device_init spawns a worker thread that holds &device_ until
            // ma_device_uninit. If anything after it throws, the constructor never
            // completes, so the destructor never runs, and sidfp_create's catch
            // returns null while operator delete reclaims storage that thread is
            // still reading. Uninit before letting the exception out.
            try
            {
                pcmThreadRun_.store(true, std::memory_order_release);
                pcmThread_ = std::thread(&SidFpPlayer::pcmThreadMain, this);
            }
            catch (...)
            {
                pcmThreadRun_.store(false, std::memory_order_release);
                ma_device_uninit(&device_);
                deviceInitialized_ = false;
                throw;
            }
        }

        ~SidFpPlayer()
        {
            cancelCacheThread();
            stopDevice();

            // Stop the producer before anything it touches goes away.
            pcmThreadRun_.store(false, std::memory_order_release);
            if (pcmThread_.joinable())
                pcmThread_.join();

            if (deviceInitialized_)
            {
                ma_device_uninit(&device_);
                deviceInitialized_ = false;
            }
        }

        int loadMemory(const uint8_t* sidData, int32_t sidDataLength, int32_t subtune)
        {
            cancelCacheThread();
            clearCacheState();
            stopDevice();
            std::lock_guard<std::recursive_mutex> guard(mutex_);

            if (sidData == nullptr || sidDataLength <= 0)
                return fail("No SID data was supplied.", -10);

            // Refuse before copying. libsidplayfp caps a tune at 65662 bytes, so a
            // mis-named large file was duplicated into the process only to be
            // rejected, and the copy was never released.
            if (sidDataLength > MaxSidDataLength)
                return fail("File is far too large to be a SID tune.", -17);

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

            currentSidData_.assign(sidData, sidData + sidDataLength);

            // Frees the copy on any failure below. clear() would keep the capacity,
            // so the rejected file stayed resident for the life of the handle.
            struct DataGuard
            {
                std::vector<uint8_t>* data;
                bool keep = false;
                ~DataGuard() { if (!keep) std::vector<uint8_t>().swap(*data); }
            } dataGuard{&currentSidData_};

            tune_ = std::make_unique<SidTune>(currentSidData_.data(), static_cast<uint_least32_t>(currentSidData_.size()));
            if (!tune_->getStatus())
                return fail(tune_->statusString(), -11);

            const SidTuneInfo* info = tune_->getInfo();
            if (info == nullptr)
                return fail("SidTune returned no metadata.", -12);

            // Reject rather than let selectSong clamp, so a bad index fails the load
            // instead of quietly playing a different song. See setSubtune.
            const unsigned int requested = subtune <= 0
                ? info->startSong()
                : static_cast<unsigned int>(subtune);
            if (requested == 0 || requested > info->songs())
                return fail("Invalid subtune selection.", -16);

            currentSubtune_ = tune_->selectSong(requested);

            if (!engine_.load(tune_.get()))
                return fail(engine_.error(), -13);

            int cfgResult = configureEngineForLoadedTune();
            if (cfgResult < 0)
            {
                tuneLoaded_ = false;
                return cfgResult;
            }

            tuneLoaded_ = true;
            dataGuard.keep = true;
            clearLastError();
            return 0;
        }

        int getTuneInfo(SidFpTuneInfo* target)
        {
            std::lock_guard<std::recursive_mutex> guard(mutex_);

            if (target == nullptr)
                return fail("SidFpTuneInfo target was null.", -20);

            std::memset(target, 0, sizeof(SidFpTuneInfo));

            if (!tune_ || !tuneLoaded_)
                return 0;

            const SidTuneInfo* info = tune_->getInfo();
            if (info == nullptr)
                return fail("SidTune returned no active tune info.", -21);

            target->valid = 1;

            copyText(target->title, info->numberOfInfoStrings() > 0 ? info->infoString(0) : "");
            copyText(target->author, info->numberOfInfoStrings() > 1 ? info->infoString(1) : "");
            copyText(target->released, info->numberOfInfoStrings() > 2 ? info->infoString(2) : "");
            copyText(target->format, info->formatString());
            copyText(target->clock, clockToString(info->clockSpeed()));
            copyText(target->compatibility, compatibilityToString(info->compatibility()));
            copyText(target->sidModel1, modelToString(info->sidModel(0)));
            copyText(target->sidModel2, modelToString(info->sidModel(1)));
            copyText(target->sidModel3, modelToString(info->sidModel(2)));

            const char* md5 = tune_->createMD5New();
            copyText(target->md5, md5 != nullptr ? md5 : "");

            const SidInfo& playerInfo = engine_.info();

            // SidInfo carries what Player::sidCreate actually installed after
            // applying the default and force settings, which is what is being
            // heard. A large share of HVSC declares UNKNOWN or ANY instead.
            const unsigned int installed = playerInfo.numberOfSIDs();
            target->installedSids = static_cast<int32_t>(installed);
            copyText(target->effectiveSidModel1, installed > 0 ? modelToString(playerInfo.sidModel(0)) : "-");
            copyText(target->effectiveSidModel2, installed > 1 ? modelToString(playerInfo.sidModel(1)) : "-");
            copyText(target->effectiveSidModel3, installed > 2 ? modelToString(playerInfo.sidModel(2)) : "-");

            copyText(target->speed, playerInfo.speedString());
            copyText(target->kernalRom, playerInfo.kernalDesc());
            copyText(target->basicRom, playerInfo.basicDesc());
            copyText(target->chargenRom, playerInfo.chargenDesc());

            target->songs = static_cast<int32_t>(info->songs());
            target->startSong = static_cast<int32_t>(info->startSong());
            target->currentSong = static_cast<int32_t>(info->currentSong());
            target->sidChips = static_cast<int32_t>(info->sidChips());
            target->sidBase1 = info->sidChipBase(0);
            target->sidBase2 = info->sidChipBase(1);
            target->sidBase3 = info->sidChipBase(2);
            target->loadAddress = info->loadAddr();
            target->initAddress = info->initAddr();
            target->playAddress = info->playAddr();
            target->dataFileLength = info->dataFileLen();
            target->c64DataLength = info->c64dataLen();

            return 0;
        }

        int play()
        {
            {
                std::lock_guard<std::recursive_mutex> guard(mutex_);

                if (!tune_ || !tuneLoaded_)
                    return fail("No SID tune is loaded.", -30);

                if (cachePlayback_.load(std::memory_order_acquire))
                {
                    std::lock_guard<std::mutex> cacheGuard(cacheMutex_);
                    if (cacheSamples_.empty())
                        return fail("PCM cache is empty. Start cache rendering first.", -33);

                    playing_.store(true, std::memory_order_release);
                }
                else
                {
                    // Prime the ring synchronously before the device starts. One
                    // chunk is only about 20 ms and the first few callbacks drained
                    // it before the render thread had woken, which showed up as
                    // startup underruns. Fill to PcmPrimeSamples instead.
                    //
                    // This is also where a dead engine is caught: if libsidplayfp is
                    // not producing PCM, play() fails here rather than reporting
                    // Playing while the device emits silence.
                    std::vector<int16_t> primer;
                    while (pcmRing_.available() < PcmPrimeSamples)
                    {
                        if (!renderChunkInto(primer))
                            return fail(lastErrorCopy(), -32);
                        if (pcmRing_.write(primer.data(), primer.size()) < primer.size())
                            break;
                    }

                    playing_.store(true, std::memory_order_release);
                }
            }

            ma_result result = ma_device_start(&device_);
            lastDeviceStartResult_.store(static_cast<int>(result), std::memory_order_release);
            if (result != MA_SUCCESS)
            {
                playing_.store(false, std::memory_order_release);
                return fail("ma_device_start failed.", -31);
            }

            return 0;
        }

        int pause()
        {
            stopDevice();
            return 0;
        }

        int stop()
        {
            stopDevice();
            std::lock_guard<std::recursive_mutex> guard(mutex_);
            clearQueue();
            cachePlayback_.store(false, std::memory_order_release);
            {
                std::lock_guard<std::mutex> cacheGuard(cacheMutex_);
                cacheReadSample_ = 0;
            }

            if (tune_ && tuneLoaded_ && !engine_.reset())
                return fail(engine_.error(), -40);

            return 0;
        }

        int setSubtune(int32_t subtune)
        {
            cancelCacheThread();
            clearCacheState();
            stopDevice();
            std::lock_guard<std::recursive_mutex> guard(mutex_);

            if (!tune_ || !tuneLoaded_)
                return fail("No SID tune is loaded.", -50);

            resetRuntimeState();

            // Range-check before selecting. SidTuneBase::selectSong silently clamps an
            // out-of-range request to the start song and returns that, never 0, so a
            // check on its return value can never fire and a bad index used to report
            // success while a different song played.
            const SidTuneInfo* info = tune_->getInfo();
            if (info == nullptr)
                return fail("SidTune returned no metadata.", -53);

            const unsigned int requested = subtune <= 0
                ? info->startSong()
                : static_cast<unsigned int>(subtune);
            if (requested == 0 || requested > info->songs())
                return fail("Invalid subtune selection.", -51);

            currentSubtune_ = tune_->selectSong(requested);

            if (!engine_.load(tune_.get()))
                return fail(engine_.error(), -52);

            int cfgResult = configureEngineForLoadedTune();
            if (cfgResult < 0)
                return cfgResult;

            clearLastError();
            return 0;
        }

        int isPlaying() const
        {
            return playing_.load(std::memory_order_acquire) ? 1 : 0;
        }

        uint32_t timeMs() const
        {
            if (cachePlayback_.load(std::memory_order_acquire))
            {
                std::lock_guard<std::mutex> cacheGuard(cacheMutex_);
                return samplesToMs(cacheReadSample_);
            }

            std::lock_guard<std::recursive_mutex> guard(mutex_);

            // engine_.timeMs() is emulated C64 time, so it is the timestamp of the
            // last sample written into the ring, not the last one played. With a
            // ring holding over a second of audio the displayed clock would run
            // that far ahead of what is audible.
            const uint32_t rendered = engine_.timeMs();
            const uint32_t buffered = samplesToMs(static_cast<uint64_t>(pcmRing_.available()));
            return rendered > buffered ? rendered - buffered : 0u;
        }

        void setVolume(float volume)
        {
            if (volume < 0.0f) volume = 0.0f;
            if (volume > 1.5f) volume = 1.5f;
            volume_.store(volume, std::memory_order_release);
        }

        int getSettings(SidFpSettings* target)
        {
            if (target == nullptr)
                return fail("SidFpSettings target was null.", -70);

            std::lock_guard<std::recursive_mutex> guard(mutex_);
            *target = settings_;
            return 0;
        }

        int setSettings(const SidFpSettings* source)
        {
            if (source == nullptr)
                return fail("SidFpSettings source was null.", -71);

            bool wasPlaying = playing_.load(std::memory_order_acquire);
            cancelCacheThread();
            clearCacheState();
            stopDevice();

            std::lock_guard<std::recursive_mutex> guard(mutex_);
            settings_ = normalizeSettings(*source);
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

                if (!engine_.load(tune_.get()))
                    return fail(engine_.error(), -72);

                int cfgResult = configureEngineForLoadedTune();
                if (cfgResult < 0)
                    return cfgResult;

                tuneLoaded_ = true;
            }

            clearLastError();
            if (wasPlaying)
                return play();

            return 0;
        }

        int startCacheRender(uint32_t targetMs, const char* wavPath)
        {
            cancelCacheThread();

            std::vector<uint8_t> sidData;
            std::vector<uint8_t> kernal;
            std::vector<uint8_t> basic;
            std::vector<uint8_t> chargen;
            SidFpSettings settings;
            unsigned int subtune = 0;
            std::string path = wavPath != nullptr ? wavPath : "";

            {
                std::lock_guard<std::recursive_mutex> guard(mutex_);
                if (!tune_ || !tuneLoaded_ || currentSidData_.empty())
                    return fail("No SID tune is loaded.", -80);

                sidData = currentSidData_;
                kernal = kernalRom_;
                basic = basicRom_;
                chargen = chargenRom_;
                settings = settings_;
                subtune = currentSubtune_;
            }

            if (targetMs < 1000)
                targetMs = 180000;
            // Clamp upwards too. targetMs is uint32, so an unclamped value asks for
            // roughly 800 GB of int16 samples and thrashes the machine until the
            // worker's bad_alloc handler finally reports failure.
            if (targetMs > MaxCacheRenderMs)
                targetMs = MaxCacheRenderMs;

            const uint64_t totalSamples = (static_cast<uint64_t>(targetMs) * static_cast<uint64_t>(sampleRate_) * static_cast<uint64_t>(channels_)) / 1000ull;
            if (totalSamples == 0)
                return fail("Invalid PCM cache target length.", -81);

            {
                std::lock_guard<std::mutex> cacheGuard(cacheMutex_);
                cacheSamples_.clear();
                cacheReadSample_ = 0;
                cacheTargetMs_ = targetMs;
                cacheTargetSamples_ = totalSamples;
                cacheWavPath_ = path;
                cacheError_.clear();
                cacheLastResult_.store(0, std::memory_order_release);
                cacheComplete_.store(false, std::memory_order_release);
                cachePlayback_.store(false, std::memory_order_release);
            }

            cacheCancel_.store(false, std::memory_order_release);
            {
                std::lock_guard<std::mutex> threadGuard(cacheThreadMutex_);
                cacheRendering_.store(true, std::memory_order_release);
                try
                {
                    cacheThread_ = std::thread(&SidFpPlayer::cacheThreadMain, this, std::move(sidData), std::move(kernal), std::move(basic), std::move(chargen), settings, subtune, targetMs, totalSamples, path);
                }
                catch (const std::system_error&)
                {
                    // Without this the flag stays true forever and the UI reports a
                    // render that is not running.
                    cacheRendering_.store(false, std::memory_order_release);
                    return fail("Could not start the PCM cache render thread.", -85);
                }
            }
            clearLastError();
            return 0;
        }

        int cancelCache()
        {
            cancelCacheThread();
            cachePlayback_.store(false, std::memory_order_release);
            return 0;
        }

        int getCacheInfo(SidFpCacheInfo* target)
        {
            if (target == nullptr)
                return fail("SidFpCacheInfo target was null.", -82);

            std::lock_guard<std::mutex> cacheGuard(cacheMutex_);
            std::memset(target, 0, sizeof(SidFpCacheInfo));
            target->enabled = !cacheSamples_.empty() || cacheRendering_.load(std::memory_order_acquire) ? 1 : 0;
            target->rendering = cacheRendering_.load(std::memory_order_acquire) ? 1 : 0;
            target->complete = cacheComplete_.load(std::memory_order_acquire) ? 1 : 0;
            target->playingFromCache = cachePlayback_.load(std::memory_order_acquire) ? 1 : 0;
            target->renderedSamples = static_cast<uint64_t>(cacheSamples_.size());
            target->totalSamples = cacheTargetSamples_;
            target->renderedMs = samplesToMs(static_cast<uint64_t>(cacheSamples_.size()));
            target->totalMs = cacheTargetMs_;
            target->positionMs = samplesToMs(cacheReadSample_);
            target->lastResult = cacheLastResult_.load(std::memory_order_acquire);
            copyText(target->wavPath, cacheWavPath_);
            copyText(target->lastError, cacheError_);
            return 0;
        }

        int seekCacheMs(uint32_t positionMs)
        {
            std::lock_guard<std::mutex> cacheGuard(cacheMutex_);
            if (cacheSamples_.empty())
                return fail("PCM cache is empty. Start cache rendering first.", -83);

            uint64_t requested = msToSamples(positionMs);
            requested -= requested % static_cast<uint64_t>(channels_);
            uint64_t rendered = static_cast<uint64_t>(cacheSamples_.size());
            if (requested > rendered)
                requested = rendered - (rendered % static_cast<uint64_t>(channels_));

            cacheReadSample_ = requested;
            return 0;
        }

        int setCachePlayback(int enabled)
        {
            if (enabled == 0)
            {
                cachePlayback_.store(false, std::memory_order_release);
                return 0;
            }

            std::lock_guard<std::mutex> cacheGuard(cacheMutex_);
            if (cacheSamples_.empty())
                return fail("PCM cache is empty. Start cache rendering first.", -84);

            cachePlayback_.store(true, std::memory_order_release);
            return 0;
        }

        int getDebugInfo(SidFpDebugInfo* target)
        {
            if (target == nullptr)
                return fail("SidFpDebugInfo target was null.", -60);

            std::lock_guard<std::recursive_mutex> guard(mutex_);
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
            copyText(target->lastError, lastErrorCopy());

            return 0;
        }

        const char* lastError() const
        {
            // Returns a fixed buffer, never lastError_.c_str(). The audio thread
            // calls setError() from renderChunk, so handing out an interior pointer
            // into a mutable std::string lets managed code read a reallocated and
            // freed buffer. The address of lastErrorBuf_ never changes, so the worst
            // a concurrent setError can do is change the text under the reader.
            std::lock_guard<std::mutex> guard(errorMutex_);
            return lastErrorBuf_;
        }

        void audioCallback(void* output, ma_uint32 frameCount)
        {
            callbackCount_.fetch_add(1, std::memory_order_acq_rel);

            auto* out = static_cast<int16_t*>(output);
            const size_t requestedSamples = static_cast<size_t>(frameCount) * static_cast<size_t>(channels_);
            std::memset(out, 0, requestedSamples * sizeof(int16_t));

            if (!playing_.load(std::memory_order_acquire))
                return;

            if (cachePlayback_.load(std::memory_order_acquire))
            {
                fillFromCache(out, requestedSamples);
                return;
            }

            // Realtime section: two atomics and a memcpy. No lock, no allocation, no
            // emulation. The render thread keeps the ring fed.
            const size_t read = pcmRing_.read(out, requestedSamples);
            if (read < requestedSamples)
                underrunCount_.fetch_add(1, std::memory_order_acq_rel);

            const float volume = volume_.load(std::memory_order_acquire);
            if (volume != 1.0f)
            {
                for (size_t i = 0; i < read; i++)
                {
                    const int sample = static_cast<int>(static_cast<float>(out[i]) * volume);
                    out[i] = static_cast<int16_t>(std::clamp(sample, -32768, 32767));
                }
            }

            // Anything not filled stays as the silence memset above, so an underrun
            // is a short gap rather than a stalled device.
        }

        /// Producer for pcmRing_. Runs for the life of the player and idles unless
        /// the engine is actually the live audio source.
        void pcmThreadMain()
        {
            std::vector<int16_t> chunk;

            while (pcmThreadRun_.load(std::memory_order_acquire))
            {
                bool rendered = false;
                bool wanted = false;

                {
                    std::lock_guard<std::recursive_mutex> guard(mutex_);

                    // Re-checked under the lock: every mutation path clears playing_
                    // before taking this mutex, so once it holds it this thread
                    // cannot append stale audio to a ring that was just flushed.
                    wanted = playing_.load(std::memory_order_acquire)
                        && !cachePlayback_.load(std::memory_order_acquire)
                        && tune_ && tuneLoaded_;

                    if (wanted && pcmRing_.space() >= PcmChunkHeadroom)
                    {
                        if (renderChunkInto(chunk))
                        {
                            pcmRing_.write(chunk.data(), chunk.size());
                            rendered = true;
                        }
                        else
                        {
                            // renderChunk already recorded why.
                            playing_.store(false, std::memory_order_release);
                            endOfStream_.store(true, std::memory_order_release);
                        }
                    }
                }

                // Back off hard when there is nothing to do. Sitting in the file
                // browser used to cost 500 wakeups a second, each taking the mutex
                // that every P/Invoke entry point also needs, with miniaudio holding
                // the system timer at 1 ms resolution the whole time.
                // Release the output device once playback has ended by itself.
                // Without this it stayed in the started state forever, holding the
                // stream open and, on Windows, the raised timer resolution.
                if (endOfStream_.exchange(false, std::memory_order_acq_rel)
                    && !playing_.load(std::memory_order_acquire))
                {
                    std::lock_guard<std::recursive_mutex> guard(mutex_);
                    if (!playing_.load(std::memory_order_acquire))
                        stopDevice();
                }

                if (!rendered)
                    std::this_thread::sleep_for(std::chrono::milliseconds(wanted ? 2 : 25));
            }
        }

    private:
        sidplayfp engine_;
        std::unique_ptr<sidbuilder> builder_;
        // Builders the engine may still hold sidemu pointers into. Freed only after
        // a successful engine_.config(), which is what makes the engine let go.
        std::vector<std::unique_ptr<sidbuilder>> retiredBuilders_;
        int activeEmulationEngine_ = -1;
        std::unique_ptr<SidTune> tune_;
        bool tuneLoaded_ = false;
        std::vector<uint8_t> currentSidData_;
        unsigned int currentSubtune_ = 0;

        int sampleRate_;
        int channels_;
        bool stereo_;

        std::vector<uint8_t> kernalRom_;
        std::vector<uint8_t> basicRom_;
        std::vector<uint8_t> chargenRom_;

        ma_device device_{};
        bool deviceInitialized_ = false;

        mutable std::recursive_mutex mutex_;
        std::atomic<bool> playing_{false};
        std::atomic<float> volume_{1.0f};

        PcmRing pcmRing_{PcmRingCapacity};
        std::vector<int16_t> renderBuffer_;
        std::thread pcmThread_;
        std::atomic<bool> pcmThreadRun_{false};
        std::atomic<uint64_t> underrunCount_{0};
        // Raised when playback runs out on its own. The device callback must never
        // call ma_device_stop itself; miniaudio documents that as a deadlock.
        std::atomic<bool> endOfStream_{false};

        mutable std::mutex cacheMutex_;
        // Serialises starting and cancelling the render thread. mutex_ does not:
        // cancelCacheThread() runs before it is taken in every caller, so two
        // P/Invoke threads could both see joinable() and both join, which is UB.
        std::mutex cacheThreadMutex_;
        std::thread cacheThread_;
        std::atomic<bool> cacheRendering_{false};
        std::atomic<bool> cacheCancel_{false};
        std::atomic<bool> cacheComplete_{false};
        std::atomic<bool> cachePlayback_{false};
        std::vector<int16_t> cacheSamples_;
        uint64_t cacheReadSample_ = 0;
        uint64_t cacheTargetSamples_ = 0;
        uint32_t cacheTargetMs_ = 0;
        std::string cacheWavPath_;
        std::string cacheError_;
        std::atomic<int> cacheLastResult_{0};

        std::atomic<uint64_t> callbackCount_{0};
        std::atomic<uint64_t> renderChunkCount_{0};
        std::atomic<int> lastPlayFrames_{0};
        std::atomic<int> lastMixedSamples_{0};
        std::atomic<int> lastBufferBytes_{0};
        std::atomic<int> lastDeviceStartResult_{0};

        SidFpSettings settings_ = defaultSettings();

        mutable std::mutex errorMutex_;
        std::string lastError_;
        // Stable-address mirror of lastError_ handed out across the C ABI.
        char lastErrorBuf_[256]{};

        uint64_t msToSamples(uint32_t ms) const
        {
            uint64_t samples = (static_cast<uint64_t>(ms) * static_cast<uint64_t>(sampleRate_) * static_cast<uint64_t>(channels_)) / 1000ull;
            return samples - (samples % static_cast<uint64_t>(channels_));
        }

        uint32_t samplesToMs(uint64_t samples) const
        {
            const uint64_t denominator = static_cast<uint64_t>(sampleRate_) * static_cast<uint64_t>(channels_);
            if (denominator == 0)
                return 0;
            return static_cast<uint32_t>((samples * 1000ull) / denominator);
        }

        void cancelCacheThread()
        {
            std::lock_guard<std::mutex> guard(cacheThreadMutex_);
            cacheCancel_.store(true, std::memory_order_release);
            if (cacheThread_.joinable())
                cacheThread_.join();
            cacheRendering_.store(false, std::memory_order_release);
        }

        void clearCacheState()
        {
            std::lock_guard<std::mutex> cacheGuard(cacheMutex_);
            cachePlayback_.store(false, std::memory_order_release);
            cacheComplete_.store(false, std::memory_order_release);
            cacheRendering_.store(false, std::memory_order_release);
            cacheCancel_.store(false, std::memory_order_release);
            cacheSamples_.clear();
            cacheReadSample_ = 0;
            cacheTargetSamples_ = 0;
            cacheTargetMs_ = 0;
            cacheWavPath_.clear();
            cacheError_.clear();
            cacheLastResult_.store(0, std::memory_order_release);
        }

        void fillFromCache(int16_t* out, size_t requestedSamples)
        {
            size_t written = 0;
            float volume = volume_.load(std::memory_order_acquire);

            std::lock_guard<std::mutex> cacheGuard(cacheMutex_);
            while (written < requestedSamples)
            {
                if (cacheReadSample_ >= cacheSamples_.size())
                {
                    if (cacheComplete_.load(std::memory_order_acquire))
                    {
                        playing_.store(false, std::memory_order_release);
                        endOfStream_.store(true, std::memory_order_release);
                    }
                    break;
                }

                size_t available = static_cast<size_t>(std::min<uint64_t>(
                    static_cast<uint64_t>(cacheSamples_.size()) - cacheReadSample_,
                    static_cast<uint64_t>(requestedSamples - written)));

                for (size_t i = 0; i < available; i++)
                {
                    int sample = static_cast<int>(static_cast<float>(cacheSamples_[static_cast<size_t>(cacheReadSample_) + i]) * volume);
                    sample = std::clamp(sample, -32768, 32767);
                    out[written + i] = static_cast<int16_t>(sample);
                }

                cacheReadSample_ += available;
                written += available;
            }
        }

        void cacheThreadMain(
            std::vector<uint8_t> sidData,
            std::vector<uint8_t> kernal,
            std::vector<uint8_t> basic,
            std::vector<uint8_t> chargen,
            SidFpSettings settings,
            unsigned int subtune,
            uint32_t targetMs,
            uint64_t totalSamples,
            std::string wavPath)
        {
            int result = 0;
            std::string error;

            try
            {
                sidplayfp renderEngine;
                renderEngine.setRoms(
                    kernal.empty() ? nullptr : kernal.data(),
                    basic.empty() ? nullptr : basic.data(),
                    chargen.empty() ? nullptr : chargen.data());

                auto renderBuilder = createSidBuilder(settings);
                applyReSidBuilderSettings(renderBuilder.get(), settings);

                SidTune renderTune(sidData.data(), static_cast<uint_least32_t>(sidData.size()));
                if (!renderTune.getStatus())
                {
                    result = -90;
                    error = renderTune.statusString();
                }
                else
                {
                    renderTune.selectSong(subtune == 0 ? 0u : subtune);

                    if (!renderEngine.load(&renderTune))
                    {
                        result = -91;
                        error = renderEngine.error();
                    }
                    else if (configureEngineInstance(renderEngine, renderBuilder.get(), settings, sampleRate_, stereo_, error) < 0)
                    {
                        result = -92;
                    }
                    else
                    {
                        std::vector<int16_t> temp;
                        std::vector<int16_t> mixBuffer;
                        temp.reserve(static_cast<size_t>(std::min<uint64_t>(totalSamples, 48000ull * static_cast<uint64_t>(channels_))));

                        {
                            // The total length is known before the render starts, so
                            // reserve once. Growing geometrically meant copying the
                            // whole buffer on every doubling, up to hundreds of MB,
                            // while holding the mutex the device callback needs when
                            // it is playing from the cache. A bad_alloc here is
                            // caught by the worker and reported as -97.
                            std::lock_guard<std::mutex> cacheGuard(cacheMutex_);
                            cacheSamples_.reserve(static_cast<size_t>(totalSamples));
                        }

                        while (!cacheCancel_.load(std::memory_order_acquire))
                        {
                            {
                                std::lock_guard<std::mutex> cacheGuard(cacheMutex_);
                                if (cacheSamples_.size() >= totalSamples)
                                    break;
                            }

                            temp.clear();
                            for (unsigned int cyclesDone = 0; cyclesDone < RenderCyclesPerChunk; cyclesDone += PlayCyclesPerStep)
                            {
                                int producedFrames = renderEngine.play(PlayCyclesPerStep);
                                if (producedFrames < 0)
                                {
                                    result = -93;
                                    error = renderEngine.error();
                                    break;
                                }

                                if (producedFrames == 0)
                                    break;

                                // Grow only when needed, and do not re-zero. This
                                // allocated and zero-filled a fresh buffer on every
                                // inner iteration of a render that runs thousands of
                                // them. mix() writes what it reports, and nothing
                                // reads beyond mixedSamples.
                                const size_t capacity = static_cast<size_t>(producedFrames) * static_cast<size_t>(channels_) + 64u;
                                if (mixBuffer.size() < capacity)
                                    mixBuffer.resize(capacity);

                                unsigned int mixedSamples = renderEngine.mix(mixBuffer.data(), static_cast<unsigned int>(producedFrames));
                                if (mixedSamples > mixBuffer.size())
                                {
                                    result = -94;
                                    error = "libsidplayfp mixed more samples than allocated during cache render.";
                                    break;
                                }

                                if (mixedSamples > 0)
                                    temp.insert(temp.end(), mixBuffer.begin(), mixBuffer.begin() + mixedSamples);
                            }

                            if (result < 0)
                                break;

                            if (temp.empty())
                            {
                                result = -95;
                                error = "libsidplayfp produced no samples during cache render.";
                                break;
                            }

                            {
                                std::lock_guard<std::mutex> cacheGuard(cacheMutex_);
                                uint64_t remaining = totalSamples > cacheSamples_.size()
                                    ? totalSamples - static_cast<uint64_t>(cacheSamples_.size())
                                    : 0;
                                size_t toAppend = static_cast<size_t>(std::min<uint64_t>(remaining, temp.size()));
                                cacheSamples_.insert(cacheSamples_.end(), temp.begin(), temp.begin() + toAppend);
                            }
                        }
                    }
                }

                if (result == 0 && !cacheCancel_.load(std::memory_order_acquire))
                {
                    // Rendering has finished and cacheCancel_ is false, so this
                    // thread is the only writer and cacheSamples_ is stable. Taking
                    // a full copy doubled peak memory and, worse, held cacheMutex_
                    // across a multi-megabyte memcpy that the device callback needs
                    // when it is playing from the cache.
                    if (!writeWavFile(wavPath, cacheSamples_, sampleRate_, channels_, error, &cacheCancel_))
                        result = -96;
                }
            }
            catch (const std::exception& ex)
            {
                result = -97;
                error = ex.what();
            }
            catch (...)
            {
                result = -98;
                error = "Unknown exception in background PCM cache renderer.";
            }

            {
                std::lock_guard<std::mutex> cacheGuard(cacheMutex_);
                if (cacheCancel_.load(std::memory_order_acquire))
                {
                    cacheError_ = "Cache render cancelled.";
                    cacheLastResult_.store(1, std::memory_order_release);
                    cacheComplete_.store(false, std::memory_order_release);
                }
                else if (result == 0)
                {
                    cacheError_.clear();
                    cacheLastResult_.store(0, std::memory_order_release);
                    cacheComplete_.store(true, std::memory_order_release);
                    cacheTargetMs_ = targetMs;
                    cacheTargetSamples_ = totalSamples;
                    cacheWavPath_ = wavPath;
                }
                else
                {
                    cacheError_ = error.empty() ? "PCM cache render failed." : error;
                    cacheLastResult_.store(result, std::memory_order_release);
                    cacheComplete_.store(false, std::memory_order_release);
                }
            }

            cacheRendering_.store(false, std::memory_order_release);
        }

        /// Hands the ROMs to libsidplayfp, which copies a FIXED size from each
        /// pointer and never sees a length: romBank<N>::set does memcpy(rom, src, N)
        /// with N of 0x2000, 0x2000 and 0x1000. A buffer shorter than that is a heap
        /// over-read, so anything the wrong size is passed as "absent" instead.
        void setRoms()
        {
            engine_.setRoms(
                romOrNull(kernalRom_, KernalRomBytes),
                romOrNull(basicRom_, BasicRomBytes),
                romOrNull(chargenRom_, ChargenRomBytes));
        }

        static const uint8_t* romOrNull(const std::vector<uint8_t>& rom, size_t expected)
        {
            return rom.size() == expected ? rom.data() : nullptr;
        }

        void recreateBuilder()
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

            if (settings_.emulationEngine == 1)
                builder_ = std::make_unique<SIDLiteBuilder>("SIDLite/cRSID");
            else
                builder_ = std::make_unique<ReSIDfpBuilder>("ReSIDfp/libresidfp");

            activeEmulationEngine_ = settings_.emulationEngine;
        }

        // Frees retired builders the engine has actually let go of, rather than
        // assuming a successful config() released them. sidbuilder::usedDevices() is
        // inline in the public header, and sidbuilder::unlock() erases the emu from
        // that list, so a count of zero is exactly "nothing points here any more".
        void releaseUnusedBuilders()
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

        void applyBuilderSettings()
        {
            recreateBuilder();

            // Delegate instead of duplicating: the cache render thread configures
            // its own engine through the same free function, and when the two
            // lists drift the WAV cache renders with different filter/DAC settings
            // than live playback.
            applyReSidBuilderSettings(builder_.get(), settings_);
        }

        int configureEngineForLoadedTune()
        {
            applyBuilderSettings();

            // Start with libsidplayfp's defaults, then override only settings the user
            // explicitly changed. In particular, do not write 0 into secondSidAddress
            // or thirdSidAddress: in libsidplayfp config validation that is not a
            // valid SID base. For this bridge, 0 means "auto / tune default".
            SidConfig config;
            config.frequency = static_cast<uint_least32_t>(sampleRate_);
            config.samplingMethod = settings_.samplingMethod == 0
                ? SidConfig::INTERPOLATE
                : SidConfig::RESAMPLE_INTERPOLATE;
            config.defaultC64Model = toC64Model(settings_.defaultC64Model);
            config.forceC64Model = settings_.forceC64Model != 0;
            config.defaultSidModel = toSidModel(settings_.defaultSidModel);
            config.forceSidModel = settings_.forceSidModel != 0;
            config.digiBoost = settings_.digiBoost != 0;
            config.ciaModel = toCiaModel(settings_.ciaModel);
            applyExtraSidAddresses(config, settings_);
            config.powerOnDelay = settings_.powerOnDelay < 0
                ? SidConfig::DEFAULT_POWER_ON_DELAY
                : static_cast<uint_least16_t>(settings_.powerOnDelay);
            config.sidEmulation = builder_.get();

            if (!engine_.config(config))
            {
                // A failed config runs sidRelease() in its own catch, so retired
                // builders can usually be freed here too; prune rather than leak one
                // per failed attempt.
                releaseUnusedBuilders();
                return fail(engine_.error(), -14);
            }

            releaseUnusedBuilders();

            // New libsidplayfp mixer API: initMixer() must happen after the tune is loaded
            // and after config() has installed the SID emulation instances.
            engine_.initMixer(stereo_);

            unsigned int installed = engine_.installedSIDs();
            if (installed == 0)
                return fail("libsidplayfp installed zero SID emulation devices. The selected SID emulation backend could not be installed.", -15);

            int bufferBytes = engine_.getBufSize(RenderCyclesPerChunk);
            lastBufferBytes_.store(bufferBytes, std::memory_order_release);
            if (bufferBytes <= 0)
                return fail("libsidplayfp mixer did not return a usable buffer size after initMixer().", -16);

            return 0;
        }

        void initAudioDevice()
        {
            ma_device_config config = ma_device_config_init(ma_device_type_playback);
            config.playback.format = ma_format_s16;
            config.playback.channels = static_cast<ma_uint32>(channels_);
            config.sampleRate = static_cast<ma_uint32>(sampleRate_);
            config.dataCallback = &SidFpPlayer::staticAudioCallback;
            config.pUserData = this;

            ma_result result = ma_device_init(nullptr, &config, &device_);
            lastDeviceStartResult_.store(static_cast<int>(result), std::memory_order_release);
            if (result != MA_SUCCESS)
                throw std::runtime_error("miniaudio could not open an output device (ma_device_init returned " + std::to_string(static_cast<int>(result)) + ").");

            deviceInitialized_ = true;
        }

        static void staticAudioCallback(ma_device* device, void* output, const void* input, ma_uint32 frameCount)
        {
            (void)input;
            auto* self = static_cast<SidFpPlayer*>(device->pUserData);
            if (self != nullptr)
                self->audioCallback(output, frameCount);
        }

        /// Renders one chunk of PCM into <paramref name="output"/>, reusing its
        /// capacity. Must be called with mutex_ held.
        bool renderChunkInto(std::vector<int16_t>& output)
        {
            renderChunkCount_.fetch_add(1, std::memory_order_acq_rel);

            int bufferBytes = engine_.getBufSize(RenderCyclesPerChunk);
            lastBufferBytes_.store(bufferBytes, std::memory_order_release);
            if (bufferBytes <= 0)
            {
                setError("libsidplayfp returned no mixer buffer size.");
                return false;
            }

            output.clear();
            lastPlayFrames_.store(0, std::memory_order_release);
            lastMixedSamples_.store(0, std::memory_order_release);

            for (unsigned int cyclesDone = 0; cyclesDone < RenderCyclesPerChunk; cyclesDone += PlayCyclesPerStep)
            {
                int producedFrames = engine_.play(PlayCyclesPerStep);
                lastPlayFrames_.store(producedFrames, std::memory_order_release);

                if (producedFrames < 0)
                {
                    setError(engine_.error());
                    return false;
                }

                if (producedFrames == 0)
                    break;

                // Grow only when needed, and do not re-zero: mix() writes what it
                // reports and nothing reads beyond mixedSamples. This used to
                // allocate and zero-fill once per inner iteration.
                const size_t tempCapacity = static_cast<size_t>(producedFrames) * static_cast<size_t>(channels_) + 64u;
                if (renderBuffer_.size() < tempCapacity)
                    renderBuffer_.resize(tempCapacity);

                unsigned int mixedSamples = engine_.mix(renderBuffer_.data(), static_cast<unsigned int>(producedFrames));
                lastMixedSamples_.store(static_cast<int>(mixedSamples), std::memory_order_release);

                if (mixedSamples > renderBuffer_.size())
                {
                    setError("libsidplayfp mixed more samples than the allocated buffer.");
                    return false;
                }

                if (mixedSamples > 0)
                    output.insert(output.end(), renderBuffer_.begin(), renderBuffer_.begin() + mixedSamples);
            }

            if (output.empty())
            {
                setError("libsidplayfp produced zero PCM samples. Check installed SID emulation and config/load order.");
                return false;
            }

            return true;
        }

        void stopDevice()
        {
            playing_.store(false, std::memory_order_release);
            if (deviceInitialized_)
                ma_device_stop(&device_);
        }

        /// Drops buffered audio. Safe only after stopDevice(), because ma_device_stop
        /// blocks until the consumer callback has returned, and because every caller
        /// holds mutex_, which keeps the render thread out.
        void clearQueue()
        {
            pcmRing_.clear();
        }

        void resetRuntimeState()
        {
            clearQueue();
            callbackCount_.store(0, std::memory_order_release);
            renderChunkCount_.store(0, std::memory_order_release);
            underrunCount_.store(0, std::memory_order_release);
            lastPlayFrames_.store(0, std::memory_order_release);
            lastMixedSamples_.store(0, std::memory_order_release);
            lastBufferBytes_.store(0, std::memory_order_release);
        }

        int fail(const char* message, int code)
        {
            setError(message);
            return code;
        }

        int fail(const std::string& message, int code)
        {
            setError(message);
            return code;
        }

        void setError(const char* message)
        {
            setError(std::string(message != nullptr ? message : "Unknown error."));
        }

        void setError(const std::string& message)
        {
            std::lock_guard<std::mutex> guard(errorMutex_);
            lastError_ = message;
            copyText(lastErrorBuf_, lastError_);
        }

        void clearLastError()
        {
            std::lock_guard<std::mutex> guard(errorMutex_);
            lastError_.clear();
            lastErrorBuf_[0] = '\0';
        }

        std::string lastErrorCopy() const
        {
            std::lock_guard<std::mutex> guard(errorMutex_);
            return lastError_;
        }

    public:
        // Used by the extern "C" boundary to record an escaping C++ exception.
        void reportException(const char* what)
        {
            setError(what != nullptr && *what != '\0'
                ? std::string("Native exception: ") + what
                : std::string("Unknown native exception."));
        }
    };

    SidFpPlayer* asPlayer(SidFpHandle handle)
    {
        return reinterpret_cast<SidFpPlayer*>(handle);
    }

    // Letting a C++ exception cross an extern "C" frame that the CLR called through
    // P/Invoke is undefined behaviour, and in practice kills the process with no
    // diagnostic. Every export funnels through here instead: the exception becomes
    // SidFpExceptionResult plus a message the managed side can read with
    // sidfp_last_error. Allocation failures in loadMemory, renderChunk and the cache
    // paths are the realistic sources.
    constexpr int32_t SidFpExceptionResult = SIDFP_RESULT_EXCEPTION;

    // sidfp_create is the one export that cannot report through sidfp_last_error,
    // because a failure destroys the object that owns the error buffer. The real
    // cause is almost always the audio device, so keep it in a process-scoped slot.
    std::mutex createErrorMutex;
    char createErrorBuf[256]{};

    void setCreateError(const char* what)
    {
        std::lock_guard<std::mutex> guard(createErrorMutex);
        copyText(createErrorBuf, what != nullptr && *what != '\0' ? what : "Unknown native exception.");
    }

    void clearCreateError()
    {
        std::lock_guard<std::mutex> guard(createErrorMutex);
        createErrorBuf[0] = '\0';
    }

    template <typename R, typename Fn>
    R guarded(SidFpPlayer* player, R failValue, Fn&& body)
    {
        try
        {
            return body();
        }
        catch (const std::exception& ex)
        {
            if (player != nullptr)
                player->reportException(ex.what());
        }
        catch (...)
        {
            if (player != nullptr)
                player->reportException(nullptr);
        }
        return failValue;
    }

    template <typename Fn>
    void guardedVoid(SidFpPlayer* player, Fn&& body)
    {
        try
        {
            body();
        }
        catch (const std::exception& ex)
        {
            if (player != nullptr)
                player->reportException(ex.what());
        }
        catch (...)
        {
            if (player != nullptr)
                player->reportException(nullptr);
        }
    }
}

SIDFP_API int32_t sidfp_abi_version(void)
{
    return SIDFP_ABI_VERSION;
}

SIDFP_API int32_t sidfp_settings_size(void)
{
    return static_cast<int32_t>(sizeof(SidFpSettings));
}

SIDFP_API int32_t sidfp_tune_info_size(void)
{
    return static_cast<int32_t>(sizeof(SidFpTuneInfo));
}

SIDFP_API int32_t sidfp_debug_info_size(void)
{
    return static_cast<int32_t>(sizeof(SidFpDebugInfo));
}

SIDFP_API int32_t sidfp_cache_info_size(void)
{
    return static_cast<int32_t>(sizeof(SidFpCacheInfo));
}

SIDFP_API int32_t sidfp_has_residfp31_tunables(void)
{
    return SIDFP_HAVE_RESIDFP31_TUNABLES;
}

SIDFP_API SidFpHandle sidfp_create(
    int32_t sampleRate,
    int32_t stereo,
    const uint8_t* kernalRom,
    int32_t kernalLength,
    const uint8_t* basicRom,
    int32_t basicLength,
    const uint8_t* chargenRom,
    int32_t chargenLength)
{
    try
    {
        auto* player = new SidFpPlayer(
            sampleRate,
            stereo != 0,
            kernalRom,
            kernalLength,
            basicRom,
            basicLength,
            chargenRom,
            chargenLength);
        clearCreateError();
        return reinterpret_cast<SidFpHandle>(player);
    }
    catch (const std::exception& ex)
    {
        setCreateError(ex.what());
        return nullptr;
    }
    catch (...)
    {
        setCreateError(nullptr);
        return nullptr;
    }
}

SIDFP_API const char* sidfp_last_create_error(void)
{
    std::lock_guard<std::mutex> guard(createErrorMutex);
    return createErrorBuf;
}

SIDFP_API void sidfp_destroy(SidFpHandle handle)
{
    auto* player = asPlayer(handle);
    // Not guarded through reportException: the object is going away, so there is
    // nowhere to report to and nothing the caller could do.
    try { delete player; } catch (...) { }
}

SIDFP_API int32_t sidfp_load_memory(
    SidFpHandle handle,
    const uint8_t* sidData,
    int32_t sidDataLength,
    int32_t subtune)
{
    auto* player = asPlayer(handle);
    if (player == nullptr)
        return -1;
    return guarded(player, SidFpExceptionResult, [&] { return player->loadMemory(sidData, sidDataLength, subtune); });
}

SIDFP_API int32_t sidfp_get_tune_info(SidFpHandle handle, SidFpTuneInfo* info)
{
    auto* player = asPlayer(handle);
    if (player == nullptr)
        return -1;
    return guarded(player, SidFpExceptionResult, [&] { return player->getTuneInfo(info); });
}

SIDFP_API int32_t sidfp_play(SidFpHandle handle)
{
    auto* player = asPlayer(handle);
    if (player == nullptr)
        return -1;
    return guarded(player, SidFpExceptionResult, [&] { return player->play(); });
}

SIDFP_API int32_t sidfp_pause(SidFpHandle handle)
{
    auto* player = asPlayer(handle);
    if (player == nullptr)
        return -1;
    return guarded(player, SidFpExceptionResult, [&] { return player->pause(); });
}

SIDFP_API int32_t sidfp_stop(SidFpHandle handle)
{
    auto* player = asPlayer(handle);
    if (player == nullptr)
        return -1;
    return guarded(player, SidFpExceptionResult, [&] { return player->stop(); });
}

SIDFP_API int32_t sidfp_set_subtune(SidFpHandle handle, int32_t subtune)
{
    auto* player = asPlayer(handle);
    if (player == nullptr)
        return -1;
    return guarded(player, SidFpExceptionResult, [&] { return player->setSubtune(subtune); });
}

SIDFP_API int32_t sidfp_is_playing(SidFpHandle handle)
{
    auto* player = asPlayer(handle);
    if (player == nullptr)
        return 0;
    return guarded(player, 0, [&] { return player->isPlaying(); });
}

SIDFP_API uint32_t sidfp_time_ms(SidFpHandle handle)
{
    auto* player = asPlayer(handle);
    if (player == nullptr)
        return 0;
    return guarded<uint32_t>(player, 0u, [&] { return player->timeMs(); });
}

SIDFP_API void sidfp_set_volume(SidFpHandle handle, float volume)
{
    auto* player = asPlayer(handle);
    if (player != nullptr)
        guardedVoid(player, [&] { player->setVolume(volume); });
}

SIDFP_API int32_t sidfp_get_debug_info(SidFpHandle handle, SidFpDebugInfo* info)
{
    auto* player = asPlayer(handle);
    if (player == nullptr)
        return -1;
    return guarded(player, SidFpExceptionResult, [&] { return player->getDebugInfo(info); });
}

SIDFP_API int32_t sidfp_get_settings(SidFpHandle handle, SidFpSettings* settings)
{
    auto* player = asPlayer(handle);
    if (player == nullptr)
        return -1;
    return guarded(player, SidFpExceptionResult, [&] { return player->getSettings(settings); });
}

SIDFP_API int32_t sidfp_set_settings(SidFpHandle handle, const SidFpSettings* settings)
{
    auto* player = asPlayer(handle);
    if (player == nullptr)
        return -1;
    return guarded(player, SidFpExceptionResult, [&] { return player->setSettings(settings); });
}

SIDFP_API int32_t sidfp_cache_start(SidFpHandle handle, uint32_t targetMs, const char* wavPath)
{
    auto* player = asPlayer(handle);
    if (player == nullptr)
        return -1;
    return guarded(player, SidFpExceptionResult, [&] { return player->startCacheRender(targetMs, wavPath); });
}

SIDFP_API int32_t sidfp_cache_cancel(SidFpHandle handle)
{
    auto* player = asPlayer(handle);
    if (player == nullptr)
        return -1;
    return guarded(player, SidFpExceptionResult, [&] { return player->cancelCache(); });
}

SIDFP_API int32_t sidfp_cache_get_info(SidFpHandle handle, SidFpCacheInfo* info)
{
    auto* player = asPlayer(handle);
    if (player == nullptr)
        return -1;
    return guarded(player, SidFpExceptionResult, [&] { return player->getCacheInfo(info); });
}

SIDFP_API int32_t sidfp_cache_seek_ms(SidFpHandle handle, uint32_t positionMs)
{
    auto* player = asPlayer(handle);
    if (player == nullptr)
        return -1;
    return guarded(player, SidFpExceptionResult, [&] { return player->seekCacheMs(positionMs); });
}

SIDFP_API int32_t sidfp_cache_set_playback(SidFpHandle handle, int32_t enabled)
{
    auto* player = asPlayer(handle);
    if (player == nullptr)
        return -1;
    return guarded(player, SidFpExceptionResult, [&] { return player->setCachePlayback(enabled); });
}

SIDFP_API const char* sidfp_last_error(SidFpHandle handle)
{
    auto* player = asPlayer(handle);
    if (player == nullptr)
        return "Invalid SID player handle.";
    return guarded<const char*>(player, "Could not read the last native error.", [&] { return player->lastError(); });
}
