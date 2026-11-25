#pragma once
#include "DiscordLayout.h"
#include "QcGameWindow.h"
#include <string>
#include <vector>

extern "C" {
struct QcDiscordConfig {
    int mainWidth, allowWide;
    const wchar_t* imagePath;
    int64_t grantUntil; // Stopwatch/QPC ticks, valid until the first packet.
};

struct QcDiscordLayout {
    int64_t sequence, frameUs;
    int sourceRevision, drawableMask, drawableCount, mainDrawable, wide, width, height, placeholder;
};
}

namespace qc {
struct DiscordSlotLayout {
    uint64_t id = 0;
    int width = 0, height = 0;
    bool main = false, available = false, displayed = false;
    DiscordRect tile{};
    DiscordViewport fitted{};
    bool operator==(const DiscordSlotLayout& other) const
    {
        return id == other.id && width == other.width && height == other.height && main == other.main &&
            available == other.available && displayed == other.displayed && tile == other.tile && fitted == other.fitted;
    }
};

struct DiscordFrameLayout {
    QcDiscordLayout status{};
    DiscordLayoutType type = DiscordLayoutType::Placeholder;
    DiscordViewport crop{};
    std::array<DiscordSlotLayout, DiscordMaxSources> slots{};
    bool SameComposition(const DiscordFrameLayout& other) const
    {
        return status.sourceRevision == other.status.sourceRevision && status.width == other.status.width &&
            status.height == other.status.height && type == other.type && crop == other.crop && slots == other.slots;
    }
};

struct DiscordOptions {
    int mainWidth = DiscordMainWidthDefault;
    bool allowWide = true;
    std::wstring imagePath;
};

bool SameDiscordOwner(const QcGameWindow& a, const QcGameWindow& b);
bool DiscordDisplayCurrent(const QcGameWindow& owner);
bool DiscordGrantCurrent(int64_t grantUntil);
bool DiscordOwnerCurrent(const QcGameWindow& owner, HANDLE process);
bool DiscordWindowEligible(HWND window);
bool DiscordWindowRetainable(HWND window);
bool DiscordWindowDrawable(HWND window);
// Start passes no retained identities, so it always requires framed windows.
bool ValidateDiscordGroup(const QcGameWindow* windows, int count, HWND main,
    const std::vector<QcGameWindow>& retained = {});
bool VerifyDiscordPublishers(const QcGameWindow* windows, int count,
    const std::vector<QcGameWindow>& verified = {});
}
