#include "CameraCapture.h"

#include <mfapi.h>
#include <mferror.h>
#include <mfidl.h>
#include <mfreadwrite.h>
#include <wrl/client.h>
#include <algorithm>
#include <chrono>
#include <cmath>
#include <cstring>
#include <future>

using Microsoft::WRL::ComPtr;
using namespace std::chrono_literals;

namespace qc
{
    namespace
    {
        constexpr int MaxWidth = 1280, MaxHeight = 720, MaxFps = 30;
        constexpr int64_t FrameIntervalUs = 1'000'000 / MaxFps, MaxAgeUs = 250'000;
        constexpr auto SampleTimeout = 750ms;
        constexpr auto RetryDelay = 1s;
        constexpr auto ConsentWait = 150ms;
        constexpr auto WorkerStopWait = 250ms;
        // A driver call cannot be cancelled. A stalled worker retains the one driver
        // slot across recording sessions until its Media Foundation objects are released.
        std::mutex cameraDriver;
        std::timed_mutex cameraOpening;

        CameraConfiguration WaitForOpen()
        {
            std::unique_lock permit(cameraOpening, std::defer_lock);
            return permit.try_lock_for(ConsentWait) ? CameraConfiguration::Applied : CameraConfiguration::Busy;
        }
        constexpr DWORD VideoStream = static_cast<DWORD>(MF_SOURCE_READER_FIRST_VIDEO_STREAM);
        constexpr DWORD AllStreams = static_cast<DWORD>(MF_SOURCE_READER_ALL_STREAMS);

        struct MediaFoundation
        {
            // Camera support is optional on Windows installations without Media Foundation.
            HMODULE media = LoadLibraryExW(L"mf.dll", nullptr, LOAD_LIBRARY_SEARCH_SYSTEM32);
            HMODULE platform = LoadLibraryExW(L"mfplat.dll", nullptr, LOAD_LIBRARY_SEARCH_SYSTEM32);
            HMODULE readWrite = LoadLibraryExW(L"mfreadwrite.dll", nullptr, LOAD_LIBRARY_SEARCH_SYSTEM32);
            HRESULT apartment = media && platform && readWrite ? CoInitializeEx(nullptr, COINIT_MULTITHREADED) :
                HRESULT_FROM_WIN32(ERROR_MOD_NOT_FOUND);
            HRESULT startup = SUCCEEDED(apartment) || apartment == RPC_E_CHANGED_MODE ? MFStartup(MF_VERSION) : apartment;
            ~MediaFoundation()
            {
                if (SUCCEEDED(startup)) MFShutdown();
                if (SUCCEEDED(apartment)) CoUninitialize();
                if (readWrite) FreeLibrary(readWrite);
                if (platform) FreeLibrary(platform);
                if (media) FreeLibrary(media);
            }
        };

        struct MediaSource
        {
            ComPtr<IMFMediaSource> source;
            ~MediaSource() { if (source) source->Shutdown(); }
        };

        HRESULT VideoAttributes(IMFAttributes** attributes)
        {
            HRESULT hr = MFCreateAttributes(attributes, 3);
            if (SUCCEEDED(hr))
                hr = (*attributes)->SetGUID(MF_DEVSOURCE_ATTRIBUTE_SOURCE_TYPE, MF_DEVSOURCE_ATTRIBUTE_SOURCE_TYPE_VIDCAP_GUID);
            return hr;
        }

        bool CameraType(IMFMediaType* type, UINT32& width, UINT32& height, UINT32& numerator, UINT32& denominator)
        {
            return SUCCEEDED(MFGetAttributeSize(type, MF_MT_FRAME_SIZE, &width, &height)) &&
                SUCCEEDED(MFGetAttributeRatio(type, MF_MT_FRAME_RATE, &numerator, &denominator)) &&
                width > 0 && width <= MaxWidth && height > 0 && height <= MaxHeight &&
                numerator > 0 && denominator > 0 && numerator <= static_cast<uint64_t>(denominator) * MaxFps;
        }

