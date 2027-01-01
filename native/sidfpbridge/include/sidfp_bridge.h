#pragma once

#include <stdint.h>

#if defined(_WIN32)
    #define SIDFP_API extern "C" __declspec(dllexport)
#else
    #define SIDFP_API extern "C" __attribute__((visibility("default")))
#endif

typedef void* SidFpHandle;

typedef struct SidFpTuneInfo
{
    int32_t valid;

    char title[256];
    char author[256];
    char released[256];
    char format[128];
    char clock[32];
    char compatibility[32];
    char sidModel1[32];
    char sidModel2[32];
    char sidModel3[32];
    char md5[40];
    char speed[64];
    char kernalRom[128];
    char basicRom[128];
    char chargenRom[128];

    int32_t songs;
    int32_t startSong;
    int32_t currentSong;
    int32_t sidChips;

    uint16_t sidBase1;
    uint16_t sidBase2;
    uint16_t sidBase3;
    uint16_t loadAddress;
    uint16_t initAddress;
    uint16_t playAddress;

    uint32_t dataFileLength;
    uint32_t c64DataLength;

    // What the engine actually installed, as opposed to what the tune asked for.
    // A large share of HVSC declares UNKNOWN or ANY, so the requested models alone
    // do not tell you what you are hearing. Appended at the end, keeping every
    // existing offset.
    int32_t installedSids;
    char effectiveSidModel1[32];
    char effectiveSidModel2[32];
    char effectiveSidModel3[32];

    // Appended in ABI 8: the current song's length from the file itself, in ms,
    // which PSID v5 files may carry; 0 when it has none. HVSC's Songlengths.md5
    // takes precedence where it has an entry.
    uint32_t songLengthMs;
} SidFpTuneInfo;


typedef struct SidFpDebugInfo
{
    uint64_t callbackCount;
    uint64_t renderChunkCount;
    int32_t lastPlayFrames;
    int32_t lastMixedSamples;
    int32_t lastBufferBytes;
    int32_t lastDeviceStartResult;
    int32_t playing;
    uint32_t installedSids;
    uint32_t queueSamples;   // samples buffered in the PCM ring
    uint32_t underruns;      // live callbacks that found too little buffered audio
    char lastError[256];
    // Appended in ABI 6: the largest sample magnitude in the last block handed to
    // the device, after volume scaling. 0 when paused or silent.
    int32_t outputPeak;
    // Appended in ABI 11: how often the output device was reopened because it asked
    // for audio far too slowly while playing. Never reset.
    uint32_t deviceRestarts;
    // ABI 16: lifetime maxima in microseconds, excluding intentional pauses.
    uint32_t maxCallbackGapUs;
    uint32_t maxLiveRenderUs;
    // ABI 17: cache playback, counted separately from the live ring.
    uint32_t pcmWaits;        // callbacks waiting for a seek or resumed mix
    uint32_t pcmUnderruns;    // other short blocks while audio is still rendering
    uint32_t pcmEnds;         // stops at the cache's end, including a final partial cache
} SidFpDebugInfo;

typedef struct SidFpCacheInfo
{
    int32_t enabled;
    int32_t rendering;
    int32_t complete;
    int32_t playingFromCache;
    uint32_t renderedMs;
    uint32_t totalMs;
    uint32_t positionMs;
    uint64_t renderedSamples;
    uint64_t totalSamples;
    int32_t lastResult;
    char wavPath[512];
    char lastError[256];
} SidFpCacheInfo;

// A comparison of the player's settings with other ones, see sidfp_compare_start.
typedef struct SidFpCompareInfo
{
    int32_t active;          // a comparison was started for the tune as it is loaded
    int32_t heardOther;      // the other settings are what plays
    int32_t rendering;
    int32_t complete;
    uint32_t renderedMs;     // of the other settings' render
    int32_t lastResult;      // as SidFpCacheInfo.lastResult
    int32_t measured;        // differenceDb holds a value
    float differenceDb;      // how much louder the other settings are, before matching
    char lastError[256];
} SidFpCompareInfo;


