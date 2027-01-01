#include "wav_writer.h"

#include <chrono>
#include <filesystem>
#include <fstream>
#include <iostream>

namespace fs = std::filesystem;

// Exercise the worker's publication boundary without trying to hit the
// last render chunk with a timer. The cancelled worker returns 0 without
// taking the attached path, even if it just appended every sample.
using sidfp::detail::cacheRenderResult;
static_assert(cacheRenderResult(0, true, "export.wav", "") == 1);
static_assert(cacheRenderResult(0, true, "export.wav", "export.wav") == 0);
static_assert(cacheRenderResult(0, true, "", "") == 0);
static_assert(cacheRenderResult(0, false, "", "") == 1);
static_assert(cacheRenderResult(-96, true, "export.wav", "export.wav") == -96);
static_assert(cacheRenderResult(1, true, "export.wav", "export.wav") == 1);

int main()
{
    const auto nonce = std::chrono::steady_clock::now().time_since_epoch().count();
    const fs::path test = "wav-cancel-" + std::to_string(nonce);
    if (!fs::create_directory(test))
        return 1;
    const auto target = test / "export.wav";
    {
        std::ofstream original(target, std::ios::binary);
        original << "earlier export";
        original.close();
        if (!original)
            return 1;
    }

    // Empty PCM still writes, flushes and closes the header. It skips every
    // per-chunk cancellation check, isolating the last check before rename
    // without a timing race or a test hook in the shared library.
    const std::atomic<bool> cancel{true};
    std::string error;
    const auto result = sidfp::detail::writeWavFile(target.u8string(), {}, {48000, 2}, error, &cancel);
    std::ifstream after(target, std::ios::binary);
    std::string contents;
    std::getline(after, contents);
    after.close();
    fs::remove(target);
    if (result != sidfp::detail::WavResult::Cancelled || error != "WAV export cancelled."
        || contents != "earlier export" || !fs::is_empty(test))
    {
        std::cerr << "Cancellation failed to preserve the existing WAV or remove the partial file. " << error << '\n';
        return 1;
    }
    // The writer fails to open a missing directory before it ever
    // checks the cancellation flag. Preserve the actual failure.
    if (sidfp::detail::writeWavFile((test / "missing" / "fail.wav").u8string(), {}, {48000, 2}, error, &cancel)
        != sidfp::detail::WavResult::Failed)
        return 1;
    fs::remove(test);
    return 0;
}
