#pragma once

#include "Engine.h"

namespace qc
{
    struct ReplayUnionAudioHistory
    {
        PacketRing::AudioHistory entries{};
        ~ReplayUnionAudioHistory()
        {
            for (auto& track : entries)
                for (auto& entry : track)
                    av_packet_free(&entry.packet);
        }
    };

    // Original packet timing is captured before Matroska rounds timestamps
    // to milliseconds. A missing proof affects consolidation only.
    void WriteReplayUnionProof(const wchar_t* path, int64_t session, int64_t epoch,
        int64_t startUs, const std::vector<PacketRing::Entry>& packets,
        const std::vector<AVRational>& bases, const ReplayUnionAudioHistory& history) noexcept;
}
