#pragma once

#include <algorithm>
#include <atomic>
#include <cassert>
#include <cstddef>
#include <cstdint>
#include <cstring>
#include <vector>

namespace sidfp::detail
{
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

        /// Fill the shortfall before handing a cold ring to the device.
        /// Budget only the initial gap: a redundant Play while already live
        /// must never chase the reader indefinitely. Serialise with the producer.
        template <class Render>
        bool prime(size_t target, Render render)
        {
            std::vector<int16_t> chunk;
            size_t needed = target - std::min(target, available());
            while (needed != 0)
            {
                if (!render(chunk) || chunk.empty() || write(chunk.data(), chunk.size()) != chunk.size())
                    return false;
                needed -= std::min(needed, chunk.size());
            }
            return true;
        }

        /// Samples the consumer has taken since the last clear(): how far into the
        /// rendered stream the device has played. The ring is cleared with the
        /// engine, so for the live ring this is the position since the tune started.
        size_t readCount() const { return readPos_.load(std::memory_order_acquire); }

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
}