        HRESULT SetCameraType(IMFSourceReader* reader, int& width, int& height, LONG& stride)
        {
            struct Mode { ComPtr<IMFMediaType> type; double fps; UINT32 area; };
            std::vector<Mode> modes;
            for (DWORD index = 0;; ++index)
            {
                ComPtr<IMFMediaType> native;
                HRESULT hr = reader->GetNativeMediaType(VideoStream, index, &native);
                if (hr == MF_E_NO_MORE_TYPES) break;
                if (FAILED(hr)) return hr;
                UINT32 w, h, n, d;
                if (!CameraType(native.Get(), w, h, n, d)) continue;
                modes.push_back({std::move(native), static_cast<double>(n) / d, w * h});
            }
            std::stable_sort(modes.begin(), modes.end(), [](const Mode& a, const Mode& b) {
                return a.fps == b.fps ? a.area > b.area : a.fps > b.fps;
            });
            ComPtr<IMFSourceReaderEx> nativeReader;
            ComPtr<IMFMediaType> rgb, current;
            HRESULT hr = reader->QueryInterface(IID_PPV_ARGS(&nativeReader));
            if (SUCCEEDED(hr)) hr = MFCreateMediaType(&rgb);
            if (SUCCEEDED(hr)) hr = rgb->SetGUID(MF_MT_MAJOR_TYPE, MFMediaType_Video);
            if (SUCCEEDED(hr)) hr = rgb->SetGUID(MF_MT_SUBTYPE, MFVideoFormat_RGB32);
            if (FAILED(hr)) return hr;
            for (const auto& mode : modes)
            {
                DWORD flags = 0;
                if (FAILED(nativeReader->SetNativeMediaType(VideoStream, mode.type.Get(), &flags)) ||
                    FAILED(reader->SetCurrentMediaType(VideoStream, nullptr, rgb.Get())) ||
                    FAILED(reader->GetCurrentMediaType(VideoStream, current.ReleaseAndGetAddressOf()))) continue;
                UINT32 w, h, n, d, attributeStride;
                GUID subtype{};
                if (!CameraType(current.Get(), w, h, n, d) ||
                    FAILED(current->GetGUID(MF_MT_SUBTYPE, &subtype)) || subtype != MFVideoFormat_RGB32) continue;
                if (SUCCEEDED(current->GetUINT32(MF_MT_DEFAULT_STRIDE, &attributeStride)))
                    stride = static_cast<LONG>(attributeStride);
                else if (FAILED(MFGetStrideForBitmapInfoHeader(MFVideoFormat_RGB32.Data1, w, &stride)))
                    continue;
                width = static_cast<int>(w);
                height = static_cast<int>(h);
                return S_OK;
            }
            return MF_E_INVALIDMEDIATYPE;
        }

        bool CopyRows(const BYTE* first, LONG pitch, const BYTE* begin, DWORD length, CameraPixels& pixels)
        {
            const auto rowBytes = static_cast<size_t>(pixels.width) * 4;
            const int64_t last = static_cast<int64_t>(pitch) * (pixels.height - 1);
            const auto start = reinterpret_cast<uintptr_t>(first);
            const auto base = reinterpret_cast<uintptr_t>(begin);
            if (!first || !begin || start < base || start - base > length ||
                std::abs(static_cast<int64_t>(pitch)) < static_cast<int64_t>(rowBytes)) return false;
            const auto offset = static_cast<int64_t>(start - base);
            if (offset + std::min<int64_t>(0, last) < 0 ||
                offset + std::max<int64_t>(0, last) + static_cast<int64_t>(rowBytes) > length) return false;
            for (int y = 0; y < pixels.height; ++y)
                memcpy(pixels.bgra.data() + y * rowBytes, first + static_cast<ptrdiff_t>(pitch) * y, rowBytes);
            return true;
        }

