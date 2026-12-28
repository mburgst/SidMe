#pragma once

#include <atomic>
#include <cstdint>
#include <string>
#include <vector>

#include "bridge_common.h"

namespace sidfp::detail
{
    /// Writes interleaved int16 samples as a canonical 44-byte-header PCM WAV.
    ///
    /// An empty path is a successful no-op. The path is UTF-8. The samples go to
    /// a separate sibling .part file in chunks, stopping early when cancel becomes true,
    /// and only a complete file replaces <path>. On cancellation or any I/O
    /// failure the partial file is removed and error says why, so a file at <path>
    /// always holds what its header claims, and an earlier export there survives
    /// a failed or cancelled one.
    bool writeWavFile(
        const std::string& path,
        const std::vector<int16_t>& samples,
        const AudioFormat& format,
        std::string& error,
        const std::atomic<bool>* cancel = nullptr);
}
