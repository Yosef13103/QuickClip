// SPDX-License-Identifier: GPL-3.0-only
#include <cstdint>
#include <cstdlib>
#include <iostream>
#include <mutex>
#include <type_traits>

namespace
{
    struct Target
    {
        uint64_t window;
        uint64_t processCreated;
        uint64_t windowLifetime;
        uint32_t pid;
        uint32_t tid;
        bool operator==(const Target&) const = default;
    };

    struct FrameV1
    {
        uint32_t version;
        uint32_t bytes;
        uint64_t generation;
        uint64_t bindingHigh;
        uint64_t bindingLow;
        Target target;
        uint64_t sequence;
        uint64_t presentUs;
        bool operator==(const FrameV1&) const = default;
    };
    static_assert(sizeof(Target) == 32 && sizeof(FrameV1) == 80);
    static_assert(std::is_trivially_copyable_v<FrameV1>);

    // One authorized generation and one immutable, independently verified surface binding.
    // Live identity comes from the broker, never from the producer's frame stamp.
    class Admission
    {
    public:
        Admission(const FrameV1& session, uint64_t startedUs)
            : session_(session), lastActivityUs_(startedUs) {}

        bool BeforeCopy(const FrameV1& frame, const Target& live, uint64_t nowUs)
        {
            std::lock_guard lock(mutex_);
            if (!Check(frame, live, nowUs) || frame.sequence <= submitted_.sequence ||
                pending_.sequence != 0) return false;
            pending_ = frame;
            return true;
        }

        void DiscardCopy()
        {
            std::lock_guard lock(mutex_);
            pending_ = {};
        }

        template<class Submit>
        bool SubmitCopied(const FrameV1& frame, const Target& live, uint64_t nowUs, Submit submit)
        {
            std::lock_guard lock(mutex_);
            if (!Check(frame, live, nowUs) || frame != pending_) return false;
            pending_ = {};
            if (!submit())
            {
                active_ = false;
                return false;
            }
            submitted_ = frame;
            lastActivityUs_ = frame.presentUs;
            return true;
        }

        // The fixture represents one packet for the last submitted frame.
        // An encoder integration must tag buffered output with its encoder generation.
        template<class Insert>
        bool InsertPacket(const FrameV1& origin, const Target& live, uint64_t nowUs, Insert insert)
        {
            std::lock_guard lock(mutex_);
            if (!Check(origin, live, nowUs) || origin != submitted_ || origin.sequence <= published_) return false;
            insert();
            published_ = origin.sequence;
            return true;
        }

        bool Poll(const Target& live, uint64_t nowUs)
        {
            std::lock_guard lock(mutex_);
            return Current(live, nowUs);
        }

        void Revoke()
        {
            std::lock_guard lock(mutex_);
            active_ = false;
            pending_ = {};
        }

    private:
        static constexpr uint64_t StartupUs = 2'000'000;
        static constexpr uint64_t FreshUs = 500'000;

        bool Current(const Target& live, uint64_t nowUs)
        {
            const auto limit = submitted_.sequence == 0 ? StartupUs : FreshUs;
            if (live != session_.target || nowUs < lastActivityUs_ || nowUs - lastActivityUs_ >= limit)
            {
                active_ = false;
                pending_ = {};
            }
            return active_;
        }

        bool Check(const FrameV1& frame, const Target& live, uint64_t nowUs)
        {
            return Current(live, nowUs) && frame.version == 1 && frame.bytes == sizeof(FrameV1) &&
                frame.generation == session_.generation && frame.bindingHigh == session_.bindingHigh &&
                frame.bindingLow == session_.bindingLow && frame.target == session_.target &&
                frame.sequence != 0 && frame.presentUs >= lastActivityUs_ && frame.presentUs <= nowUs &&
                nowUs - frame.presentUs < FreshUs;
        }

        std::mutex mutex_;
        const FrameV1 session_;
        FrameV1 pending_{};
        FrameV1 submitted_{};
        uint64_t lastActivityUs_;
        uint64_t published_ = 0;
        bool active_ = true;
    };
}