        bool ReadPixels(IMFSample* sample, LONG stride, CameraPixels& pixels)
        {
            ComPtr<IMFMediaBuffer> buffer;
            DWORD count = 0;
            if (FAILED(sample->GetBufferCount(&count)) || count != 1 ||
                FAILED(sample->GetBufferByIndex(0, &buffer))) return false;
            pixels.bgra.resize(static_cast<size_t>(pixels.width) * pixels.height * 4);
            BYTE* first = nullptr;
            DWORD length = 0;
            ComPtr<IMF2DBuffer2> twoD;
            if (SUCCEEDED(buffer.As(&twoD)))
            {
                BYTE* begin = nullptr;
                LONG pitch = 0;
                if (FAILED(twoD->Lock2DSize(MF2DBuffer_LockFlags_Read, &first, &pitch, &begin, &length))) return false;
                const bool copied = CopyRows(first, pitch, begin, length, pixels);
                twoD->Unlock2D();
                return copied;
            }
            if (FAILED(buffer->Lock(&first, nullptr, &length))) return false;
            const auto offset = stride < 0 ? -static_cast<int64_t>(stride) * (pixels.height - 1) : 0;
            const auto* row = first && offset <= length ? first + offset : nullptr;
            const bool copied = CopyRows(row, stride, first, length, pixels);
            buffer->Unlock();
            return copied;
        }
    }

    struct CameraCapture::State
    {
        // A retired graph can still own a frame while its video worker unwinds.
        inline static std::timed_mutex mutex;
        std::condition_variable_any changed;
        std::atomic<bool> stopped{false}, blocked{true};
        bool active = false;
        uint64_t revision = 0;
        std::wstring device;
        QcCameraLayout layout{};
        CameraPixels pixels, previous;
        bool failed = false, compositionFailed = false;
        int64_t composedAt = 0;
        int canvasWidth = 0, canvasHeight = 0;
        Reader read;

        bool Current(uint64_t expected) const { return !stopped && !blocked && active && revision == expected; }
        HRESULT Open(uint64_t expected, const auto& create)
        {
            // Keep the permit from the final consent check through the synchronous
            // driver call. Revocation can block new submissions without this permit.
            std::lock_guard permit(cameraOpening);
            {
                std::lock_guard lock(mutex);
                if (!Current(expected)) return MF_E_SHUTDOWN;
            }
            const auto hr = create();
            return blocked || stopped ? MF_E_SHUTDOWN : hr;
        }
        void Clear() { pixels = {}; previous = {}; composedAt = 0; compositionFailed = false; }
        const CameraPixels* At(int64_t timeUs) const
        {
            if (blocked || !active) return nullptr;
            const auto& best = pixels.timeUs <= timeUs ? pixels : previous;
            return !best.bgra.empty() && best.timeUs <= timeUs && timeUs - best.timeUs <= MaxAgeUs ? &best : nullptr;
        }
        void Publish(uint64_t expected, CameraPixels next)
        {
            if (Current(expected) && (pixels.bgra.empty() || next.timeUs - pixels.timeUs >= FrameIntervalUs))
            {
                previous = std::move(pixels);
                pixels = std::move(next);
            }
        }

        class Callback final : public IMFSourceReaderCallback
        {
        public:
            Callback(std::weak_ptr<State> state, uint64_t revision) : state_(std::move(state)), revision_(revision) {}

            HRESULT STDMETHODCALLTYPE QueryInterface(REFIID iid, void** value) override
            {
                if (!value) return E_POINTER;
                *value = nullptr;
                if (iid != IID_IUnknown && iid != __uuidof(IMFSourceReaderCallback)) return E_NOINTERFACE;
                *value = static_cast<IMFSourceReaderCallback*>(this);
                AddRef();
                return S_OK;
            }
            ULONG STDMETHODCALLTYPE AddRef() override { return InterlockedIncrement(&refs_); }
            ULONG STDMETHODCALLTYPE Release() override
            {
                const ULONG remaining = InterlockedDecrement(&refs_);
                if (!remaining) delete this;
                return remaining;
            }
            HRESULT STDMETHODCALLTYPE OnReadSample(HRESULT status, DWORD, DWORD flags, LONGLONG, IMFSample* next) override
            {
                return Notify(status, flags, next);
            }
            HRESULT STDMETHODCALLTYPE OnEvent(DWORD, IMFMediaEvent* event) override
            {
                MediaEventType type = MEUnknown;
                if (SUCCEEDED(event->GetType(&type)) &&
                    (type == MEVideoCaptureDeviceRemoved || type == MEVideoCaptureDevicePreempted))
                    return Notify(E_FAIL, 0, nullptr);
                HRESULT status = S_OK;
                if (SUCCEEDED(event->GetStatus(&status)) && FAILED(status)) Notify(status, 0, nullptr);
                return S_OK;
            }
            HRESULT STDMETHODCALLTYPE OnFlush(DWORD) override { return S_OK; }

