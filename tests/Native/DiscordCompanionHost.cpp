// Synthetic-only HWND identity fixture. It never starts capture or shows a window.
#include "../../src/QuickClip.Capture/DiscordSource.h"
#include <array>
#include <cstdlib>
#include <iostream>

namespace {
void Require(bool condition, const char* message)
{
    if (condition) return;
    std::cerr << message << '\n';
    std::exit(1);
}

struct Window {
    HWND handle = nullptr;
    ~Window() { if (handle) DestroyWindow(handle); }
};

QcGameWindow Owner(HWND window)
{
    DWORD pid = 0;
    const auto thread = GetWindowThreadProcessId(window, &pid);
    Require(thread && pid == GetCurrentProcessId(), "Fixture window identity unavailable");
    FILETIME created{}, exited{}, kernel{}, user{};
    Require(GetProcessTimes(GetCurrentProcess(), &created, &exited, &kernel, &user) != FALSE,
        "Fixture process creation time unavailable");
    return {window, thread, pid, static_cast<int64_t>(
        (static_cast<uint64_t>(created.dwHighDateTime) << 32) | created.dwLowDateTime),
        MonitorFromWindow(window, MONITOR_DEFAULTTONULL)};
}
}

int main()
{
    WNDCLASSW windowClass{};
    windowClass.lpfnWndProc = DefWindowProcW;
    windowClass.hInstance = GetModuleHandleW(nullptr);
    windowClass.lpszClassName = L"Chrome_WidgetWin_1";
    Require(RegisterClassW(&windowClass) != 0, "Could not register generated window class");

    std::array<Window, qc::DiscordMaxSources> windows{};
    std::array<QcGameWindow, qc::DiscordMaxSources> owners{};
    for (size_t i = 0; i < windows.size(); ++i) {
        windows[i].handle = CreateWindowExW(0, windowClass.lpszClassName, L"Generated fixture",
            WS_OVERLAPPEDWINDOW, 0, 0, 320, 240, nullptr, nullptr, windowClass.hInstance, nullptr);
        Require(windows[i].handle != nullptr, "Could not create generated window");
        owners[i] = Owner(windows[i].handle);
    }

    Require(qc::ValidateDiscordGroup(owners.data(), 5, owners[0].handle), "Valid five-window group rejected");
    Require(!qc::ValidateDiscordGroup(owners.data(), 5, nullptr), "Five pop-outs accepted");
    Require(qc::ValidateDiscordGroup(owners.data(), 4, nullptr), "Four pop-outs rejected");
    Require(!qc::ValidateDiscordGroup(owners.data(), 4, owners[4].handle), "Nonmember main accepted");
    Require(!qc::DiscordWindowDrawable(owners[0].handle), "Hidden source counted as drawable");
    Require(!qc::VerifyDiscordPublishers(owners.data(), 5), "Non-Discord process masquerading as Discord accepted");

    auto changed = owners;
    changed[1] = changed[0];
    Require(!qc::ValidateDiscordGroup(changed.data(), 5, changed[0].handle), "Duplicate HWND accepted");
    changed = owners;
    ++changed[0].started;
    Require(!qc::ValidateDiscordGroup(changed.data(), 5, changed[0].handle), "Stale process identity accepted");
    changed = owners;
    changed[0].monitor = nullptr;
    Require(!qc::ValidateDiscordGroup(changed.data(), 5, changed[0].handle), "Missing display grant accepted");
    DestroyWindow(windows[0].handle);
    windows[0].handle = nullptr;
    Require(!qc::ValidateDiscordGroup(owners.data(), 5, owners[0].handle), "Closed HWND accepted");
    LARGE_INTEGER now{}, frequency{};
    Require(QueryPerformanceCounter(&now) && QueryPerformanceFrequency(&frequency), "QPC unavailable");
    Require(!qc::DiscordGrantCurrent(now.QuadPart), "Expired startup grant accepted");
    Require(qc::DiscordGrantCurrent(now.QuadPart + frequency.QuadPart), "Fresh startup grant rejected");
    std::cout << "12 Discord HWND and startup authorization checks passed\n";
}
