#pragma once
#include <algorithm>
#include <array>
#include <cstdint>

namespace qc {
inline constexpr int DiscordMaxPopouts = 4;
inline constexpr int DiscordMaxSources = DiscordMaxPopouts + 1;
inline constexpr int DiscordMaxDimension = 4096; // Encoder canvas and placeholder.
inline constexpr int DiscordMaxSourceDimension = 8192; // Individual WGC inputs; total pixels bounded below.
inline constexpr int64_t DiscordSourcePixelBudget = 16000000;
inline constexpr int DiscordCanvasPixelBudget = 2560 * 1080;
inline constexpr int DiscordMainWidthMinimum = 60;
inline constexpr int DiscordMainWidthMaximum = 85;
inline constexpr int DiscordMainWidthDefault = 75;
inline constexpr int64_t DiscordFrameLifetime = 2 * 10000000LL; // WGC time is in 100 ns ticks.

// Electron top-level window roles. Chromium HTML fullscreen (video, stream,
// screen share) drops the frame and system-menu bits. Such a frameless window may
// only continue an identity already authorized while framed; it never starts or
// joins a group by itself.
enum class DiscordWindowRole { Ineligible, RetainOnly, Eligible };
inline constexpr DiscordWindowRole ClassifyDiscordWindowStyle(bool chromeClass, uint64_t style, uint64_t extended)
{
    // WS_CHILD; WS_CAPTION | WS_SYSMENU | WS_THICKFRAME; WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE.
    constexpr uint64_t child = 0x40000000, frameOrSystemMenu = 0x00CC0000, toolOrNonactivating = 0x08000080;
    if (!chromeClass || (style & child) || (extended & toolOrNonactivating)) return DiscordWindowRole::Ineligible;
    return (style & frameOrSystemMenu) ? DiscordWindowRole::Eligible : DiscordWindowRole::RetainOnly;
}

inline constexpr int DiscordStandardWidth(int height) { return (height * 16 + 71) / 72 * 8; }
inline constexpr int DiscordMaximumWidth(int height) { return height * 2560 / (1080 * 8) * 8; }

inline bool DiscordSourceFitsBudget(int width, int height, int64_t pixelBudget)
{
    return width > 0 && height > 0 && width <= DiscordMaxSourceDimension && height <= DiscordMaxSourceDimension &&
        static_cast<int64_t>(width) * height <= pixelBudget;
}

struct DiscordRect {
    int left, top, right, bottom;
    bool operator==(const DiscordRect& other) const
    {
        return left == other.left && top == other.top && right == other.right && bottom == other.bottom;
    }
};
struct DiscordViewport {
    float x, y, width, height;
    bool operator==(const DiscordViewport& other) const
    {
        return x == other.x && y == other.y && width == other.width && height == other.height;
    }
};
enum class DiscordLayoutType { Placeholder, Main, Popouts, Mixed, Transition };
enum class DiscordEmptyFrame { Wait, Transition, Placeholder };

inline constexpr DiscordEmptyFrame PlanDiscordEmptyFrame(bool starting, bool anyVisible)
{
    return starting ? DiscordEmptyFrame::Wait :
        anyVisible ? DiscordEmptyFrame::Transition : DiscordEmptyFrame::Placeholder;
}

struct DiscordLayout {
    std::array<DiscordRect, DiscordMaxSources> tiles{};
    int count = 0;
    int displayedMask = 0;
    bool main = false, wide = false;
    DiscordLayoutType type = DiscordLayoutType::Placeholder;
    DiscordRect area{};
};

inline DiscordRect DiscordCell(DiscordRect r, int column, int columns, int row, int rows)
{
    const int w = r.right - r.left, h = r.bottom - r.top;
    return {r.left + w * column / columns, r.top + h * row / rows,
        r.left + w * (column + 1) / columns, r.top + h * (row + 1) / rows};
}

inline DiscordLayout PlanDiscordLayout(int width, int height, bool allowWide, int mainWidth, int mainSlot, int mask)
{
    DiscordLayout plan;
    std::array<int, DiscordMaxPopouts> popouts{};
    int n = 0;
    for (int slot = 0; slot < DiscordMaxSources; ++slot) {
        if (!(mask & (1 << slot))) continue;
        if (slot == mainSlot) plan.main = true;
        else if (n < DiscordMaxPopouts) popouts[n++] = slot;
    }
    const bool mixed = plan.main && n != 0;
    if (mixed) n = std::min(n, 3);
    plan.count = n + plan.main;
    plan.type = mixed ? DiscordLayoutType::Mixed : plan.main ? DiscordLayoutType::Main :
        n ? DiscordLayoutType::Popouts : DiscordLayoutType::Placeholder;
    plan.wide = width > DiscordStandardWidth(height);
    const int areaWidth = plan.main ? width : std::min(width, height * 16 / 9);
    const int areaHeight = mixed && allowWide ? std::min(height, width * 1080 / 2560) : height;
    const int x = (width - areaWidth) / 2, y = (height - areaHeight) / 2;
    plan.area = {x, y, x + areaWidth, y + areaHeight};
    const auto area = plan.area;
    if (plan.main) plan.displayedMask |= 1 << mainSlot;
    for (int i = 0; i < n; ++i) plan.displayedMask |= 1 << popouts[i];
    if (plan.main) {
        plan.tiles[mainSlot] = area;
        if (n == 0) return plan;
        const int w = areaWidth * std::clamp(mainWidth, DiscordMainWidthMinimum, DiscordMainWidthMaximum) / 100;
        const int right = area.left + w;
        plan.tiles[mainSlot] = {area.left, area.top, right, area.bottom};
        for (int i = 0; i < n; ++i) {
            const auto row = DiscordCell({right, area.top, area.right, area.bottom}, 0, 1, i, n);
            const int tileWidth = std::min(row.right - row.left, (row.bottom - row.top) * 16 / 9);
            const int tileHeight = (tileWidth * 9 + 8) / 16;
            const int left = row.left + (row.right - row.left - tileWidth) / 2;
            const int top = row.top + (row.bottom - row.top - tileHeight) / 2;
            plan.tiles[popouts[i]] = {left, top, left + tileWidth, top + tileHeight};
        }
    } else if (n == 1) {
        plan.tiles[popouts[0]] = area;
    } else if (n == 3) {
        const int split = area.left + areaWidth * 2 / 3;
        plan.tiles[popouts[0]] = {area.left, area.top, split, area.bottom};
        for (int i = 1; i < n; ++i)
            plan.tiles[popouts[i]] = DiscordCell({split, area.top, area.right, area.bottom}, 0, 1, i - 1, 2);
    } else {
        for (int i = 0; i < n; ++i)
            plan.tiles[popouts[i]] = DiscordCell(area, i % 2, 2, i / 2, n == 4 ? 2 : 1);
    }
    return plan;
}

inline DiscordViewport FitDiscordSource(DiscordRect tile, int sourceWidth, int sourceHeight)
{
    const double w = tile.right - tile.left, h = tile.bottom - tile.top;
    const bool widthLimited = w * sourceHeight <= h * sourceWidth;
    const double fittedWidth = widthLimited ? w : h * sourceWidth / sourceHeight;
    const double fittedHeight = widthLimited ? w * sourceHeight / sourceWidth : h;
    return {static_cast<float>(tile.left + (w - fittedWidth) / 2),
        static_cast<float>(tile.top + (h - fittedHeight) / 2),
        static_cast<float>(fittedWidth), static_cast<float>(fittedHeight)};
}

class DiscordFrameState {
public:
    void Invalidate(int64_t now) { freshAfter_ = now; latest_ = 0; }
    void BeginResize(int64_t now) { freshAfter_ = now; }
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