            ComPtr<IMFSample> sample;
            int64_t timeUs = 0;
            bool ready = false, failed = false, closed = false; // State::mutex

        private:
            HRESULT Notify(HRESULT status, DWORD flags, IMFSample* next)
            {
                const auto time = NowUs();
                auto state = state_.lock();
                if (!state) return S_OK;
                std::lock_guard lock(state->mutex);
                if (closed || !state->Current(revision_)) return S_OK;
                constexpr DWORD invalid = MF_SOURCE_READERF_ERROR | MF_SOURCE_READERF_ENDOFSTREAM |
                    MF_SOURCE_READERF_NATIVEMEDIATYPECHANGED | MF_SOURCE_READERF_CURRENTMEDIATYPECHANGED;
                failed |= FAILED(status) || (flags & invalid);
                if (failed) state->Clear();
                else sample = next;
                timeUs = time;
                ready = true;
                state->changed.notify_one();
                return S_OK;
            }

            LONG refs_ = 1;
            std::weak_ptr<State> state_;
            uint64_t revision_;
        };

        static void Read(const std::shared_ptr<State>& state, uint64_t revision, const std::wstring& device)
        {
            std::unique_lock driver(cameraDriver, std::try_to_lock);
            if (!driver) return;
            MediaFoundation mf;
            if (FAILED(mf.startup)) return;
            ComPtr<IMFAttributes> attributes, options;
            MediaSource source;
            ComPtr<IMFSourceReader> reader;
            ComPtr<Callback> callback;
            callback.Attach(new Callback(state, revision));
            if (FAILED(VideoAttributes(&attributes)) ||
                FAILED(attributes->SetString(MF_DEVSOURCE_ATTRIBUTE_SOURCE_TYPE_VIDCAP_SYMBOLIC_LINK, device.c_str())) ||
                FAILED(attributes->SetUINT32(MF_DEVSOURCE_ATTRIBUTE_SOURCE_TYPE_VIDCAP_MAX_BUFFERS, 2)) ||
                FAILED(MFCreateAttributes(&options, 3)) ||
                FAILED(options->SetUnknown(MF_SOURCE_READER_ASYNC_CALLBACK, callback.Get())) ||
                FAILED(options->SetUINT32(MF_SOURCE_READER_DISCONNECT_MEDIASOURCE_ON_SHUTDOWN, TRUE)) ||
                FAILED(options->SetUINT32(MF_SOURCE_READER_ENABLE_VIDEO_PROCESSING, TRUE))) return;
            // Windows enforces desktop camera privacy and driver access during open/read.
            // Only the exact authorized symbolic link is passed, even on retries.
            if (FAILED(state->Open(revision, [&] { return MFCreateDeviceSource(attributes.Get(), &source.source); })) ||
                FAILED(MFCreateSourceReaderFromMediaSource(source.source.Get(), options.Get(), &reader)) ||
                FAILED(reader->SetStreamSelection(AllStreams, FALSE)) ||
                FAILED(reader->SetStreamSelection(VideoStream, TRUE))) return;
            int width = 0, height = 0;
            LONG stride = 0;
            if (FAILED(SetCameraType(reader.Get(), width, height, stride))) return;

            std::unique_lock lock(state->mutex);
            auto lastSample = std::chrono::steady_clock::now();
            while (state->Current(revision) && !callback->failed)
            {
                callback->ready = false;
                lock.unlock();
                const auto hr = reader->ReadSample(VideoStream, 0, nullptr, nullptr, nullptr, nullptr);
                lock.lock();
                if (FAILED(hr) || !state->changed.wait_until(lock, lastSample + SampleTimeout, [&] {
                    return callback->ready || !state->Current(revision);
                }) || !state->Current(revision) || callback->failed) break;

                auto sample = std::move(callback->sample);
                if (!sample)
                {
                    if (std::chrono::steady_clock::now() >= lastSample + SampleTimeout) break;
                    continue;
                }
                lastSample = std::chrono::steady_clock::now();
                const auto timeUs = callback->timeUs;
                if (!state->pixels.bgra.empty() && timeUs - state->pixels.timeUs < FrameIntervalUs) continue;
                lock.unlock();
                CameraPixels pixels{width, height, timeUs, {}};
                const bool copied = ReadPixels(sample.Get(), stride, pixels);
                sample.Reset();
                lock.lock();
                if (!copied || callback->failed) break;
                state->Publish(revision, std::move(pixels));
            }
            callback->closed = true;
            if (state->Current(revision)) state->Clear();
        }
    };

