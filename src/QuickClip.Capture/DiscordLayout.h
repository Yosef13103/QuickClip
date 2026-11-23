#pragma once
#include <algorithm>
#include <array>
#include <cstdint>

namespace qc {
inline constexpr int DiscordMaxPopouts = 4;
inline constexpr int DiscordMaxSources = DiscordMaxPopouts + 1;
inline constexpr int DiscordMaxDimension = 4096;
inline constexpr int64_t DiscordSourcePixelBudget = 16000000;
inline constexpr int DiscordCanvasPixelBudget = 2520 * 1080;
inline constexpr int64_t DiscordFrameLifetime = 2 * 10000000LL; // WGC time is in 100 ns ticks.

struct DiscordRect { int left, top, right, bottom; };
struct DiscordViewport { float x, y, width, height; };
struct DiscordLayout {
    std::array<DiscordRect, DiscordMaxSources> tiles{};
    int count = 0;
    bool main = false, wide = false;
    DiscordRect area{};
};

inline DiscordRect DiscordCell(DiscordRect r, int column, int columns, int row, int rows)
{
    const int w = r.right - r.left, h = r.bottom - r.top;
    return {r.left + w * column / columns, r.top + h * row / rows,
        r.left + w * (column + 1) / columns, r.top + h * (row + 1) / rows};
}

inline DiscordLayout PlanDiscordLayout(int width, int height, bool wideCanvas, int mainWidth, int mainSlot, int mask)
{
    DiscordLayout plan;
    std::array<int, DiscordMaxPopouts> popouts{};
    int n = 0;
    for (int slot = 0; slot < DiscordMaxSources; ++slot) {
        if (!(mask & (1 << slot))) continue;
        if (slot == mainSlot) plan.main = true;
        else if (n < DiscordMaxPopouts) popouts[n++] = slot;
    }
    plan.count = n + plan.main;
    plan.wide = wideCanvas && plan.main && n != 0;
    const int areaWidth = wideCanvas && !plan.wide ? std::min(width, height * 16 / 9) : width;
    plan.area = {(width - areaWidth) / 2, 0, (width - areaWidth) / 2 + areaWidth, height};
    const auto area = plan.area;
    if (plan.main) {
        plan.tiles[mainSlot] = area;
        if (n == 0) return plan;
        const int w = areaWidth * std::clamp(mainWidth, 40, 80) / 100;
        const int left = area.left + (n == 1 ? 0 : (areaWidth - w) / 2);
        const int right = left + w;
        plan.tiles[mainSlot] = {left, 0, right, height};
        const int leftCount = n / 2, rightCount = n - leftCount;
        for (int i = 0; i < leftCount; ++i)
            plan.tiles[popouts[i]] = DiscordCell({area.left, 0, left, height}, 0, 1, i, leftCount);
        for (int i = 0; i < rightCount; ++i)
            plan.tiles[popouts[leftCount + i]] = DiscordCell({right, 0, area.right, height}, 0, 1, i, rightCount);
    } else if (n == 1) {
        plan.tiles[popouts[0]] = area;
    } else {
        for (int i = 0; i < n; ++i) {
            if (n == 3)
                plan.tiles[popouts[i]] = DiscordCell(area, i == 0 ? 0 : 1, 2, i == 0 ? 0 : i - 1, i == 0 ? 1 : 2);
            else
                plan.tiles[popouts[i]] = DiscordCell(area, i % 2, 2, i / 2, n == 4 ? 2 : 1);
        }
    }
    return plan;
}

inline DiscordViewport FitDiscordSource(DiscordRect tile, int sourceWidth, int sourceHeight)
{
    const float w = static_cast<float>(tile.right - tile.left);
    const float h = static_cast<float>(tile.bottom - tile.top);
    const float scale = std::min(w / sourceWidth, h / sourceHeight);
    const float fittedWidth = sourceWidth * scale, fittedHeight = sourceHeight * scale;
    return {tile.left + (w - fittedWidth) / 2, tile.top + (h - fittedHeight) / 2, fittedWidth, fittedHeight};
}

class DiscordFrameState {
public:
    void Invalidate(int64_t now) { freshAfter_ = now; latest_ = 0; }
    bool CanAccept(int64_t timestamp, int64_t now) const
    {
        return timestamp > latest_ && timestamp >= freshAfter_ && timestamp <= now &&
            now - timestamp < DiscordFrameLifetime;
    }
    void Accept(int64_t timestamp) { latest_ = timestamp; }
    bool Drawable(int64_t now) const { return latest_ != 0 && now - latest_ < DiscordFrameLifetime; }
private:
    int64_t freshAfter_ = 0, latest_ = 0;
};
}
