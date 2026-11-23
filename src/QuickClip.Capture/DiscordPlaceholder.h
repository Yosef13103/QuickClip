#pragma once
#include <cstdint>
#include <string>
#include <vector>

namespace qc {
struct DiscordPlaceholderPixels {
    std::vector<uint8_t> bgra;
    int width = 0, height = 0;
};

DiscordPlaceholderPixels ReadDiscordPlaceholder(const std::wstring& path);
}
