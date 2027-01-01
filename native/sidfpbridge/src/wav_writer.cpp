#include "wav_writer.h"

#include <algorithm>
#include <filesystem>
#include <fstream>
#include <system_error>

#ifdef _WIN32
#include <chrono>
#include <process.h>
#include <thread>
#else
#include <unistd.h>
#endif

namespace sidfp::detail
{
    namespace
    {
        // The window and terminal can export the same tune at once. A shared
        // .part file let either writer truncate, rename or discard the other's
        // output. Keep the name short, including for a long destination name.
        std::filesystem::path partialPath(const std::filesystem::path& target)
        {
#ifdef _WIN32
            const auto pid = _getpid();
#else
            const auto pid = getpid();
#endif
            static std::atomic<uint64_t> next{0};
            const auto number = next.fetch_add(1, std::memory_order_relaxed);
            return target.parent_path() / (".sidme-" + std::to_string(pid) + "-" + std::to_string(number) + ".part");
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

        // Close before removing: on Windows the delete fails while the handle is
        // open, which would leave a truncated file whose header claims the full
        // length.
        void discard(std::ofstream& stream, const std::filesystem::path& partial)
        {
            stream.close();
            std::error_code ignored;
            std::filesystem::remove(partial, ignored);
        }
    }

    WavResult writeWavFile(
        const std::string& path,
        const PcmSamples& samples,
        const AudioFormat& format,
        std::string& error,
        const std::atomic<bool>* cancel)
    {
        if (path.empty())
            return WavResult::Success;

        const uint64_t dataBytes64 = static_cast<uint64_t>(samples.size()) * sizeof(int16_t);
        if (dataBytes64 > 0xffffffffull - 44ull)
        {
            error = "WAV export would exceed classic RIFF/WAV 4 GB size limit.";
            return WavResult::Failed;
        }

        // The managed side marshals this as UTF-8, but a narrow std::ofstream goes
        // through fopen, which reads the bytes in the process ANSI code page. On a
        // profile such as C:\Users\Mueller (with an umlaut) the open simply failed.
        // A filesystem::path carries the wide form on Windows, and is a no-op
        // everywhere else.
        //
        // Written beside the target and renamed over it at the end. Truncating the
        // target first meant that exporting the same subtune again, after a
        // settings change say, destroyed the earlier good file the moment the new
        // export failed or was cancelled.
        const std::filesystem::path target = std::filesystem::u8path(path);
        const std::filesystem::path partial = partialPath(target);

        std::ofstream stream(partial, std::ios::binary | std::ios::trunc);
        if (!stream)
        {
            error = "Could not create WAV cache file: " + path;
            return WavResult::Failed;
        }

        const uint32_t dataBytes = static_cast<uint32_t>(dataBytes64);
        const uint32_t riffSize = 36u + dataBytes;
        const uint16_t audioFormatPcm = 1;
        const uint16_t bitsPerSample = 16;
        const uint16_t blockAlign = static_cast<uint16_t>(format.channels * sizeof(int16_t));
        const uint32_t byteRate = static_cast<uint32_t>(format.sampleRate * blockAlign);

        stream.write("RIFF", 4);
        writeLE32(stream, riffSize);
        stream.write("WAVE", 4);
        stream.write("fmt ", 4);
        writeLE32(stream, 16);
        writeLE16(stream, audioFormatPcm);
        writeLE16(stream, static_cast<uint16_t>(format.channels));
        writeLE32(stream, static_cast<uint32_t>(format.sampleRate));
        writeLE32(stream, byteRate);
        writeLE16(stream, blockAlign);
        writeLE16(stream, bitsPerSample);
        stream.write("data", 4);
        writeLE32(stream, dataBytes);

        // Write in chunks and honour cancellation between them. A single blocking
        // write of up to 691 MB made every caller that cancels the render -- the X
        // key, loading a tune, changing subtune or settings, and shutdown -- block
        // for its whole duration.
        for (size_t offset = 0; offset < samples.size() && stream; )
        {
            if (cancel != nullptr && cancel->load(std::memory_order_acquire))
            {
                discard(stream, partial);
                error = "WAV export cancelled.";
                return WavResult::Cancelled;
            }

            const auto run = samples.read(offset, samples.size() - offset);
            stream.write(reinterpret_cast<const char*>(run.data), static_cast<std::streamsize>(run.count * sizeof(int16_t)));
            offset += run.count;
        }

        // flush() forces the final buffer out; without it a full disk surfaced only
        // when the stream was destroyed, long after this reported success. A failed
        // write is discarded like a cancelled one: the header was written first and
        // claims the full length, so a partial file would look valid to other tools.
        stream.flush();
        if (!stream)
        {
            discard(stream, partial);
            error = "Failed while writing WAV cache file: " + path;
            return WavResult::Failed;
        }

        stream.close();
        if (!stream)
        {
            discard(stream, partial);
            error = "Failed while closing WAV cache file: " + path;
            return WavResult::Failed;
        }

        // A cancel during the final write, flush or close still wins. Once
        // rename succeeds the export has committed and must report success.
        if (cancel != nullptr && cancel->load(std::memory_order_acquire))
        {
            discard(stream, partial);
            error = "WAV export cancelled.";
            return WavResult::Cancelled;
        }

        // Replaces an existing file: libstdc++ uses MoveFileExW with
        // MOVEFILE_REPLACE_EXISTING on Windows, and rename(2) replaces atomically
        // elsewhere. A target held open by another program makes this fail, and
        // the export is then reported failed like any other write error.
        std::error_code renamed;
        std::filesystem::rename(partial, target, renamed);
#ifdef _WIN32
        // Two MoveFileExW calls finishing together can briefly exclude one
        // another. Retry only the final rename, up to 63 ms of requested sleep.
        // A persistent lock still fails without touching the old destination.
        for (int delay = 1; delay <= 32 && (renamed == std::errc::permission_denied
            || renamed == std::errc::device_or_resource_busy); delay *= 2)
        {
            std::this_thread::sleep_for(std::chrono::milliseconds(delay));
            if (cancel != nullptr && cancel->load(std::memory_order_acquire))
            {
                discard(stream, partial);
                error = "WAV export cancelled.";
                return WavResult::Cancelled;
            }
            std::filesystem::rename(partial, target, renamed);
        }
#endif
        if (renamed)
        {
            discard(stream, partial);
            error = "Could not replace WAV file " + path + ": " + renamed.message();
            return WavResult::Failed;
        }

        return WavResult::Success;
    }
}