typedef struct SidFpSettings
{
    int32_t emulationEngine;            // 0 ReSIDfp/libresidfp, 1 SIDLite/cRSID
    int32_t defaultC64Model;             // 0 PAL, 1 NTSC, 2 OLD_NTSC, 3 DREAN, 4 PAL_M
    int32_t forceC64Model;
    int32_t defaultSidModel;             // 0 MOS6581, 1 MOS8580
    int32_t forceSidModel;
    int32_t digiBoost;
    int32_t ciaModel;                    // 0 MOS6526, 1 MOS8521, 2 MOS6526W4485
    int32_t samplingMethod;              // 0 INTERPOLATE, 1 RESAMPLE_INTERPOLATE
    int32_t powerOnDelay;                // -1 libsidplayfp default/random, otherwise 0..0x1fff
    uint16_t secondSidAddress;           // 0 = tune/default
    uint16_t thirdSidAddress;            // 0 = tune/default
    double filter6581Curve;              // 0.0 dark .. 1.0 bright
    double filter6581Range;              // 0.0 dark .. 1.0 bright
    double filter8580Curve;              // 0.0 dark .. 1.0 bright
    // 6581 filter caps: 0 the standard 470pF, 1 the old 2200pF of ASSY 326298,
    // 2 the 330pF "Galway" ones. 0 and 1 mean what enableOld6581Caps, its name
    // before ABI 7, meant.
    int32_t caps6581;
    int32_t combinedWaveformsStrength;   // 0 average, 1 weak, 2 strong
    // ReSIDfp tunables added in libsidplayfp 3.1 (needs libresidfp >= 1.2).
    // Appended at the end on purpose: every field above keeps its old offset,
    // so a half-rebuilt tree misreads only this tail instead of corrupting
    // caps6581/combinedWaveformsStrength.
    double dacLeakage;                   // 0.0 none .. 1.0 standard leakage (default 1.0)
    double offset6581;                   // 0.0 average digis .. 1.0 loud digis (default 1.0)
    double dcbRes;                       // 0.0 ~1.6Hz .. 1.0 ~16Hz DC blocker (default 0.0)
    // Appended in ABI 7: libresidfp's background noise, 0 none .. 8 (default 5).
    int32_t noiseLevel;
    // Appended in ABI 9, in what was padding: non-zero for the stronger 6581 pulse
    // and sawtooth combination of libresidfp 1.3 (default 0).
    int32_t strongPulseSaw;
    // Appended in ABI 13, for either engine: 0 plays every voice past the SID's
    // filter (default 1).
    int32_t filterEnabled;
    // Appended in ABI 13: non-zero clears the X and Y registers before a tune's init
    // routine, for the few that wrongly rely on it (default 0).
    int32_t clearXyBeforeInit;
} SidFpSettings;

// Result codes. Commands return 0 on success unless otherwise documented
// (cache_cancel can report a held cursor). Failures have negative codes.
// sidfp_last_error describes the most recent failure.
//   -1         invalid handle
//   -10..-18   tune load and engine configuration (-18: a BASIC tune without
//              the KERNAL and BASIC ROMs it needs)
//   -20, -21   tune info
//   -30..-33   playback start
//   -40        stop and reset
//   -50..-53   subtune selection
//   -60        debug info
//   -70..-72   settings
//   -80..-87   PCM cache API (-86: the cache has not reached the live position
//              yet; -87: it ends, or will end, before that position)
//   -89        another WAV destination is already attached to this render
//   -100..-103 comparison of two settings (-101: none was started; -86 and -87 as for
//              the cache)
//   -200       a C++ exception was caught at the ABI boundary
//
// SidFpCacheInfo.lastResult is a SEPARATE space filled by the render worker, with
// SidFpCacheInfo.lastError carrying the text:
//   0          success
//   1          cancelled by the caller
//   -90..-96   render worker failures (tune parse, load, config, play, mix overrun,
//              no samples, WAV write)
//   -97, -98   out of memory, unknown exception
#define SIDFP_RESULT_EXCEPTION (-200)

