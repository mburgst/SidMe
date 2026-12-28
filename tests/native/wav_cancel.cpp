#include "wav_writer.h"

#include <chrono>
#include <filesystem>
#include <fstream>
#include <iostream>

namespace fs = std::filesystem;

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
    const bool written = sidfp::detail::writeWavFile(target.u8string(), {}, {48000, 2}, error, &cancel);
    std::ifstream after(target, std::ios::binary);
    std::string contents;
    std::getline(after, contents);
    after.close();
    fs::remove(target);
    if (written || error != "WAV export cancelled." || contents != "earlier export" || !fs::is_empty(test))
    {
        std::cerr << "Cancellation failed to preserve the existing WAV or remove the partial file. " << error << '\n';
        return 1;
    }
    fs::remove(test);
    return 0;
}