    HRESULT CameraCapture::Enumerate(QcCameraDeviceCallback callback)
    {
        if (!callback) return E_INVALIDARG;
        MediaFoundation mf;
        if (FAILED(mf.startup)) return mf.startup;
        ComPtr<IMFAttributes> attributes;
        HRESULT hr = VideoAttributes(&attributes);
        IMFActivate** devices = nullptr;
        UINT32 count = 0;
        if (SUCCEEDED(hr)) hr = MFEnumDeviceSources(attributes.Get(), &devices, &count);
        if (FAILED(hr)) return hr;
        for (UINT32 i = 0; i < count; ++i)
        {
            wchar_t *id = nullptr, *name = nullptr;
            if (SUCCEEDED(devices[i]->GetAllocatedString(MF_DEVSOURCE_ATTRIBUTE_SOURCE_TYPE_VIDCAP_SYMBOLIC_LINK, &id, nullptr)) && *id &&
                SUCCEEDED(devices[i]->GetAllocatedString(MF_DEVSOURCE_ATTRIBUTE_FRIENDLY_NAME, &name, nullptr)))
                callback(id, name);
            CoTaskMemFree(name);
            CoTaskMemFree(id);
            devices[i]->Release();
        }
        CoTaskMemFree(devices);
        return S_OK;
    }

    bool CameraCapture::ValidLayout(const QcCameraLayout& layout)
    {
        const auto unit = [](float value) { return value >= 0 && value <= 1; };
        return unit(layout.x) && unit(layout.y) && unit(layout.width) && unit(layout.height) &&
            layout.width > 0 && layout.height > 0 && layout.x < 1 && layout.y < 1 &&
            layout.x + layout.width <= 1.000001f && layout.y + layout.height <= 1.000001f &&
            (layout.crop == 0 || layout.crop == 1) && (layout.mirror == 0 || layout.mirror == 1);
    }

    CameraCapture::CameraCapture() : CameraCapture(State::Read) {}
    CameraCapture::CameraCapture(Reader read) : state_(std::make_shared<State>()) { state_->read = std::move(read); }
    CameraCapture::~CameraCapture() { Stop(); }

    CameraConfiguration CameraCapture::ConfirmInactive()
    {
        {
            std::unique_lock lock(State::mutex, std::defer_lock);
            if (!lock.try_lock_for(ConsentWait)) return CameraConfiguration::Busy;
        }
        return WaitForOpen();
    }

    CameraConfiguration CameraCapture::Configure(std::wstring device, bool enabled, bool visible, QcCameraLayout layout)
    {
        using Result = CameraConfiguration;
        if (enabled && (device.empty() || !ValidLayout(layout))) return Result::Unsupported;
        auto& state = *state_;
        if (!enabled || !visible)
        {
            if (Deactivate() == Result::Busy) return Result::Busy;
            return WaitForOpen();
        }
        std::unique_lock lock(state.mutex, std::defer_lock);
        if (!lock.try_lock_for(ConsentWait)) return Result::Busy;
        if (state.stopped) return Result::Unsupported;
        if (!thread_.joinable()) thread_ = std::thread(Run, state_);
        if (state.blocked || !state.active || device != state.device)
        {
            ++state.revision;
            state.Clear();
            state.failed = false;
            state.device = std::move(device);
            state.active = true;
            state.blocked = false;
            state.changed.notify_one();
        }
        state.layout = layout;
        return Result::Applied;
    }

    CameraConfiguration CameraCapture::Deactivate()
    {
        auto& state = *state_;
        // Close admission before waiting for a frame already holding the submission lock.
        state.blocked = true;
        std::unique_lock lock(state.mutex, std::defer_lock);
        if (!lock.try_lock_for(ConsentWait)) return CameraConfiguration::Busy;
        ++state.revision;
        state.active = false;
        state.device.clear();
        state.Clear();
        state.changed.notify_all();
        return CameraConfiguration::Applied;
    }

