#pragma once

#include "Engine.h"

namespace qc
{
    // Original packet timing is captured before Matroska rounds timestamps
    // to milliseconds. A missing proof affects only manual consolidation.
    void WriteReplayUnionProof(const wchar_t* path, int64_t session, int64_t epoch,
        int64_t startUs, const std::vector<PacketRing::Entry>& packets,
        const std::vector<AVRational>& bases) noexcept;
}
