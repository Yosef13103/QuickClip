#pragma once

#include "Common.h"
#include <condition_variable>
#include <functional>
#include <memory>
#include <mutex>
#include <thread>
#include <vector>

// Opt-in and visibility are independent. A hidden camera is also released.
// The device ID is the exact Media Foundation video symbolic link.
struct QcCameraLayout
{
    float x, y, width, height;
    int crop, mirror;
};
using QcCameraDeviceCallback = void(__stdcall*)(const wchar_t* id, const wchar_t* name);

namespace qc
{
    enum class CameraConfiguration : int { Busy = -1, Unsupported = 0, Applied = 1 };
    enum class CameraPreviewStatus : int { Inactive = 0, Waiting = 1, Unavailable = 2, Live = 3, Unsupported = 6 };

    struct CameraPixels
    {
        int width = 0, height = 0;
        int64_t timeUs = 0;
        std::vector<uint8_t> bgra;
    };

    class CameraCapture
    {
    public:
        static HRESULT Enumerate(QcCameraDeviceCallback callback);
        static bool ValidLayout(const QcCameraLayout& layout);
        static CameraConfiguration ConfirmInactive();
        CameraCapture();
        ~CameraCapture();
        CameraConfiguration Configure(std::wstring device, bool enabled, bool visible, QcCameraLayout layout);
        void Revoke();
        void Stop();

        // Hold through encoder submission. A completed hide or revocation cannot
        // race with a later submission of a frame carrying the old selection.
        struct Frame
        {
            std::unique_lock<std::timed_mutex> lock;
            const CameraPixels* pixels;
            QcCameraLayout layout;
        };
        Frame LockFrame(int64_t captureUs);
        // Call while the submission's Frame lock is held.
        void ReportComposition(bool composed, int width, int height);
        CameraPreviewStatus ReadPreview(uint8_t* destination, int capacity, int* info);
        static bool TestLifecycle();
        static bool TestRevocation();

    private:
        struct State;
        using Reader = std::function<void(const std::shared_ptr<State>&, uint64_t, const std::wstring&)>;
        explicit CameraCapture(Reader read);
        std::shared_ptr<State> state_;
        std::thread thread_;
        CameraConfiguration Deactivate();
        static void Run(const std::shared_ptr<State>& state);
    };
}
