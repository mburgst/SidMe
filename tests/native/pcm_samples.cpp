#include "wav_writer.h"

#include <chrono>
#include <filesystem>
#include <fstream>
#include <iostream>
#include <vector>

namespace fs = std::filesystem;
using sidfp::detail::PcmSamples;

int main()
{
    constexpr size_t block = PcmSamples::BlockSamples;
    constexpr size_t limit = 600 * 48000 * 2;
    PcmSamples samples;
    samples.prepare(limit);
    if (!samples.empty() || samples.capacity() != 0)
        return 1;

    // Deterministic values across the first two boundaries. Rendering may
    // be cancelled after any publication, even in the middle of a block.
    std::vector<int16_t> pcm(2 * block + 174);
    for (size_t i = 0; i < pcm.size(); ++i)
        pcm[i] = static_cast<int16_t>(static_cast<int>(i % 30011) - 15000);
    samples.stage(pcm.data(), block - 2);
    if (!samples.empty())
        return 1;
    samples.publish();
    if (samples.capacity() != block || samples.size() != block - 2)
        return 1;
    std::cout << "600 s target: " << limit * 2 << " bytes, cancelled prefix: "
              << samples.size() * 2 << " bytes, allocated PCM: " << samples.capacity() * 2 << " bytes\n";

    const auto* prefix = samples.read(0, samples.size()).data;
    samples.prepare(limit);
    samples.stage(pcm.data() + samples.size(), 8);
    if (samples.size() != block - 2 || samples[block - 3] != pcm[block - 3])
        return 1;
    samples.publish();
    if (samples.capacity() != 2 * block || samples.size() != block + 6
        || samples.read(0, samples.size()).data != prefix
        || samples.read(block - 2, 8).count != 2 || samples[block] != pcm[block])
        return 1;

    // Retain the old mix while the new one arrives in unrelated chunks.
    PcmSamples previous;
    previous.swap(samples);
    samples.prepare(pcm.size());
    while (samples.size() != pcm.size())
    {
        const size_t count = std::min<size_t>(1994, pcm.size() - samples.size());
        samples.stage(pcm.data() + samples.size(), count);
        samples.publish();
    }
    if (samples.capacity() != pcm.size() || previous.read(0, 1).data != prefix)
        return 1;

    const auto nonce = std::chrono::steady_clock::now().time_since_epoch().count();
    const fs::path file = "pcm-blocks-" + std::to_string(nonce) + ".wav";
    std::string error;
    if (sidfp::detail::writeWavFile(file.u8string(), samples, {48000, 2}, error) != sidfp::detail::WavResult::Success)
    {
        std::cerr << error << '\n';
        return 1;
    }
    std::ifstream input(file, std::ios::binary);
    input.seekg(44);
    std::vector<int16_t> written(pcm.size());
    input.read(reinterpret_cast<char*>(written.data()), static_cast<std::streamsize>(written.size() * sizeof(int16_t)));
    const bool match = input && written == pcm && input.peek() == std::char_traits<char>::eof();
    input.close();
    fs::remove(file);
    if (!match)
        return 1;

    // A cut inside a block, at a boundary and just before a boundary.
    // No PCM is copied and no sample beyond the new end is exposed.
    const auto* start = samples.read(0, 1).data;
    for (size_t count : {block + 2, block, block - 2})
    {
        PcmSamples shorter;
        shorter.prepare(count);
        shorter.takePrefix(samples);
        shorter.swap(samples);
        if (samples.size() != count || samples.capacity() != count
            || samples.read(0, 1).data != start || samples[count - 1] != pcm[count - 1])
            return 1;
    }
    return 0;
}
