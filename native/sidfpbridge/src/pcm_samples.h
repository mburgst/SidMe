#pragma once

#include <algorithm>
#include <cassert>
#include <cstddef>
#include <cstdint>
#include <memory>
#include <stdexcept>
#include <utility>
#include <vector>

namespace sidfp::detail
{
    /// Append-only PCM. The worker allocates and writes outside the callback
    /// mutex. Only publication of a new prefix needs that mutex. A cancelled
    /// render retains the prefix and at most one partially used block.
    class PcmSamples
    {
    public:
        static constexpr size_t BlockSamples = 65536; // 128 KiB, whole stereo frames

        /// Called by the sole writer before appending. The small directory is
        /// fixed once the first sample is visible. Resuming keeps every block.
        void prepare(size_t target)
        {
            if (size_ == 0)
            {
                blocks_.resize((target + BlockSamples - 1) / BlockSamples);
                target_ = target;
            }
            assert(target == target_);
        }

        /// Write only beyond the visible prefix. On allocation failure size_
        /// still ends at a whole emulation chunk, safe for another resume.
        void stage(const int16_t* input, size_t count)
        {
            if (count > target_ - size_)
                throw std::length_error("PCM render exceeds cache target.");
            size_t pos = size_;
            while (count != 0)
            {
                const size_t offset = pos % BlockSamples;
                auto& block = blocks_[pos / BlockSamples];
                if (!block)
                {
                    // The last block can be short. Do not zero samples that
                    // the worker fills before a reader can reach them.
                    block.reset(new int16_t[std::min(BlockSamples, target_ - pos)]);
                }
                const size_t run = std::min(count, BlockSamples - offset);
                std::copy_n(input, run, block.get() + offset);
                input += run;
                pos += run;
                count -= run;
            }
            staged_ = pos;
        }

        void publish() noexcept { size_ = staged_; }
        bool empty() const noexcept { return size_ == 0; }
        size_t size() const noexcept { return size_; }

        /// Adopt the first target_ samples from a complete, longer mix.
        /// Prepare this (empty) directory before taking the callback lock.
        /// Free the old directory and surplus blocks after releasing it.
        void takePrefix(PcmSamples& longer) noexcept
        {
            assert(empty() && target_ < longer.size());
            for (size_t i = 0; i < blocks_.size(); ++i)
                blocks_[i].swap(longer.blocks_[i]);
            size_ = staged_ = target_;
            longer.size_ = longer.staged_ = 0;
        }

        /// Usable sample storage allocated so far, excluding the directory and
        /// any unused tail of the last block after shortening a complete mix.
        size_t capacity() const noexcept
        {
            size_t allocated = 0;
            for (const auto& block : blocks_)
            {
                if (!block)
                    break;
                allocated += BlockSamples;
            }
            return std::min(target_, allocated);
        }

        /// The contiguous portion of a read starting at pos.
        struct Run { const int16_t* data; size_t count; };
        Run read(size_t pos, size_t count) const noexcept
        {
            assert(pos < size_ && count <= size_ - pos);
            return {blocks_[pos / BlockSamples].get() + pos % BlockSamples,
                    std::min(count, BlockSamples - pos % BlockSamples)};
        }

        int16_t operator[](size_t pos) const noexcept
        {
            assert(pos < size_);
            return blocks_[pos / BlockSamples][pos % BlockSamples];
        }

        void swap(PcmSamples& other) noexcept
        {
            blocks_.swap(other.blocks_);
            std::swap(target_, other.target_);
            std::swap(staged_, other.staged_);
            std::swap(size_, other.size_);
        }

    private:
        std::vector<std::unique_ptr<int16_t[]>> blocks_;
        size_t target_ = 0;
        size_t staged_ = 0;
        size_t size_ = 0;
    };
}
