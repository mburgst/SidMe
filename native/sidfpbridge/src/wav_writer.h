#pragma once

#include <atomic>
#include <cstdint>
#include <string>

#include "bridge_common.h"
#include "pcm_samples.h"

namespace sidfp::detail
{
    // The writer knows whether it actually observed cancellation. A
    // later request must never turn a completed I/O error into a cancel.
    enum class WavResult : int { Success = 0, Cancelled = 1, Failed = -96 };

    /// Writes interleaved int16 samples as a canonical 44-byte-header PCM WAV.
    ///
    /// An empty path is a successful no-op. The path is UTF-8. The samples go to
    /// a separate sibling .part file in chunks, stopping early when cancel becomes true,
    /// and only a complete file replaces <path>. On cancellation or any I/O
    /// failure the partial file is removed and error says why, so a file at <path>
    /// always holds what its header claims, and an earlier export there survives
    /// a failed or cancelled one.
    WavResult writeWavFile(
        const std::string& path,
        const PcmSamples& samples,
        const AudioFormat& format,
        std::string& error,
        const std::atomic<bool>* cancel = nullptr);
}
