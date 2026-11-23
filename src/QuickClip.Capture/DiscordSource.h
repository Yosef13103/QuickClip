#pragma once
#include "DiscordLayout.h"
#include "QcGameWindow.h"
#include <string>
#include <vector>

extern "C" {
struct QcDiscordConfig {
    int mainWidth, allowWide;
    const wchar_t* message;
    const wchar_t* imagePath;
    int64_t grantUntil; // Stopwatch/QPC ticks, valid until the first packet.
};

struct QcDiscordLayout {
    int64_t sequence, frameUs;
    int sourceRevision, drawableMask, drawableCount, mainDrawable, wide, width, height;
};
}

namespace qc {
struct DiscordOptions {
    int mainWidth = 60;
    bool allowWide = true;
    std::wstring message = L"Discord is minimized";
    std::wstring imagePath;
};

bool SameDiscordOwner(const QcGameWindow& a, const QcGameWindow& b);
bool DiscordGrantCurrent(int64_t grantUntil);
bool DiscordOwnerCurrent(const QcGameWindow& owner, HANDLE process);
bool DiscordWindowEligible(HWND window);
bool DiscordWindowDrawable(HWND window);
bool ValidateDiscordGroup(const QcGameWindow* windows, int count, HWND main);
bool VerifyDiscordPublishers(const QcGameWindow* windows, int count,
    const std::vector<QcGameWindow>& verified = {});
}