// ABI handshake. Bumped whenever a struct passed across this boundary changes
// shape or an export is added. The managed side checks it once at startup so a stale bridge DLL next
// to the executable fails loudly instead of reading past the end of a struct.
#define SIDFP_ABI_VERSION 18

SIDFP_API int32_t sidfp_abi_version(void);

// Sizes of every struct that crosses this boundary by raw pointer. The managed
// side compares each against Marshal.SizeOf at startup, because the bridge fills
// them with a memset plus field writes and a layout disagreement would otherwise
// scribble past the end of a CLR-allocated struct with nothing reporting it.
SIDFP_API int32_t sidfp_settings_size(void);
SIDFP_API int32_t sidfp_tune_info_size(void);
SIDFP_API int32_t sidfp_debug_info_size(void);
SIDFP_API int32_t sidfp_cache_info_size(void);
SIDFP_API int32_t sidfp_compare_info_size(void);

// Why the most recent sidfp_create returned null. That call cannot report through
// sidfp_last_error, because the failure destroys the object that owns the error
// buffer. The usual cause is that no audio output device could be opened.
SIDFP_API const char* sidfp_last_create_error(void);

SIDFP_API SidFpHandle sidfp_create(
    int32_t sampleRate,
    int32_t stereo,
    const uint8_t* kernalRom,
    int32_t kernalLength,
    const uint8_t* basicRom,
    int32_t basicLength,
    const uint8_t* chargenRom,
    int32_t chargenLength);

SIDFP_API void sidfp_destroy(SidFpHandle handle);

SIDFP_API int32_t sidfp_load_memory(
    SidFpHandle handle,
    const uint8_t* sidData,
    int32_t sidDataLength,
    int32_t subtune);

SIDFP_API int32_t sidfp_get_tune_info(SidFpHandle handle, SidFpTuneInfo* info);
// Zero-based installed SID. The base includes an applied address override,
// whereas sidfp_get_tune_info reports the header's declarations.
// Models are 6581, 8580, -1 (any) or 0 (unknown).
// PSID v5 can declare up to fifteen without changing the original info struct.
SIDFP_API int32_t sidfp_get_chip_info(SidFpHandle handle, uint32_t chip, uint16_t* base, int32_t* requested, int32_t* effective);
SIDFP_API int32_t sidfp_play(SidFpHandle handle);
SIDFP_API int32_t sidfp_pause(SidFpHandle handle);
SIDFP_API int32_t sidfp_stop(SidFpHandle handle);
SIDFP_API int32_t sidfp_set_subtune(SidFpHandle handle, int32_t subtune);
SIDFP_API int32_t sidfp_is_playing(SidFpHandle handle);
SIDFP_API uint32_t sidfp_time_ms(SidFpHandle handle);
SIDFP_API void sidfp_set_volume(SidFpHandle handle, float volume);
SIDFP_API int32_t sidfp_get_debug_info(SidFpHandle handle, SidFpDebugInfo* info);
SIDFP_API int32_t sidfp_get_settings(SidFpHandle handle, SidFpSettings* settings);
SIDFP_API int32_t sidfp_set_settings(SidFpHandle handle, const SidFpSettings* settings);
// Zero requests the three-minute default. Positive durations use whole
// frames, up to one hour. A restart of the same interrupted job reuses its
// prefix and keeps the playback position, including when adding a WAV.
// Repeating the same destination is a no-op. A second destination on
// the same running job fails with -89 and leaves the original export intact.
SIDFP_API int32_t sidfp_cache_start(SidFpHandle handle, uint32_t targetMs, const char* wavPath);
// If the old mix is still playing beyond the new mix's end, cancellation
// pauses there and returns 1. Play resumes the new render at the saved cursor.
SIDFP_API int32_t sidfp_cache_cancel(SidFpHandle handle);
SIDFP_API int32_t sidfp_cache_get_info(SidFpHandle handle, SidFpCacheInfo* info);
// Terminal state of the most recently finished WAV job, retained across
// cache replacement. All zero before the first export. Never waits for a job.
SIDFP_API int32_t sidfp_cache_get_last_export(SidFpHandle handle, SidFpCacheInfo* info);
SIDFP_API int32_t sidfp_cache_seek_ms(SidFpHandle handle, uint32_t positionMs);
SIDFP_API int32_t sidfp_cache_set_playback(SidFpHandle handle, int32_t enabled);