    void CameraCapture::Revoke() { Deactivate(); }

    void CameraCapture::Stop()
    {
        auto& state = *state_;
        if (state.stopped.exchange(true)) return;
        Revoke();
        if (thread_.joinable())
        {
            if (WaitForSingleObject(thread_.native_handle(), static_cast<DWORD>(WorkerStopWait.count())) == WAIT_OBJECT_0)
                thread_.join();
            else
                thread_.detach(); // The worker owns State and the single driver slot until it exits.
        }
    }

    void CameraCapture::Run(const std::shared_ptr<State>& state)
    {
        std::unique_lock lock(state->mutex);
        while (!state->stopped)
        {
            state->changed.wait(lock, [&] { return (state->active && !state->blocked) || state->stopped; });
            if (state->stopped) break;
            const auto revision = state->revision;
            try
            {
                auto device = state->device;
                lock.unlock();
                state->read(state, revision, device);
            }
            catch (...) { /* Device or allocation failure must leave recording running. */ }
            if (!lock.owns_lock()) lock.lock();
            if (state->Current(revision))
            {
                state->Clear();
                state->failed = true;
                state->changed.notify_all();
                state->changed.wait_for(lock, RetryDelay, [&] { return !state->Current(revision); });
            }
        }
    }

    CameraCapture::Frame CameraCapture::LockFrame(int64_t captureUs)
    {
        if (state_->blocked) return {{}, nullptr, {}};
        std::unique_lock lock(state_->mutex);
        const auto* pixels = state_->At(captureUs);
        if (!pixels) return {{}, nullptr, {}};
        return {std::move(lock), pixels, state_->layout};
    }

    void CameraCapture::ReportComposition(bool composed, int width, int height)
    {
        state_->compositionFailed = !composed || width <= 0 || height <= 0;
        if (state_->compositionFailed) return;
        state_->composedAt = NowUs();
        state_->canvasWidth = width;
        state_->canvasHeight = height;
    }

    CameraPreviewStatus CameraCapture::ReadPreview(uint8_t* destination, int capacity, int* info)
    {
        if (state_->blocked) return CameraPreviewStatus::Inactive;
        std::unique_lock lock(state_->mutex, std::try_to_lock);
        if (!lock) return CameraPreviewStatus::Waiting;
        if (state_->blocked || !state_->active) return CameraPreviewStatus::Inactive;
        const auto now = NowUs();
        const auto* pixels = state_->At(now);
        if (pixels && state_->compositionFailed) return CameraPreviewStatus::Unsupported;
        if (!pixels || !state_->composedAt || now - state_->composedAt > SampleTimeout.count() * 1000)
            return !pixels && state_->failed ? CameraPreviewStatus::Unavailable : CameraPreviewStatus::Waiting;
        if (info)
        {
            info[0] = info[1] = 0;
            info[2] = state_->canvasWidth;
            info[3] = state_->canvasHeight;
        }
        if (destination && info)
        {
            constexpr int limit = 320;
            const int longest = std::max(pixels->width, pixels->height);
            const int width = longest <= limit ? pixels->width : std::max(1, pixels->width * limit / longest);
            const int height = longest <= limit ? pixels->height : std::max(1, pixels->height * limit / longest);
            if (capacity >= width * height * 4)
            {
                for (int y = 0; y < height; ++y)
                {
                    const auto* row = pixels->bgra.data() + (y * pixels->height / height) * pixels->width * 4;
                    for (int x = 0; x < width; ++x)
                        std::memcpy(destination + (y * width + x) * 4, row + (x * pixels->width / width) * 4, 4);
                }
                info[0] = width;
                info[1] = height;
            }
        }
        return CameraPreviewStatus::Live;
    }

