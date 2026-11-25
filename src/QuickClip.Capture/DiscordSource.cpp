#include "DiscordSource.h"
#include <dwmapi.h>
#include <shlobj.h>
#include <softpub.h>
#include <wintrust.h>
#include <algorithm>
#include <cwchar>
#include <string_view>

#pragma comment(lib, "shell32.lib")
#pragma comment(lib, "wintrust.lib")
#pragma comment(lib, "crypt32.lib")
#pragma comment(lib, "uuid.lib")

namespace qc {
namespace {
constexpr DWORD ProcessAccess = PROCESS_QUERY_LIMITED_INFORMATION | SYNCHRONIZE;

std::wstring DiscordImagePath(HANDLE process)
{
    DWORD ownerSession = 0, session = 0;
    if (!ProcessIdToSessionId(GetProcessId(process), &ownerSession) ||
        !ProcessIdToSessionId(GetCurrentProcessId(), &session) || ownerSession != session) return {};
    wchar_t image[1024]{};
    DWORD length = ARRAYSIZE(image);
    if (!QueryFullProcessImageNameW(process, 0, image, &length)) return {};
    PWSTR local = nullptr;
    if (FAILED(SHGetKnownFolderPath(FOLDERID_LocalAppData, KF_FLAG_DONT_VERIFY, nullptr, &local)) || !local) {
        CoTaskMemFree(local);
        return {};
    }
    const auto localLength = wcslen(local);
    const bool localMatch = length > localLength && image[localLength] == L'\\' &&
        _wcsnicmp(image, local, localLength) == 0;
    CoTaskMemFree(local);
    if (!localMatch) return {};
    std::wstring_view relative(image + localLength + 1, length - localLength - 1);
    const auto editionEnd = relative.find(L'\\');
    if (editionEnd == relative.npos) return {};
    const std::wstring edition(relative.substr(0, editionEnd));
    if (_wcsicmp(edition.c_str(), L"Discord") && _wcsicmp(edition.c_str(), L"DiscordPTB") &&
        _wcsicmp(edition.c_str(), L"DiscordCanary")) return {};
    const auto versionEnd = relative.find(L'\\', editionEnd + 1);
    if (versionEnd == relative.npos) return {};
    const auto version = relative.substr(editionEnd + 1, versionEnd - editionEnd - 1);
    if (version.size() < 5 || _wcsnicmp(version.data(), L"app-", 4) ||
        version[4] < L'0' || version[4] > L'9' ||
        version.find_first_not_of(L"0123456789abcdefghijklmnopqrstuvwxyzABCDEFGHIJKLMNOPQRSTUVWXYZ.-", 4) != version.npos)
        return {};
    return _wcsicmp(relative.data() + versionEnd + 1, (edition + L".exe").c_str()) == 0
        ? std::wstring(image, length) : std::wstring{};
}
}

bool SameDiscordOwner(const QcGameWindow& a, const QcGameWindow& b)
{
    return a.handle == b.handle && a.thread == b.thread && a.process == b.process && a.started == b.started;
}

bool DiscordDisplayCurrent(const QcGameWindow& owner)
{
    return owner.monitor && MonitorFromWindow(owner.handle, MONITOR_DEFAULTTONULL) == owner.monitor;
}

bool DiscordGrantCurrent(int64_t grantUntil)
{
    LARGE_INTEGER now{};
    return QueryPerformanceCounter(&now) && now.QuadPart < grantUntil;
}

bool DiscordOwnerCurrent(const QcGameWindow& owner, HANDLE process)
{
    DWORD pid = 0;
    if (!owner.handle || !owner.thread || !owner.process || owner.started <= 0 || !process ||
        GetProcessId(process) != owner.process || WaitForSingleObject(process, 0) != WAIT_TIMEOUT ||
        GetWindowThreadProcessId(owner.handle, &pid) != owner.thread || pid != owner.process) return false;
    FILETIME created{}, exited{}, kernel{}, user{};
    return GetProcessTimes(process, &created, &exited, &kernel, &user) &&
        ((static_cast<uint64_t>(created.dwHighDateTime) << 32) | created.dwLowDateTime) ==
        static_cast<uint64_t>(owner.started);
}

static DiscordWindowRole DiscordWindowRoleOf(HWND window)
{
    wchar_t windowClass[64]{};
    const auto style = static_cast<uint64_t>(GetWindowLongPtrW(window, GWL_STYLE));
    const auto extended = static_cast<uint64_t>(GetWindowLongPtrW(window, GWL_EXSTYLE));
    const bool chrome = GetClassNameW(window, windowClass, ARRAYSIZE(windowClass)) &&
        wcscmp(windowClass, L"Chrome_WidgetWin_1") == 0;
    return ClassifyDiscordWindowStyle(chrome, style, extended);
}

bool DiscordWindowEligible(HWND window)
{
    return DiscordWindowRoleOf(window) == DiscordWindowRole::Eligible;
}

bool DiscordWindowRetainable(HWND window)
{
    return DiscordWindowRoleOf(window) != DiscordWindowRole::Ineligible;
}

bool DiscordWindowDrawable(HWND window)
{
    DWORD cloaked = 0;
    return IsWindowVisible(window) && !IsIconic(window) &&
        SUCCEEDED(DwmGetWindowAttribute(window, DWMWA_CLOAKED, &cloaked, sizeof(cloaked))) && !cloaked;
}

bool ValidateDiscordGroup(const QcGameWindow* windows, int count, HWND main,
    const std::vector<QcGameWindow>& retained)
{
    if (!windows || count < 1 || count > (main ? DiscordMaxSources : DiscordMaxPopouts)) return false;
    bool hasMain = !main;
    for (int i = 0; i < count; ++i) {
        const auto& owner = windows[i];
        // A frameless (fullscreen) window keeps only an exact identity already in the group.
        const auto role = DiscordWindowRoleOf(owner.handle);
        const bool known = std::any_of(retained.begin(), retained.end(),
            [&](const auto& previous) { return SameDiscordOwner(previous, owner); });
        if (role == DiscordWindowRole::Ineligible || (role == DiscordWindowRole::RetainOnly && !known) ||
            !DiscordDisplayCurrent(owner)) return false;
        if (owner.handle == main) hasMain = true;
        for (int j = 0; j < i; ++j)
            if (windows[j].handle == owner.handle) return false;
        HANDLE process = OpenProcess(ProcessAccess, FALSE, owner.process);
        if (!process) return false;
        const bool valid = DiscordOwnerCurrent(owner, process);
        CloseHandle(process);
        if (!valid) return false;
    }
    return hasMain;
}

static bool VerifyDiscordPublisher(HANDLE process)
{
    const auto path = DiscordImagePath(process);
    if (path.empty()) return false;
    HANDLE file = CreateFileW(path.c_str(), GENERIC_READ, FILE_SHARE_READ, nullptr, OPEN_EXISTING, FILE_ATTRIBUTE_NORMAL, nullptr);
    if (file == INVALID_HANDLE_VALUE) return false;
    WINTRUST_FILE_INFO input{};
    input.cbStruct = sizeof(input);
    input.pcwszFilePath = path.c_str();
    input.hFile = file;
    WINTRUST_DATA trust{};
    trust.cbStruct = sizeof(trust);
    trust.dwUIChoice = WTD_UI_NONE;
    trust.dwUnionChoice = WTD_CHOICE_FILE;
    trust.pFile = &input;
    trust.dwStateAction = WTD_STATEACTION_VERIFY;
    trust.dwProvFlags = WTD_CACHE_ONLY_URL_RETRIEVAL | WTD_DISABLE_MD2_MD4;
    GUID action = WINTRUST_ACTION_GENERIC_VERIFY_V2;
    bool publisher = false;
    const auto noUiOwner = static_cast<HWND>(INVALID_HANDLE_VALUE);
    if (WinVerifyTrust(noUiOwner, &action, &trust) == ERROR_SUCCESS) {
        const auto data = WTHelperProvDataFromStateData(trust.hWVTStateData);
        const auto signer = data ? WTHelperGetProvSignerFromChain(data, 0, FALSE, 0) : nullptr;
        wchar_t name[64]{};
        publisher = signer && signer->csCertChain &&
            CertGetNameStringW(signer->pasCertChain[0].pCert, CERT_NAME_SIMPLE_DISPLAY_TYPE, 0, nullptr, name, ARRAYSIZE(name)) &&
            (wcscmp(name, L"Discord Inc.") == 0 || wcscmp(name, L"Discord, Inc.") == 0);
    }
    trust.dwStateAction = WTD_STATEACTION_CLOSE;
    WinVerifyTrust(noUiOwner, &action, &trust);
    CloseHandle(file);
    return publisher;
}

bool VerifyDiscordPublishers(const QcGameWindow* windows, int count, const std::vector<QcGameWindow>& verified)
{
    for (int i = 0; i < count; ++i) {
        const auto& owner = windows[i];
        const auto sameProcess = [&](const QcGameWindow& current) {
            return current.process == owner.process && current.started == owner.started;
        };
        if (std::any_of(windows, windows + i, sameProcess) ||
            std::any_of(verified.begin(), verified.end(), sameProcess)) continue;
        HANDLE process = OpenProcess(ProcessAccess, FALSE, owner.process);
        if (!process) return false;
        const bool valid = DiscordOwnerCurrent(owner, process) && VerifyDiscordPublisher(process) &&
            DiscordOwnerCurrent(owner, process);
        CloseHandle(process);
        if (!valid) return false;
    }
    return true;
}
}
