#include "tune_info.h"

#include <sidplayfp/SidInfo.h>
#include <sidplayfp/SidTune.h>
#include <sidplayfp/SidTuneInfo.h>

#include "bridge_common.h"

namespace sidfp::detail
{
    namespace
    {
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
    }

    void fillTuneInfo(SidFpTuneInfo& target, SidTune& tune, const SidTuneInfo& info, const SidInfo& playerInfo)
    {
        target.valid = 1;

        copyText(target.title, info.numberOfInfoStrings() > 0 ? info.infoString(0) : "");
        copyText(target.author, info.numberOfInfoStrings() > 1 ? info.infoString(1) : "");
        copyText(target.released, info.numberOfInfoStrings() > 2 ? info.infoString(2) : "");
        copyText(target.format, info.formatString());
        copyText(target.clock, clockToString(info.clockSpeed()));
        copyText(target.compatibility, compatibilityToString(info.compatibility()));
        copyText(target.sidModel1, modelToString(info.sidModel(0)));
        copyText(target.sidModel2, modelToString(info.sidModel(1)));
        copyText(target.sidModel3, modelToString(info.sidModel(2)));

        const char* md5 = tune.createMD5New();
        copyText(target.md5, md5 != nullptr ? md5 : "");

        // SidInfo carries what Player::sidCreate actually installed after
        // applying the default and force settings, which is what is being
        // heard. A large share of HVSC declares UNKNOWN or ANY instead.
        const unsigned int installed = playerInfo.numberOfSIDs();
        target.installedSids = static_cast<int32_t>(installed);
        copyText(target.effectiveSidModel1, installed > 0 ? modelToString(playerInfo.sidModel(0)) : "-");
        copyText(target.effectiveSidModel2, installed > 1 ? modelToString(playerInfo.sidModel(1)) : "-");
        copyText(target.effectiveSidModel3, installed > 2 ? modelToString(playerInfo.sidModel(2)) : "-");

        // Only PSID v5 files carry one; 0 otherwise.
        target.songLengthMs = info.songLength(info.currentSong());

        copyText(target.speed, playerInfo.speedString());
        copyText(target.kernalRom, playerInfo.kernalDesc());
        copyText(target.basicRom, playerInfo.basicDesc());
        copyText(target.chargenRom, playerInfo.chargenDesc());

        target.songs = static_cast<int32_t>(info.songs());
        target.startSong = static_cast<int32_t>(info.startSong());
        target.currentSong = static_cast<int32_t>(info.currentSong());
        target.sidChips = static_cast<int32_t>(info.sidChips());
        target.sidBase1 = info.sidChipBase(0);
        target.sidBase2 = info.sidChipBase(1);
        target.sidBase3 = info.sidChipBase(2);
        target.loadAddress = info.loadAddr();
        target.initAddress = info.initAddr();
        target.playAddress = info.playAddr();
        target.dataFileLength = info.dataFileLen();
        target.c64DataLength = info.c64dataLen();
    }
}