    bool CameraCapture::TestLifecycle()
    {
        using Result = CameraConfiguration;
        constexpr QcCameraLayout layout{0.5f, 0.5f, 0.5f, 0.5f, 0, 0};
        constexpr int64_t firstTime = 1'000'000;
        struct Fixture
        {
            std::condition_variable_any activity;
            std::vector<std::wstring> opened;
            size_t closed = 0;
            bool disconnected = false;
        };
        auto fixture = std::make_shared<Fixture>();
        auto& [activity, opened, closed, disconnected] = *fixture;
        CameraCapture camera([fixture](const std::shared_ptr<State>& state, uint64_t revision, const std::wstring& id) {
            auto& [activity, opened, closed, disconnected] = *fixture;
            std::unique_lock lock(state->mutex);
            if (!state->Current(revision)) return;
            opened.push_back(id);
            if (!disconnected)
                state->Publish(revision, {1, 1, firstTime, {1, 2, 3, 4}});
            activity.notify_one();
            state->changed.wait_for(lock, 5s, [&] { return disconnected || !state->Current(revision); });
            if (state->Current(revision)) state->Clear();
            ++closed;
            activity.notify_one();
        });
        auto& state = *camera.state_;
        const auto waitFor = [&](size_t opens, size_t closes) {
            std::unique_lock lock(state.mutex);
            return activity.wait_for(lock, 5s, [&] { return opened.size() >= opens && closed >= closes; });
        };
        const auto hasFrame = [&](int64_t time) { return camera.LockFrame(time).pixels != nullptr; };
        if (camera.Configure(L"", true, true, layout) != Result::Unsupported ||
            camera.Configure(L"first", true, false, layout) != Result::Applied || camera.thread_.joinable() ||
            camera.Configure(L"first", true, true, layout) != Result::Applied || !waitFor(1, 0)) return false;
        if (hasFrame(firstTime - 1) || !hasFrame(firstTime) || hasFrame(firstTime + MaxAgeUs + 1)) return false;
        uint64_t initial;
        {
            std::lock_guard lock(state.mutex);
            initial = state.revision;
            state.Publish(initial, {1, 1, firstTime + FrameIntervalUs - 1, {9, 9, 9, 9}});
            const auto* first = state.At(firstTime);
            if (!first || first->bgra.front() != 1) return false;
            state.Publish(initial, {1, 1, firstTime + FrameIntervalUs, {9, 9, 9, 9}});
            const auto* latest = state.At(firstTime + FrameIntervalUs);
            const auto* earlier = state.At(firstTime);
            if (!earlier || earlier->bgra.front() != 1 || !latest || latest->bgra.front() != 9) return false;
        }
        auto moved = layout;
        moved.mirror = 1;
        if (camera.Configure(L"first", true, true, moved) != Result::Applied) return false;
        {
            const auto current = camera.LockFrame(firstTime + FrameIntervalUs);
            if (!current.pixels || !current.layout.mirror || state.revision != initial) return false;
        }
        uint8_t preview[]{0, 0, 0, 0};
        int info[4]{};
        {
            const auto now = NowUs();
            std::lock_guard lock(state.mutex);
            state.pixels = {1, 1, now, {21, 22, 23, 24}};
            camera.ReportComposition(false, 640, 360);
        }
        if (camera.ReadPreview(preview, sizeof preview, info) != CameraPreviewStatus::Unsupported) return false;
        {
            std::lock_guard lock(state.mutex);
            camera.ReportComposition(true, 640, 360);
        }
        if (camera.ReadPreview(preview, sizeof preview, info) != CameraPreviewStatus::Live ||
            preview[0] != 21 || preview[3] != 24 ||
            info[0] != 1 || info[1] != 1 || info[2] != 640 || info[3] != 360) return false;
        if (camera.Configure(L"first", true, false, layout) != Result::Applied || hasFrame(firstTime) ||
            camera.ReadPreview(nullptr, 0, nullptr) != CameraPreviewStatus::Inactive ||
            !waitFor(1, 1) || camera.Configure(L"first", true, true, layout) != Result::Applied || !waitFor(2, 1)) return false;
        {
            std::lock_guard lock(state.mutex);
            disconnected = true;
            state.changed.notify_one();
        }
        {
            std::unique_lock lock(state.mutex);
            if (!state.changed.wait_for(lock, 5s, [&] { return state.failed; })) return false;
        }
        if (!waitFor(2, 2) || hasFrame(firstTime) ||
            camera.ReadPreview(nullptr, 0, nullptr) != CameraPreviewStatus::Unavailable) return false;
        {
            std::lock_guard lock(state.mutex);
            disconnected = false;
        }
        if (!waitFor(3, 2) || !hasFrame(firstTime) ||
            camera.Configure(L"second", true, true, layout) != Result::Applied || !waitFor(4, 3)) return false;
        {
            std::lock_guard lock(state.mutex);
            state.Publish(initial, {1, 1, firstTime + FrameIntervalUs, {9, 9, 9, 9}});
            const auto* latest = state.At(firstTime + FrameIntervalUs);
            if (!latest || latest->bgra.front() != 1) return false;
            if (opened != std::vector<std::wstring>{L"first", L"first", L"first", L"second"}) return false;
        }
        camera.Revoke();
        if (hasFrame(firstTime) || !waitFor(4, 4)) return false;
        if (camera.Configure(L"second", true, true, layout) != Result::Applied || !waitFor(5, 4)) return false;
        camera.Stop();
        if (!waitFor(5, 5) || hasFrame(firstTime) ||
            camera.Configure(L"second", true, true, layout) != Result::Unsupported) return false;

        CameraPixels bottomUp{1, 2, 0, std::vector<uint8_t>(8)};
        const uint8_t padded[]{1, 2, 3, 4, 0, 0, 0, 0, 5, 6, 7, 8};
        return CopyRows(padded + 8, -8, padded, sizeof padded, bottomUp) &&
            bottomUp.bgra == std::vector<uint8_t>{5, 6, 7, 8, 1, 2, 3, 4} &&
            !CopyRows(padded, -8, padded, sizeof padded, bottomUp);
    }

