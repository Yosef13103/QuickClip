#pragma once
#include "DiscordSource.h"
#include "CameraCapture.h"
#include <string>
extern "C" {
#include <libavutil/frame.h>
#include <libavutil/buffer.h>
}
#include <vector>
#include <memory>

namespace qc {
// Implemented in C++/WinRT's dedicated /await compilation unit.
void ClearWinrtFactoryCache() noexcept;
// A single authorized application's HWND group. WGC is never replaced by a monitor capture.
// The owner calls Update/Render only on its video thread; authorization changes revoke
// packet publication synchronously through the owning engine's video generation.
class GroupCapture
{
public:
    GroupCapture();
    ~GroupCapture();
    void Close();
    GroupCapture(const GroupCapture&) = delete;
    GroupCapture& operator=(const GroupCapture&) = delete;
    bool Open(AVBufferRef* device, int outputWidth, int outputHeight,
        const DiscordOptions& options, std::string& error, bool cloakedSources);
    bool Update(const std::vector<QcGameWindow>& targets, HWND main, std::string& error);
    bool Render(AVFrame* frame, DiscordFrameLayout& layout, std::string& error, int64_t startupGrant,
        const CameraCapture::Frame& camera, bool& cameraComposed);
    AVBufferRef* Frames() const;
private:
    struct Impl;
    std::unique_ptr<Impl> impl_;
};
}