// Switches from live playback to the cache at exactly the sample being played,
// between two device blocks: the cache renders the same samples as the live
// engine, from the same power-on delay. Waits up to 250 ms for the device. -86
// when the cache has not been rendered that far yet, -87 when it never will be:
// the render is complete, was cancelled, or is for a length that ends before the
// live position.
SIDFP_API int32_t sidfp_cache_take_over(SidFpHandle handle);

// Mutes voices, in the live emulation and in every cache render started after it.
// Four bits for each SID chip, the first chip's lowest: voices 1 to 3, then the
// samples played through the volume register. A voice falls silent, and comes
// back, with its next note. Loading a tune turns every voice on again; subtune
// and settings changes keep the mask. A cache that is playing goes on until a new
// render with the changed voices has reached the position.
SIDFP_API int32_t sidfp_set_muted_voices(SidFpHandle handle, uint32_t mask);
// The wide entry point addresses all 60 voices. The original one keeps its
// three-chip contract for callers using the older mask.
SIDFP_API int32_t sidfp_set_muted_voices64(SidFpHandle handle, uint64_t mask);

// Compares two settings of the tune that is loaded. Start renders it a second time,
// with other settings, beside the PCM cache; nothing changes in what is heard. Select
// then changes over to them (other != 0) or back, at the very position being played,
// from live playback too, and scales the louder render down to the loudness of the
// other. Fails with -86 while the render it turns to has not reached the position, and
// -87 when it never will. Seeking, the cache's position and its playing flag follow
// whichever is heard. End goes back to the player's own settings and drops the other
// render. If A cannot reach B's position, End resumes the live engine where
// it was left. Select A first to require a position-preserving transition.
// Replacing the settings of B while listening to B is rejected (-103).
//
// Both use the same power-on delay unless the other settings fix one. Starting again
// with the voices muted differently keeps what is playing until the new render has
// reached it.
SIDFP_API int32_t sidfp_compare_start(SidFpHandle handle, const SidFpSettings* other, uint32_t targetMs);
SIDFP_API int32_t sidfp_compare_select(SidFpHandle handle, int32_t other);
SIDFP_API int32_t sidfp_compare_end(SidFpHandle handle);
SIDFP_API int32_t sidfp_compare_get_info(SidFpHandle handle, SidFpCompareInfo* info);

// miniaudio's name for the backend the output device was last opened on, for
// display: "WASAPI", "PulseAudio", "ALSA", ... "Null" when no audio device could
// be opened and playback is silent. A static string, never null.
SIDFP_API const char* sidfp_audio_backend(SidFpHandle handle);

SIDFP_API const char* sidfp_last_error(SidFpHandle handle);

// What sidfp_unpack_7z returns.
#define SIDFP_UNPACK_OK 0
#define SIDFP_UNPACK_CANCELLED 1
#define SIDFP_UNPACK_UNREADABLE -1
#define SIDFP_UNPACK_DAMAGED -2
#define SIDFP_UNPACK_UNSUPPORTED -3
#define SIDFP_UNPACK_NO_MEMORY -4

// Called for each file, with its path in the archive (UTF-16, nameLength units) and
// its contents, valid during the call. In between, with name and data null, size is
// the position reached in the archive. Anything but 0 ends the unpacking.
typedef int32_t (*SidFpUnpackCallback)(
    void* context,
    const uint16_t* name,
    int32_t nameLength,
    const uint8_t* data,
    uint64_t size);

// Unpacks a .7z archive in memory, one solid block at a time, and checks every
// file's CRC. Needs no player. archivePath is UTF-8.
SIDFP_API int32_t sidfp_unpack_7z(const char* archivePath, SidFpUnpackCallback callback, void* context);