    bool CameraCapture::TestRevocation()
    {
        using Result = CameraConfiguration;
        constexpr QcCameraLayout layout{0.5f, 0.5f, 0.5f, 0.5f, 0, 0};
        constexpr int64_t time = 1'000'000;
        for (const bool opening : {false, true})
        {
            struct Fixture
            {
                std::promise<void> paused, resume;
                std::promise<HRESULT> ended;
                bool createCalled = false;
            };
            auto fixture = std::make_shared<Fixture>();
            auto paused = fixture->paused.get_future();
            auto resume = fixture->resume.get_future().share();
            auto ended = fixture->ended.get_future();
            CameraCapture camera([fixture, resume, opening](const std::shared_ptr<State>& state, uint64_t revision, const std::wstring&) {
                const auto pause = [&] {
                    fixture->paused.set_value();
                    resume.wait_for(5s);
                };
                if (!opening) pause();
                fixture->ended.set_value(state->Open(revision, [&] {
                    if (opening) pause();
                    fixture->createCalled = true;
                    return S_OK;
                }));
            });
            if (camera.Configure(L"fixture", true, true, layout) != Result::Applied ||
                paused.wait_for(5s) != std::future_status::ready) return false;
            auto& state = *camera.state_;
            {
                std::lock_guard lock(state.mutex);
                state.Publish(state.revision, {1, 1, time, {1, 2, 3, 4}});
            }
            {
                // Hold a PiP frame across revocation, as both encoders do during submission.
                const auto submitted = camera.LockFrame(time);
                if (!submitted.pixels) return false;
                auto hide = std::async(std::launch::async, [&] { return camera.Configure({}, false, false, {}); });
                if (hide.get() != Result::Busy || camera.LockFrame(time).pixels) return false;
                auto inactive = std::async(std::launch::async, ConfirmInactive);
                if (inactive.get() != Result::Busy) return false;
            }
            const auto hide = camera.Configure({}, false, false, {});
            if (hide != (opening ? Result::Busy : Result::Applied) || camera.LockFrame(time).pixels) return false;
            if (opening)
            {
                camera.Stop();
                if (ended.wait_for(0ms) == std::future_status::ready || ConfirmInactive() != Result::Busy) return false;
            }
            fixture->resume.set_value();
            if (ended.wait_for(5s) != std::future_status::ready || ended.get() != MF_E_SHUTDOWN ||
                fixture->createCalled != opening || WaitForOpen() != Result::Applied) return false;
        }
        return true;
    }
}
