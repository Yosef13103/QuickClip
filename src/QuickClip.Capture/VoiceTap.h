// A bounded copy of one already-recorded microphone stem for voice clipping.
#pragma once

#include <algorithm>
#include <atomic>
#include <cstdint>
#include <mutex>
#include <vector>

namespace qc
{
    /// One channel at 48 kHz from a microphone track the user already chose to record, for the voice clip listener.
    /// It opens no device of its own: the audio thread hands it the stem's interleaved stereo samples after taking them
    /// for the encoder. Nothing is kept or allocated while it is closed. The audio thread never waits for it: when the
    /// reader holds the lock the block is counted as dropped. When full, the oldest samples are dropped.
    class VoiceTap
    {
    public:
        /// About 4 s at 48 kHz, matching the listener's own queue bound.
        static constexpr size_t Capacity = 4 * 48000;

        /// Starts empty for a new reader; `token` (non-zero, never reused) is what that reader must present.
        /// An earlier reader's token stops working.
        void Open(int64_t token)
        {
            std::lock_guard guard(lock_);
            ring_.assign(Capacity, 0.0f);
            head_ = count_ = 0;
            dropped_ = 0;
            busyDropped_.store(0, std::memory_order_relaxed);
            token_ = token;
            open_.store(token != 0, std::memory_order_release);
        }

        /// Forgets everything and frees the buffer, if `token` is the current reader's.
        bool Close(int64_t token)
        {
            std::lock_guard guard(lock_);
            if (token == 0 || token != token_) return false;
            open_.store(false, std::memory_order_release);
            std::vector<float>().swap(ring_);
            head_ = count_ = 0;
            dropped_ = 0;
            token_ = 0;
            return true;
        }

        bool IsOpen() const { return open_.load(std::memory_order_acquire); }

        /// Audio thread: averages each stereo pair into the ring. Never blocks.
        void Push(const float* stereo, size_t frames)
        {
            if (!stereo || frames == 0 || !IsOpen()) return;
            std::unique_lock guard(lock_, std::try_to_lock);
            if (!guard.owns_lock())
            {
                busyDropped_.fetch_add(static_cast<int64_t>(frames), std::memory_order_relaxed);
                return;
            }
            if (!open_.load(std::memory_order_relaxed) || ring_.size() != Capacity) return;
            if (frames > Capacity)
            {
                dropped_ += static_cast<int64_t>(frames - Capacity);
                stereo += (frames - Capacity) * 2;
                frames = Capacity;
            }
            if (count_ + frames > Capacity)
            {
                size_t over = count_ + frames - Capacity;
                head_ = (head_ + over) % Capacity;
                count_ -= over;
                dropped_ += static_cast<int64_t>(over);
            }
            size_t tail = (head_ + count_) % Capacity;
            for (size_t i = 0; i < frames; i++)
            {
                ring_[tail] = 0.5f * (stereo[2 * i] + stereo[2 * i + 1]);
                if (++tail == Capacity) tail = 0;
            }
            count_ += frames;
        }

        /// Reader: moves up to `capacity` of the oldest samples out; `dropped` gets the samples lost since the last read.
        /// Returns -1 when closed or when `token` is not the current reader's.
        int Read(int64_t token, float* out, int capacity, int64_t& dropped)
        {
            dropped = 0;
            if (!out || capacity <= 0) return 0;
            std::lock_guard guard(lock_);
            if (!open_.load(std::memory_order_relaxed) || token == 0 || token != token_ || ring_.size() != Capacity) return -1;
            size_t n = std::min(count_, static_cast<size_t>(capacity));
            size_t first = std::min(n, Capacity - head_);
            std::copy_n(ring_.data() + head_, first, out);
            std::copy_n(ring_.data(), n - first, out + first);
            head_ = (head_ + n) % Capacity;
            count_ -= n;
            dropped = dropped_ + busyDropped_.exchange(0, std::memory_order_relaxed);
            dropped_ = 0;
            return static_cast<int>(n);
        }

        size_t AllocatedSamples()
        {
            std::lock_guard guard(lock_);
            return ring_.capacity();
        }

        /// Tests: holds the reader's lock, as a read in progress would.
        std::unique_lock<std::mutex> TestHold() { return std::unique_lock(lock_); }

    private:
        std::mutex lock_;
        std::atomic<bool> open_{ false };
        std::vector<float> ring_;
        size_t head_ = 0, count_ = 0;
        int64_t dropped_ = 0, token_ = 0;
        std::atomic<int64_t> busyDropped_{ 0 };
    };
}