int main()
{
    unsigned checks = 0;
    const auto expect = [&](bool result, const char* name)
    {
        if (!result)
        {
            std::cerr << "FAIL: " << name << '\n';
            std::exit(1);
        }
        ++checks;
    };
    constexpr uint64_t start = 10'000'000;
    constexpr uint64_t now = start + 20'000;
    constexpr Target target{0x0123456789abcdef, 3841, 11, 12, 13};
    constexpr FrameV1 frame{1, sizeof(FrameV1), 7, 42, 43, target, 1, now - 1};
    int submitted = 0, inserted = 0;
    const auto submit = [&] { ++submitted; return true; };
    const auto insert = [&] { ++inserted; };

    Admission gate(frame, start);
    const auto rejectStamp = [&](auto change, const char* name)
    {
        auto invalid = frame;
        change(invalid);
        expect(!gate.BeforeCopy(invalid, target, now), name);
    };
    rejectStamp([](auto& f) { ++f.version; }, "wrong ABI version");
    rejectStamp([](auto& f) { --f.bytes; }, "wrong ABI size");
    rejectStamp([](auto& f) { --f.generation; }, "wrong generation");
    rejectStamp([](auto& f) { ++f.bindingLow; }, "wrong surface binding");
    rejectStamp([](auto& f) { f.target.window ^= uint64_t{1} << 32; }, "wrong full HWND");
    rejectStamp([](auto& f) { ++f.target.pid; }, "wrong PID");
    rejectStamp([](auto& f) { ++f.target.tid; }, "wrong TID");
    rejectStamp([](auto& f) { ++f.target.processCreated; }, "wrong process lifetime");
    rejectStamp([](auto& f) { ++f.target.windowLifetime; }, "wrong window lifetime");
    rejectStamp([](auto& f) { f.sequence = 0; }, "zero sequence");
    rejectStamp([](auto& f) { f.presentUs = now + 1; }, "future presentation");
    expect(!gate.BeforeCopy(frame, target, now + 500'000), "stale first frame");
    expect(gate.BeforeCopy(frame, target, now), "eligible for GPU copy");
    expect(!gate.BeforeCopy(frame, target, now), "only one in-flight lease");
    auto different = frame;
    ++different.sequence;
    expect(!gate.SubmitCopied(different, target, now, submit), "copy stamp cannot be substituted");
    expect(!gate.InsertPacket(frame, target, now, insert), "packet before submission");
    expect(gate.SubmitCopied(frame, target, now, submit), "copied frame submitted");
    expect(!gate.BeforeCopy(frame, target, now), "duplicate presentation");
    expect(gate.InsertPacket(frame, target, now, insert), "matching packet inserted");
    expect(!gate.InsertPacket(frame, target, now, insert), "duplicate packet rejected");
    auto next = frame;
    next.sequence = 4;
    next.presentUs = now + 1;
    expect(gate.BeforeCopy(next, target, now + 1), "producer can skip sequences");
    expect(gate.SubmitCopied(next, target, now + 1, submit), "fresh sequence submitted");
    gate.Revoke();
    expect(!gate.InsertPacket(next, target, now + 1, insert), "revoke between submit and insertion");
    expect(!gate.Poll(target, now + 1), "revocation is permanent");
    expect(submitted == 2 && inserted == 1, "effects executed only for accepted work");

    Admission copying(frame, start);
    expect(copying.BeforeCopy(frame, target, now), "copy started");
    copying.Revoke();
    expect(!copying.SubmitCopied(frame, target, now, submit), "revoke during copy");
    Admission expiredCopy(frame, start);
    expect(expiredCopy.BeforeCopy(frame, target, now), "another copy started");
    expect(!expiredCopy.SubmitCopied(frame, target, now + 500'000, submit), "lease expired during copy");
    Admission replaced(frame, start);
    auto reused = target;
    ++reused.windowLifetime;
    expect(!replaced.BeforeCopy(frame, reused, now) && !replaced.Poll(target, now), "HWND reuse revokes");
    Admission exited(frame, start);
    expect(!exited.Poll({}, now), "target exit revokes");
    Admission starting(frame, start);
    expect(!starting.Poll(target, start + 2'000'000), "worker startup deadline");
    Admission stalled(frame, start);
    expect(stalled.BeforeCopy(frame, target, now), "stall fixture copy");
    expect(stalled.SubmitCopied(frame, target, now, [] { return true; }), "stall fixture submitted");
    expect(!stalled.Poll(target, frame.presentUs + 500'000), "producer stall revokes");
    expect(!stalled.InsertPacket(frame, target, now, insert), "stall blocks queued output");
    Admission failed(frame, start);
    expect(failed.BeforeCopy(frame, target, now), "failed submit fixture copy");
    expect(!failed.SubmitCopied(frame, target, now, [] { return false; }) && !failed.Poll(target, now),
        "submit failure revokes");
    Admission retry(frame, start);
    expect(!retry.SubmitCopied(frame, target, now, submit), "missing copy lease");
    expect(retry.BeforeCopy(frame, target, now), "copy lease for mutex timeout");
    retry.DiscardCopy();
    expect(!retry.SubmitCopied(frame, target, now, submit), "discarded copy cannot submit");
    expect(retry.BeforeCopy(frame, target, now), "discard releases slot");
    expect(submitted == 2 && inserted == 1, "discarded work has no effects");
    std::cout << checks << " generated admission checks passed\n";
}
