#include "GroupCapture.h"
#include "Engine.h"
#include "GpuScale.h"
#include "ReplayUnion.h"

#include <dxgi1_2.h>
#include <dwmapi.h>
#include <timeapi.h>
#include <algorithm>
#include <atomic>
#include <cmath>
#include <ctime>
#include <cstring>
#include <limits>
#include <locale>
#include <set>
#include <sstream>

extern "C" {
#include <libavutil/time.h>
}

namespace qc
{
    // Preserve ordinary sample values, compress only peaks above -1.9 dBFS.
    // The derivative is continuous at the knee. Finite output stays below full scale.
    float SoftLimitPlaybackSample(float value)
    {
        if (!std::isfinite(value)) return 0.f;
        constexpr float knee = 0.8f;
        const float peak = std::abs(value);
        if (peak <= knee) return value;
        return std::copysign(knee + (1.f - knee) *
            std::tanh((peak - knee) / (1.f - knee)), value);
    }

    static std::atomic<int> authorizedVideoWorkers{ 0 };
    // ---------------------------------------------------------------------------------------------
    // PacketRing
    // ---------------------------------------------------------------------------------------------

    void PacketRing::Push(AVPacket* packet, int stream, int64_t timeUs, bool key, int64_t source,
        std::shared_ptr<const DiscordFrameLayout> discordLayout)
    {
        std::lock_guard guard(lock_);
        entries_.push_back({ packet, stream, timeUs, key, stream == 0 ? ++sequence_ : 0, source, std::move(discordLayout) });
        bytes_ += packet->size;
        if (stream == 0)
        {
            newestVideoUs_ = std::max(newestVideoUs_, timeUs);
            if (source != latestSource_)
            {
                latestSource_ = source;
                sourceFirstKeyUs_ = -1;
            }
            // Keep the epoch boundary even after its first keyframe ages out.
            if (key && sourceFirstKeyUs_ < 0)
            {
                sourceFirstKeyUs_ = timeUs;
                sourceFirstKeyStartsSession_ = sequence_ == 1;
            }
        }
        else newestAudioUs_ = std::max(newestAudioUs_, timeUs);
        // Keep a little more than the window so a keyframe at or before its start is always there.
        // Without video (not started yet or invalidated) audio alone must still stay bounded.
        const int64_t reference = newestVideoUs_ >= 0 ? newestVideoUs_ : newestAudioUs_;
        int64_t cutoff = reference - windowUs_ - 2000000;
        while (!entries_.empty() && entries_.front().timeUs < cutoff)
        {
            bytes_ -= entries_.front().packet->size;
            av_packet_free(&entries_.front().packet);
            entries_.pop_front();
        }
        // Video that stalls after its first frames pins the reference above, so audio would otherwise grow
        // without bound. Audio older than its own window plus slack can never be part of a replay that
        // ends at the newest audio, so trim it independently. Video and keyframes are left untouched.
        if (stream != 0 && newestVideoUs_ >= 0 && newestAudioUs_ - newestVideoUs_ > 2000000)
        {
            const int64_t audioCutoff = newestAudioUs_ - windowUs_ - 2000000;
            for (auto it = entries_.begin(); it != entries_.end();)
            {
                if (it->stream != 0 && it->timeUs < audioCutoff)
                {
                    bytes_ -= it->packet->size;
                    av_packet_free(&it->packet);
                    it = entries_.erase(it);
                }
                else ++it;
            }
        }
    }

    void PacketRing::Position(QcReplayPosition& position, int64_t* sourceStartUs)
    {
        std::lock_guard guard(lock_);
        if (sourceStartUs) *sourceStartUs = -1;
        // A marker represents the latest already encoded picture. Do not attach a new action to a frozen source.
        if (newestVideoUs_ < 0 || position.eventUs - newestVideoUs_ > 250'000) return;
        for (const auto& e : entries_)
            if (e.stream == 0 && e.key) { position.firstSequence = e.sequence; break; }
        if (!position.firstSequence) return;
        for (auto it = entries_.rbegin(); it != entries_.rend(); ++it)
            if (it->stream == 0 && it->timeUs <= position.eventUs && position.eventUs - it->timeUs <= 250'000)
            {
                position.sequence = it->sequence;
                position.frameUs = it->timeUs;
                position.source = it->source;
                if (sourceStartUs && it->source == latestSource_) *sourceStartUs = sourceFirstKeyUs_;
                break;
            }
    }

    std::vector<PacketRing::Entry> PacketRing::Snapshot(int64_t fromUs, int64_t toUs, int64_t& startUs,
        QcReplaySpan* span, QcReplayAnchor* anchors, int count, int64_t boundedFrameUs,
        bool* shortenedAtSessionStart, int64_t requiredSource, AudioHistory* audioHistory)
    {
        std::lock_guard guard(lock_);
        if (requiredSource && (requiredSource != latestSource_ || sourceFirstKeyUs_ < 0)) return {};
        if (boundedFrameUs > 0) fromUs = std::max(fromUs, toUs - windowUs_);
        int64_t firstKey = -1, start = -1, firstKeyInRange = -1, latest = -1;
        bool firstKeyStartsSession = false;
        for (const auto& e : entries_)
        {
            if (e.stream != 0 || e.timeUs > toUs || (requiredSource && e.source != requiredSource)) continue;
            latest = std::max(latest, e.timeUs);
            if (!e.key) continue;
            if (firstKey < 0 || e.timeUs < firstKey)
            {
                firstKey = e.timeUs;
                // Only the initial graph's first video packet proves startup.
                // Packet sequence keeps increasing across eviction and clears.
                firstKeyStartsSession = e.sequence == 1 && e.source == 1;
            }
            if (e.timeUs <= fromUs) start = std::max(start, e.timeUs);
            if (e.timeUs >= fromUs && (firstKeyInRange < 0 || e.timeUs < firstKeyInRange)) firstKeyInRange = e.timeUs;
        }
        if (boundedFrameUs > 0) start = firstKeyInRange;
        else if (start < 0) start = firstKey;
        std::vector<Entry> result;
        startUs = start;
        if (shortenedAtSessionStart)
            *shortenedAtSessionStart = fromUs == 0 && start > 0 && start == firstKey && firstKeyStartsSession;
        if (start < 0 || (boundedFrameUs > 0 && latest < fromUs)) return result;
        if (boundedFrameUs > 0) toUs = std::min(toUs, latest + boundedFrameUs);
        if (requiredSource && std::any_of(entries_.begin(), entries_.end(), [&](const Entry& entry) {
            return entry.stream == 0 && entry.timeUs >= start && entry.timeUs <= toUs && entry.source != requiredSource;
        })) return {};
        // A partial snapshot would silently drop media; release it and report nothing retained.
        auto release = [&] { for (auto& copied : result) av_packet_free(&copied.packet); result.clear(); };
        std::map<int64_t, int64_t> offsets;
        AudioHistory retained{};
        try
        {
            for (int i = 0; i < count; ++i) offsets.emplace(anchors[i].sequence, -1);
            result.reserve(entries_.size());
        }
        catch (const std::bad_alloc&) { startUs = -1; return result; }
        if (span) *span = { start, start, latest - firstKey, -1, 0, 0 };
        for (const auto& e : entries_)
        {
            if (e.timeUs >= start && e.timeUs <= toUs)
            {
                AVPacket* clone = av_packet_clone(e.packet);
                if (!clone) { release(); return result; }
                try { result.push_back({ clone, e.stream, e.timeUs, e.key, e.sequence, e.source, e.discordLayout }); }
                catch (const std::bad_alloc&) { av_packet_free(&clone); release(); return result; }
                if (!span || e.stream != 0) continue;
                if (e.timeUs == start && e.key && !span->firstSource) span->firstSource = e.source;
                if (e.timeUs >= span->lastUs)
                {
                    span->lastUs = e.timeUs;
                    span->lastSource = e.source;
                }
                if (auto offset = offsets.find(e.sequence); offset != offsets.end()) offset->second = e.timeUs - start;
            }
            else if (audioHistory && e.timeUs < start && e.stream > 0 && e.stream <= MaxAudioStreams &&
                (sourceFirstKeyStartsSession_ || e.timeUs >= sourceFirstKeyUs_))
            {
                auto& history = retained[e.stream - 1];
                // Capture submits each audio stream in encoder order.
                history[0] = history[1];
                history[1] = e;
            }
        }
        if (audioHistory)
            for (size_t s = 0; s < retained.size(); ++s)
                for (size_t i = 0; i < retained[s].size(); ++i)
                {
                    auto e = retained[s][i];
                    if (e.packet) e.packet = av_packet_clone(e.packet);
                    (*audioHistory)[s][i] = e;
                }
        for (int i = 0; i < count; ++i) anchors[i].offsetUs = offsets.at(anchors[i].sequence);
        return result;
    }

    void PacketRing::Stats(int64_t& bytes, double& seconds)
    {
        std::lock_guard guard(lock_);
        bytes = bytes_;
        int64_t oldest = -1;
        for (const auto& e : entries_)
            if (e.stream == 0) { oldest = e.timeUs; break; }
        seconds = oldest < 0 ? 0 : std::min<double>((newestVideoUs_ - oldest) / 1e6, windowUs_ / 1e6);
    }

    bool PacketRing::TryMemoryStats(QcReplayMemoryStats& stats)
    {
        std::unique_lock guard(lock_, std::try_to_lock);
        if (!guard) return false;
        stats = {};
        int64_t firstUs = INT64_MAX, lastUs = INT64_MIN, firstVideoUs = INT64_MAX;
        for (const auto& e : entries_)
        {
            const AVPacket& packet = *e.packet;
            firstUs = std::min(firstUs, e.timeUs);
            lastUs = std::max(lastUs, e.timeUs);
            if (e.stream == 0)
            {
                ++stats.videoPackets;
                stats.videoPayloadBytes += packet.size;
                firstVideoUs = std::min(firstVideoUs, e.timeUs);
            }
            else
            {
                ++stats.audioPackets;
                stats.audioPayloadBytes += packet.size;
            }
            if (packet.buf) stats.referencedBufferBytes += packet.buf->size;
            for (int i = 0; i < packet.side_data_elems; ++i)
                stats.sideDataBytes += packet.side_data[i].size;
        }
        if (!entries_.empty()) stats.retainedSpanUs = lastUs - firstUs;
        if (stats.videoPackets) stats.videoSpanUs = newestVideoUs_ - firstVideoUs;
        return true;
    }

    void PacketRing::Clear()
    {
        std::lock_guard guard(lock_);
        for (auto& e : entries_) av_packet_free(&e.packet);
        entries_.clear();
        bytes_ = 0;
        newestVideoUs_ = -1;
        latestSource_ = 0;
        sourceFirstKeyUs_ = -1;
        sourceFirstKeyStartsSession_ = false;
        newestAudioUs_ = -1;
    }

    // ---------------------------------------------------------------------------------------------
    // Monitors
    // ---------------------------------------------------------------------------------------------

    namespace
    {
        struct PhysicalDpi
        {
            DPI_AWARENESS_CONTEXT previous = SetThreadDpiAwarenessContext(DPI_AWARENESS_CONTEXT_PER_MONITOR_AWARE_V2);
            ~PhysicalDpi() { if (previous) SetThreadDpiAwarenessContext(previous); }
        };

        RECT PhysicalBounds(const DXGI_OUTPUT_DESC& output)
        {
            DEVMODEW mode{};
            mode.dmSize = sizeof mode;
            if (EnumDisplaySettingsW(output.DeviceName, ENUM_CURRENT_SETTINGS, &mode) && mode.dmPelsWidth && mode.dmPelsHeight)
                return { mode.dmPosition.x, mode.dmPosition.y,
                    mode.dmPosition.x + static_cast<LONG>(mode.dmPelsWidth), mode.dmPosition.y + static_cast<LONG>(mode.dmPelsHeight) };
            return output.DesktopCoordinates;
        }
    }

    int EnumOutputs(QcOutput* outputs, int max)
    {
        IDXGIFactory1* factory = nullptr;
        if (FAILED(CreateDXGIFactory1(__uuidof(IDXGIFactory1), reinterpret_cast<void**>(&factory)))) return 0;
        int count = 0;
        IDXGIAdapter1* adapter = nullptr;
        for (UINT a = 0; factory->EnumAdapters1(a, &adapter) != DXGI_ERROR_NOT_FOUND; a++)
        {
            DXGI_ADAPTER_DESC1 ad{};
            adapter->GetDesc1(&ad);
            IDXGIOutput* output = nullptr;
            for (UINT o = 0; adapter->EnumOutputs(o, &output) != DXGI_ERROR_NOT_FOUND; o++)
            {
                DXGI_OUTPUT_DESC od{};
                HRESULT result = output->GetDesc(&od);
                output->Release();
                if (FAILED(result) || !od.AttachedToDesktop) continue;
                RECT bounds = PhysicalBounds(od);
                if (count < max && outputs)
                {
                    QcOutput& q = outputs[count];
                    q.adapter = static_cast<int>(a);
                    q.output = static_cast<int>(o);
                    q.left = bounds.left;
                    q.top = bounds.top;
                    q.right = bounds.right;
                    q.bottom = bounds.bottom;
                    wcsncpy_s(q.deviceName, od.DeviceName, _TRUNCATE);
                    wcsncpy_s(q.adapterName, ad.Description, _TRUNCATE);
                }
                count++;
            }
            adapter->Release();
        }
        factory->Release();
        return count;
    }

    std::string DisplayDiagnostics()
    {
        std::string result;
        IDXGIFactory1* factory = nullptr;
        if (FAILED(CreateDXGIFactory1(IID_PPV_ARGS(&factory)))) return "DXGI unavailable";
        IDXGIAdapter1* adapter = nullptr;
        for (UINT a = 0; factory->EnumAdapters1(a, &adapter) == S_OK; a++)
        {
            IDXGIOutput* output = nullptr;
            for (UINT o = 0; adapter->EnumOutputs(o, &output) == S_OK; o++)
            {
                DXGI_OUTPUT_DESC raw{};
                HRESULT hr = output->GetDesc(&raw);
                output->Release();
                if (FAILED(hr) || !raw.AttachedToDesktop) continue;
                RECT bounds = PhysicalBounds(raw);
                int scale = 0;
                if (HMODULE shcore = LoadLibraryExW(L"shcore.dll", nullptr, LOAD_LIBRARY_SEARCH_SYSTEM32))
                {
                    using GetScale = HRESULT(WINAPI*)(HMONITOR, int*);
                    if (auto getScale = reinterpret_cast<GetScale>(GetProcAddress(shcore, "GetScaleFactorForMonitor"))) getScale(raw.Monitor, &scale);
                    FreeLibrary(shcore);
                }
                char line[256];
                snprintf(line, sizeof line, " | DXGI caller %ldx%ld; EnumDisplaySettings %ldx%ld at %ld,%ld; monitor scale %d%%; system DPI %u\n",
                    raw.DesktopCoordinates.right - raw.DesktopCoordinates.left, raw.DesktopCoordinates.bottom - raw.DesktopCoordinates.top,
                    bounds.right - bounds.left, bounds.bottom - bounds.top, bounds.left, bounds.top, scale, GetDpiForSystem());
                result += Narrow(raw.DeviceName) + line;
            }
            adapter->Release();
        }
        factory->Release();
        return result;
    }

    namespace
    {
        bool SameVideoFormat(const StreamInfo& before, const StreamInfo& after)
        {
            const auto& a = *before.params;
            const auto& b = *after.params;
            return before.timeBase.num == after.timeBase.num && before.timeBase.den == after.timeBase.den &&
                a.codec_id == b.codec_id && a.format == b.format && a.width == b.width && a.height == b.height &&
                a.profile == b.profile && a.level == b.level && a.field_order == b.field_order &&
                a.color_range == b.color_range && a.color_space == b.color_space && a.color_primaries == b.color_primaries &&
                a.color_trc == b.color_trc && a.sample_aspect_ratio.num == b.sample_aspect_ratio.num &&
                a.sample_aspect_ratio.den == b.sample_aspect_ratio.den && a.extradata_size == b.extradata_size &&
                (a.extradata_size == 0 || (a.extradata && b.extradata && std::memcmp(a.extradata, b.extradata, a.extradata_size) == 0));
        }

        struct MonitorTarget
        {
            int adapter = -1, output = -1;
            uint64_t hmonitor = 0;
            int width = 0, height = 0;
        };

        bool FindMonitor(const std::wstring& device, MonitorTarget& target)
        {
            PhysicalDpi dpi;
            IDXGIFactory1* factory = nullptr;
            if (FAILED(CreateDXGIFactory1(__uuidof(IDXGIFactory1), reinterpret_cast<void**>(&factory)))) return false;
            bool found = false;
            IDXGIAdapter1* adapter = nullptr;
            for (UINT a = 0; !found && factory->EnumAdapters1(a, &adapter) != DXGI_ERROR_NOT_FOUND; a++)
            {
                IDXGIOutput* output = nullptr;
                for (UINT o = 0; !found && adapter->EnumOutputs(o, &output) != DXGI_ERROR_NOT_FOUND; o++)
                {
                    DXGI_OUTPUT_DESC od{};
                    HRESULT result = output->GetDesc(&od);
                    output->Release();
                    if (FAILED(result) || !od.AttachedToDesktop) continue;
                    RECT bounds = PhysicalBounds(od);
                    bool primary = bounds.left == 0 && bounds.top == 0;
                    bool match = device.empty() ? primary : _wcsicmp(device.c_str(), od.DeviceName) == 0;
                    if (od.AttachedToDesktop && match)
                    {
                        target.adapter = static_cast<int>(a);
                        target.output = static_cast<int>(o);
                        target.hmonitor = reinterpret_cast<uint64_t>(od.Monitor);
                        target.width = bounds.right - bounds.left;
                        target.height = bounds.bottom - bounds.top;
                        found = true;
                    }
                }
                adapter->Release();
            }
            factory->Release();
            return found;
        }

        bool MatchesDisplayIdentity(const std::wstring& device, const std::wstring& expected)
        {
            if (expected.empty()) return true;
            DISPLAY_DEVICEW monitor{};
            monitor.cb = sizeof monitor;
            if (!EnumDisplayDevicesW(device.c_str(), 0, &monitor, EDD_GET_DEVICE_INTERFACE_NAME)
                || _wcsicmp(monitor.DeviceID, expected.c_str()) != 0)
                return false;
            // A cloned source can represent more than the authorized physical target.
            return !EnumDisplayDevicesW(device.c_str(), 1, &monitor, EDD_GET_DEVICE_INTERFACE_NAME);
        }

        bool GameOnMonitor(const QcGameWindow& game, HANDLE process, HMONITOR monitor)
        {
            if (!game.handle) return true;
            DWORD pid = 0;
            return process && WaitForSingleObject(process, 0) == WAIT_TIMEOUT &&
                GetWindowThreadProcessId(game.handle, &pid) == game.thread && pid == game.process &&
                IsWindowVisible(game.handle) && !IsIconic(game.handle) &&
                MonitorFromWindow(game.handle, MONITOR_DEFAULTTONULL) == monitor;
        }

        enum class VideoLoss { None, Interrupted, WindowChanged, WindowMinimized, WindowOccluded, WindowHidden };

        VideoLoss CheckGameWindow(const QcGameWindow& game, HANDLE process, HMONITOR monitor)
        {
            DWORD pid = 0, cloaked = 0;
            if (!monitor || !process || WaitForSingleObject(process, 0) != WAIT_TIMEOUT ||
                GetWindowThreadProcessId(game.handle, &pid) != game.thread || pid != game.process)
                return VideoLoss::WindowChanged;
            if (IsIconic(game.handle)) return VideoLoss::WindowMinimized;
            if (!IsWindowVisible(game.handle) ||
                FAILED(DwmGetWindowAttribute(game.handle, DWMWA_CLOAKED, &cloaked, sizeof cloaked)) || cloaked)
                return VideoLoss::WindowHidden;
            if (MonitorFromWindow(game.handle, MONITOR_DEFAULTTONULL) != monitor)
                return VideoLoss::WindowChanged;

            RECT bounds{};
            POINT origin{};
            if (!GetClientRect(game.handle, &bounds) || IsRectEmpty(&bounds) || !ClientToScreen(game.handle, &origin))
                return VideoLoss::WindowHidden;
            OffsetRect(&bounds, origin.x, origin.y);
            // Walk the windows above the game, considering any visible overlap.
            // Ignore our click-through feedback overlays, which do not belong to the captured HWND.
            int checked = 0;
            for (HWND above = GetWindow(game.handle, GW_HWNDPREV); above; above = GetWindow(above, GW_HWNDPREV))
            {
                if (++checked > 512) return VideoLoss::WindowOccluded;
                RECT rect{}, overlap{};
                if (!IsWindowVisible(above) || IsIconic(above) || !GetWindowRect(above, &rect) ||
                    !IntersectRect(&overlap, &bounds, &rect)) continue;
                if (SUCCEEDED(DwmGetWindowAttribute(above, DWMWA_CLOAKED, &cloaked, sizeof cloaked)) && cloaked) continue;
                DWORD abovePid = 0;
                GetWindowThreadProcessId(above, &abovePid);
                constexpr LONG_PTR feedback = WS_EX_LAYERED | WS_EX_TRANSPARENT | WS_EX_NOACTIVATE;
                if (abovePid == GetCurrentProcessId() && (GetWindowLongPtrW(above, GWL_EXSTYLE) & feedback) == feedback) continue;
                if (SUCCEEDED(DwmGetWindowAttribute(above, DWMWA_EXTENDED_FRAME_BOUNDS, &rect, sizeof rect)) &&
                    !IntersectRect(&overlap, &bounds, &rect)) continue;
                return VideoLoss::WindowOccluded;
            }
            return VideoLoss::None;
        }

        const char* GameWindowError(VideoLoss loss)
        {
            switch (loss)
            {
                case VideoLoss::WindowMinimized: return "The game window is minimized.";
                case VideoLoss::WindowOccluded: return "The game window is covered by another window.";
                case VideoLoss::WindowHidden: return "The game window is hidden or has no visible content.";
                default: return "The game window or its verified display changed.";
            }
        }

        struct Area
        {
            int x = 0, y = 0, width = 0, height = 0;
        };

        /// The centered part of a monitor with the shape aw:ah (the whole monitor for 0 or when it already has that
        /// shape), a multiple of 8 wide (AMD's AV1 encoder pads other widths) and even in height. Mirrors
        /// RecordingPresets.Area in the app.
        Area CenterArea(int mw, int mh, int aw, int ah)
        {
            int w = mw, h = mh;
            if (aw > 0 && ah > 0 && mw > 0 && mh > 0)
            {
                double ratio = static_cast<double>(aw) / ah, monitorRatio = static_cast<double>(mw) / mh;
                if (std::abs(monitorRatio / ratio - 1) >= 0.01)
                {
                    if (monitorRatio > ratio) w = static_cast<int>(mh * ratio);
                    else h = static_cast<int>(mw / ratio);
                }
            }
            w &= ~7;
            h &= ~1;
            return { ((mw - w) / 2) & ~1, ((mh - h) / 2) & ~1, w, h };
        }

        /// Notices when the picture has gone flat (a solid image encodes to keyframes of a few hundred bytes, real
        /// screen content to tens or hundreds of KB). A capture that has gone stale after a display change, a sleep
        /// or a game switching modes can keep sending black frames; starting it again brings the picture back.
        class FlatWatch
        {
        public:
            /// Call for each keyframe; true when the capture should be started again.
            bool Keyframe(int bytes, int flatBelow, int64_t nowUs)
            {
                if (bytes >= flatBelow)
                {
                    flatSinceUs_ = -1;
                    retryUs_ = FirstRetryUs; // real picture: a later flat spell gets the quick check again
                    return false;
                }
                if (flatSinceUs_ < 0) flatSinceUs_ = nowUs;
                return nowUs - flatSinceUs_ >= retryUs_;
            }

            /// After a restart for flatness: if the picture is still flat (a genuinely black screen), wait longer.
            void Restarted()
            {
                flatSinceUs_ = -1;
                retryUs_ = std::min<int64_t>(retryUs_ * 4, 300'000'000);
            }

            int64_t RetryUs() const { return retryUs_; }

        private:
            static constexpr int64_t FirstRetryUs = 5'000'000;
            int64_t flatSinceUs_ = -1;
            int64_t retryUs_ = FirstRetryUs;
        };
    }

    // ---------------------------------------------------------------------------------------------
    // Video
    // ---------------------------------------------------------------------------------------------

    /// State shared with the video thread. Held by shared_ptr so a capture call that never returns
    /// (e.g. a static screen with window capture) can't touch freed memory after Stop gives up on it.
    struct Engine::Shared
    {
        explicit Shared(int64_t windowUs) : ring(windowUs) {}

        std::wstring monitorDevice;
        std::wstring displayIdentity;
        QcGameWindow game{};
        bool companionMode = false;
        std::mutex companionLock;
        std::vector<QcGameWindow> companionWindows;
        HWND companionMain = nullptr;
        DiscordOptions discordOptions;
        int64_t discordStartupGrant = 0;
        QcDiscordLayout discordLayout{}; // videoLock; latest published layout transition
        std::atomic<int> companionRevision{0};
        HANDLE gameProcess = nullptr;
        HMONITOR gameMonitor = nullptr;
        std::atomic<bool> windowCaptureUnavailable{ false };
        std::atomic<VideoLoss> videoLoss{ VideoLoss::None };
        bool FixedGameWindow() const { return videoOptions.backend == GameWindowGraphicsBackend; }
        bool RequiresVisibleGame() const { return FixedGameWindow() || videoOptions.backend == GameDisplayFallbackBackend; }
        bool AuthorizedVideo() const { return !displayIdentity.empty() && (videoOptions.backend == 3 || RequiresVisibleGame()); }
        bool VideoLost() const { return videoLoss != VideoLoss::None; }
        void InvalidateVideo(VideoLoss reason = VideoLoss::Interrupted)
        {
            std::lock_guard guard(videoLock);
            InvalidateVideoLocked(reason);
        }
        void InvalidateVideoLocked(VideoLoss reason = VideoLoss::Interrupted)
        {
            auto valid = VideoLoss::None;
            if (videoLoss.compare_exchange_strong(valid, reason)) ring.Clear();
        }
        void CheckAuthorizedVideoStall(int64_t now)
        {
            std::lock_guard guard(videoLock);
            const int64_t last = lastFrameUs;
            if (last != 0 && now - last >= 10'000'000) InvalidateVideoLocked();
        }
        void PushVideoLocked(AVPacket* packet, int64_t timeUs, bool key, int64_t source, int64_t now,
            std::shared_ptr<const DiscordFrameLayout> frameLayout = {})
        {
            ring.Push(packet, 0, timeUs, key, source, std::move(frameLayout));
            if (AuthorizedVideo())
            {
                lastFrameUs = now;
                hasVideoOutput = true;
            }
        }
        void PushAudio(AVPacket* packet, int stream, int64_t timeUs)
        {
            if (AuthorizedVideo())
            {
                std::lock_guard guard(videoLock);
                if (VideoLost()) av_packet_free(&packet);
                else ring.Push(packet, stream, timeUs, true);
            }
            else ring.Push(packet, stream, timeUs, true);
        }
        int aspectWidth = 0, aspectHeight = 0;     // record the centered part with this shape; 0 = the whole monitor
        int fps = 60, outWidth = 0, outHeight = 0, videoKbps = 0;
        bool cursor = true;
        std::string encoder;
        QcVideoOptions videoOptions{};
        int64_t t0 = 0;
        int64_t replaySession = 0;
        int64_t startedUtcUs = 0;

        std::atomic<bool> stop{ false };
        HANDLE videoStarted = CreateEventW(nullptr, TRUE, FALSE, nullptr);
        std::string startError;

        // Capture threads. A restart starts a new one with the next generation; an older one stops as soon as it
        // notices, and never adds to the ring again (it may be stuck in a call that doesn't return for a while).
        std::atomic<int> generation{ 0 };
        std::mutex videoLock;                      // held while a capture thread checks its generation and pushes
        std::atomic<int> runningVideoThreads{ 0 };
        std::atomic<int64_t> lastFrameUs{ 0 };     // engine clock; 0 until the first frame
        std::atomic<bool> hasVideoOutput{ false };
        std::atomic<bool> usingDuplication{ true };
        std::atomic<bool> usingFallback{ false };  // Graphics Capture only because Desktop Duplication wasn't available
        std::atomic<bool> rebuildRequested{ false };
        // A window to record instead of the monitor (a game's): just it, without what's on top of it.
        std::mutex targetLock;
        HWND window = nullptr;
        int windowWidth = 0, windowHeight = 0, windowKbps = 0;
        std::atomic<bool> windowMode{ false };
        std::atomic<int> testFreezeMs{ 0 };        // tests: make the capture thread hang this long
        std::atomic<int> testFlatBelow{ 0 };       // tests: treat keyframes smaller than this as flat

        PacketRing ring;
        std::mutex infoLock;
        std::shared_ptr<StreamInfo> video;
        int64_t nextSource = 0; // protected by videoLock when publishing a capture graph

        std::atomic<int> width{ 0 }, height{ 0 };
        std::atomic<int64_t> dropped{ 0 };
        std::mutex statsLock;
        std::deque<int64_t> frameTimes; // trailing FPS for the recording HUD
        struct VideoDescription
        {
            bool duplication, window, hasClient;
            int sourceWidth, sourceHeight, outputWidth, outputHeight, kbps;
        } videoDescription{};
        std::string videoSample;

        ~Shared()
        {
            if (gameProcess) CloseHandle(gameProcess);
            CloseHandle(videoStarted);
        }
    };

    namespace
    {
        struct VideoPipe
        {
            AVFilterGraph* graph = nullptr;
            AVFilterContext* sink = nullptr;
            AVCodecContext* encoder = nullptr;
            GpuScale scaler;
            bool duplication = false;
            bool fallback = false; // Graphics Capture only because Desktop Duplication wasn't available

            ~VideoPipe() { Close(); }

            void Close()
            {
                avcodec_free_context(&encoder);
                scaler.Close();
                avfilter_graph_free(&graph);
                sink = nullptr;
            }

            /// The graphics card's encoder through Windows (Media Foundation) takes NV12 pictures only, and converting on
            /// the graphics card can't be relied on (scale_d3d11 fails on some drivers): those frames are copied back
            /// and converted on the CPU, which costs about a core at 1440p60. It's only for when the card's own route
            /// can't be used.
            static bool NeedsSystemFrames(const Engine::Shared& s) { return s.encoder.ends_with("_mf"); }

            bool TryBuild(const char* source, const std::string& args, AVBufferRef* device, bool systemFrames, std::string& error)
            {
                avfilter_graph_free(&graph);
                graph = avfilter_graph_alloc();
                AVFilterContext* src = avfilter_graph_alloc_filter(graph, avfilter_get_by_name(source), "src");
                if (!src) { error = std::string(source) + " is not available in this FFmpeg build"; return false; }
                src->hw_device_ctx = av_buffer_ref(device);
                int ret = avfilter_init_str(src, args.c_str());
                AVFilterContext* last = src;
                if (ret >= 0 && systemFrames)
                {
                    graph->scale_sws_opts = av_strdup("threads=0");
                    const char* chain[][3] = { { "hwdownload", "download", nullptr }, { "format", "bgra", "pix_fmts=bgra" },
                                               { "format", "nv12", "pix_fmts=nv12" } };
                    for (const auto& [filter, name, filterArgs] : chain)
                    {
                        AVFilterContext* f = avfilter_graph_alloc_filter(graph, avfilter_get_by_name(filter), name);
                        ret = f ? avfilter_init_str(f, filterArgs) : AVERROR(ENOMEM);
                        if (ret >= 0) ret = avfilter_link(last, 0, f, 0);
                        if (ret < 0) break;
                        last = f;
                    }
                }
                if (ret >= 0)
                {
                    sink = avfilter_graph_alloc_filter(graph, avfilter_get_by_name("buffersink"), "sink");
                    ret = avfilter_init_str(sink, nullptr);
                }
                if (ret >= 0) ret = avfilter_link(last, 0, sink, 0);
                if (ret >= 0) ret = avfilter_graph_config(graph, nullptr);
                if (ret < 0)
                {
                    error = std::string("Starting screen capture (") + source + ") failed: " + AvError(ret);
                    avfilter_graph_free(&graph);
                    sink = nullptr;
                    return false;
                }
                return true;
            }

            bool Build(const Engine::Shared& s, const MonitorTarget& m, const Area& a, AVBufferRef* device, int kbps, std::string& error)
            {
                bool scaled = s.outWidth > 0 && (s.outWidth != a.width || s.outHeight != a.height);
                // Both sources crop on the GPU: Desktop Duplication copies just that rectangle, Graphics Capture
                // samples (and scales) only the area inside its crop margins.
                char dda[256], wgc[384];
                snprintf(dda, sizeof dda, "output_idx=%d:framerate=%d:draw_mouse=%d:video_size=%dx%d:offset_x=%d:offset_y=%d:dup_frames=1",
                    m.output, s.fps, s.cursor ? 1 : 0, a.width, a.height, a.x, a.y);
                snprintf(wgc, sizeof wgc, "hmonitor=%llu:max_framerate=%d:capture_cursor=%d:width=%d:height=%d:resize_mode=scale"
                    ":crop_left=%d:crop_top=%d:crop_right=%d:crop_bottom=%d",
                    static_cast<unsigned long long>(m.hmonitor), s.fps, s.cursor ? 1 : 0, scaled ? s.outWidth : 0, scaled ? s.outHeight : 0,
                    a.x, a.y, m.width - a.x - a.width, m.height - a.y - a.height);

                // High-rate Auto retains Graphics Capture first. Explicit choices keep their selected backend.
                bool preferGraphics = s.videoOptions.backend == 2 || s.videoOptions.backend == 4 ||
                    (s.videoOptions.backend == 0 && s.fps > 60);
                bool system = NeedsSystemFrames(s);
                std::string ddaError, wgcError;
                auto tryBackend = [&](bool useDuplication) {
                    Close();
                    duplication = useDuplication;
                    return useDuplication
                        ? TryBuild("ddagrab", dda, device, system, ddaError) &&
                            (!scaled || scaler.Open(av_buffersink_get_hw_frames_ctx(sink), s.outWidth, s.outHeight, ddaError)) && OpenEncoder(s, kbps, ddaError)
                        : TryBuild("gfxcapture", wgc, device, system, wgcError) && OpenEncoder(s, kbps, wgcError);
                };
                fallback = false;
                if (tryBackend(!preferGraphics)) return true;
                error = preferGraphics ? wgcError : ddaError;
                if (s.videoOptions.backend == 0 && tryBackend(preferGraphics))
                {
                    // A persistent GPU-scaler incompatibility should not restart a healthy WGC graph every few seconds.
                    fallback = !preferGraphics && !scaled;
                    Log(LogCategory::Capture, "Preferred monitor backend unavailable; using fallback", LogSeverity::Warning);
                    return true;
                }
                if (s.videoOptions.backend == 0) error += "; fallback failed: " + (preferGraphics ? ddaError : wgcError);
                return false;
            }

            /// Just the window, wherever it is and whatever is in front of it (overlay windows, notifications); if
            /// its size changes it's scaled to the size it started at, keeping its shape.
            bool BuildWindow(const Engine::Shared& s, HWND window, int width, int height, AVBufferRef* device, std::string& error)
            {
                char wgc[256];
                snprintf(wgc, sizeof wgc, "hwnd=%llu:max_framerate=%d:capture_cursor=%d:width=%d:height=%d:resize_mode=scale_aspect%s",
                    static_cast<unsigned long long>(reinterpret_cast<uintptr_t>(window)), s.fps, s.cursor ? 1 : 0, width, height,
                    s.FixedGameWindow() ? ":display_border=1" : "");
                fallback = false;
                duplication = false;
                return TryBuild("gfxcapture", wgc, device, NeedsSystemFrames(s), error);
            }

            bool OpenEncoder(const Engine::Shared& s, int videoKbps, std::string& error,
                AVBufferRef* groupFrames = nullptr)
            {
                const AVCodec* codec = avcodec_find_encoder_by_name(s.encoder.c_str());
                if (!codec) { error = "Encoder " + s.encoder + " is not available"; return false; }
                encoder = avcodec_alloc_context3(codec);
                encoder->width = groupFrames ? s.outWidth : av_buffersink_get_w(sink);
                encoder->height = groupFrames ? s.outHeight : av_buffersink_get_h(sink);
                encoder->pix_fmt = groupFrames ? AV_PIX_FMT_D3D11 : static_cast<AVPixelFormat>(av_buffersink_get_format(sink));
                if (AVBufferRef* frames = groupFrames ? groupFrames : scaler.Frames() ? scaler.Frames() : av_buffersink_get_hw_frames_ctx(sink))
                {
                    encoder->hw_frames_ctx = av_buffer_ref(frames);
                    auto* context = reinterpret_cast<AVHWFramesContext*>(frames->data);
                    encoder->width = context->width;
                    encoder->height = context->height;
                }
                encoder->time_base = AVRational{ 1, s.fps };
                encoder->framerate = AVRational{ s.fps, 1 };
                encoder->gop_size = s.fps; // a keyframe every second: clips start close to the requested length
                encoder->max_b_frames = 0;
                encoder->bit_rate = static_cast<int64_t>(videoKbps) * 1000;
                encoder->rc_max_rate = static_cast<int64_t>(videoKbps) * 1500;
                encoder->rc_buffer_size = videoKbps * 2000;
                encoder->color_range = AVCOL_RANGE_MPEG;
                encoder->colorspace = AVCOL_SPC_BT709;
                encoder->color_primaries = AVCOL_PRI_BT709;
                encoder->color_trc = AVCOL_TRC_BT709;
                encoder->flags |= AV_CODEC_FLAG_GLOBAL_HEADER;

                AVDictionary* options = nullptr;
                const std::string& name = s.encoder;
                // Keyframes forced by the clock (see VideoLoop) must be real ones that a clip can start on.
                av_dict_set(&options, name.find("_nvenc") != std::string::npos || name == "libx264" ? "forced-idr" : "forced_idr", "1", 0);
                if (name.find("_amf") != std::string::npos)
                {
                    av_dict_set(&options, "usage", "transcoding", 0);
                    av_dict_set(&options, "quality", "balanced", 0);
                    av_dict_set(&options, "rc", "vbr_peak", 0);
                }
                else if (name.find("_nvenc") != std::string::npos)
                {
                    av_dict_set(&options, "preset", s.videoOptions.nvencPreset == 2 ? "p2" : s.videoOptions.nvencPreset == 1 ? "p3" : "p4", 0);
                    av_dict_set(&options, "tune", "hq", 0);
                    av_dict_set(&options, "rc", "vbr", 0);
                }
                else if (name.find("_qsv") != std::string::npos)
                {
                    av_dict_set(&options, "preset", "medium", 0);
                }
                else if (name.find("_mf") != std::string::npos)
                {
                    // The graphics card's encoder through Windows; never Windows' own software one.
                    av_dict_set(&options, "hw_encoding", "1", 0);
                    av_dict_set(&options, "rate_control", "pc_vbr", 0);
                }
                int ret = avcodec_open2(encoder, codec, &options);
                av_dict_free(&options);
                if (ret < 0)
                {
                    error = "Opening encoder " + name + " failed: " + AvError(ret);
                    avcodec_free_context(&encoder);
                    return false;
                }
                return true;
            }
        };

        /// One capture thread: captures, encodes and fills the ring until stopped or replaced by a newer generation.
        /// Every (re)start looks the monitor up again and opens a new graphics device, since a display change can
        /// move, resize or invalidate the old ones.

        // Separate acquisition mode: no ddagrab, monitor gfxcapture, or fallback.
        // WGC HWND sources share exactly one GPU compositor, encoder and packet ring.
        void GroupVideoLoop(std::shared_ptr<Engine::Shared> s, int generation)
        {
            s->runningVideoThreads++;
            CoInitializeEx(nullptr, COINIT_MULTITHREADED);
            timeBeginPeriod(1);
            AVBufferRef* device = nullptr;
            AVFrame* frame = av_frame_alloc();
            AVPacket* packet = av_packet_alloc();
            VideoPipe pipe;
            GroupCapture group;
            const bool mirrorMode = s->videoOptions.backend == 5;
            int revision = -1, publishedRevision = -1;
            bool started = false;
            struct SubmittedLayout { int64_t pts = -1; DiscordFrameLayout layout{}; };
            std::array<SubmittedLayout, 64> submitted{};
            std::shared_ptr<const DiscordFrameLayout> publishedLayout;
            std::vector<QcGameWindow> windows;
            HWND main = nullptr;
            const auto applyRevision = [&] {
                if (revision == s->companionRevision) return true;
                {
                    // A revision is small, and the capture thread never waits
                    // for a writer or holds this lock during GPU/WGC work.
                    std::unique_lock lock(s->companionLock, std::try_to_lock);
                    if (!lock) return false;
                    windows = s->companionWindows;
                    main = s->companionMain;
                    revision = s->companionRevision;
                }
                std::string error;
                if (!group.Update(windows, main, error)) throw std::runtime_error(error);
                return true;
            };
            int64_t lastKey = -1;
            const auto current = [&] {
                return !s->stop && !s->VideoLost() && s->generation == generation;
            };
            auto fail = [&](const std::string& message) {
                if (current()) s->InvalidateVideo();
                if (!started) {
                    s->startError = message;
                    SetEvent(s->videoStarted);
                }
                Log(LogCategory::Capture, "Companion capture stopped safely", LogSeverity::Warning);
            };
            try
            {
                MonitorTarget monitor{};
                if (!FindMonitor(s->monitorDevice, monitor)) throw std::runtime_error("Companion GPU disappeared");
                int result=av_hwdevice_ctx_create(&device,AV_HWDEVICE_TYPE_D3D11VA,
                    std::to_string(monitor.adapter).c_str(),nullptr,0);
                if(result<0) throw std::runtime_error("Companion GPU allocation failed: "+AvError(result));
                std::string error;
                if (!frame || !packet) throw std::runtime_error("Discord video buffers unavailable");
                if (!group.Open(device, s->outWidth, s->outHeight, s->discordOptions, error, mirrorMode))
                    throw std::runtime_error(error);
                if(!pipe.OpenEncoder(*s,s->videoKbps,error,group.Frames()))
                    throw std::runtime_error(error);
                auto info=std::make_shared<StreamInfo>();
                info->params=avcodec_parameters_alloc();
                if(!info->params || avcodec_parameters_from_context(info->params,pipe.encoder)<0)
                    throw std::runtime_error("Companion encoder format unavailable");
                info->timeBase=pipe.encoder->time_base;
                int64_t source;
                {
                    std::scoped_lock lock(s->videoLock,s->infoLock);
                    if(!current()) throw std::runtime_error("Companion capture was revoked");
                    s->video=info;
                    source=++s->nextSource;
                }
                s->width=s->outWidth;
                s->height=s->outHeight;
                s->usingDuplication=false;
                s->usingFallback=false;
                s->windowMode=true;
                {
                    std::lock_guard lock(s->statsLock);
                    s->videoDescription={ false,true,true,s->outWidth,s->outHeight,s->outWidth,s->outHeight,s->videoKbps };
                    s->videoSample.clear();
                    s->frameTimes.clear();
                }
                s->lastFrameUs=NowUs();
                int64_t previous=-1;
                while(current())
                {
                    if (!started && !DiscordGrantCurrent(s->discordStartupGrant))
                        throw std::runtime_error("Discord startup authorization expired");
                    // DWM mirror hosts are HWNDs owned by this capture thread.
                    // Even application-cloaked windows need a message pump; without
                    // it Windows may mark the otherwise healthy app "Not Responding".
                    if (mirrorMode)
                    {
                        MSG message{};
                        for (int drained=0; drained<32 &&
                             PeekMessageW(&message,nullptr,0,0,PM_REMOVE); ++drained)
                        {
                            if (message.message==WM_QUIT)
                                throw std::runtime_error("Discord mirror thread was asked to quit");
                            TranslateMessage(&message);
                            DispatchMessageW(&message);
                        }
                    }
                    int64_t index=std::max<int64_t>(0,
                        (NowUs()-s->t0)*s->fps/1000000);
                    if(index<=previous)
                    {
                        std::this_thread::sleep_for(std::chrono::milliseconds(1));
                        continue;
                    }
                    previous=index;
                    const int previousRevision = revision;
                    if (!applyRevision()) continue;
                    // A window on a display other than its authorized binding is held
                    // per source by GroupCapture (no new frames) until managed code
                    // reauthorizes the new display or stops; the encoder continues.
                    const bool revised = previousRevision != revision;
                    av_frame_unref(frame);
                    error.clear();
                    DiscordFrameLayout layout{};
                    layout.status.sourceRevision = revision;
                    if (!group.Render(frame, layout, error, started ? 0 : s->discordStartupGrant))
                        throw std::runtime_error(error);
                    if (!frame->buf[0] || revision != s->companionRevision) continue;
                    submitted[static_cast<size_t>(index) % submitted.size()] = {index, layout};
                    frame->pts=index;
                    if (revised || lastKey < 0 || index - lastKey >= s->fps)
                    {
                        frame->pict_type=AV_PICTURE_TYPE_I;
                        lastKey=index;
                    }
                    else frame->pict_type=AV_PICTURE_TYPE_NONE;
                    if(avcodec_send_frame(pipe.encoder,frame)<0)
                        throw std::runtime_error("Companion GPU encoding failed");
                    av_frame_unref(frame);
                    int rc;
                    while((rc=avcodec_receive_packet(pipe.encoder,packet))==0)
                    {
                        if (packet->pts < 0) {
                            av_packet_unref(packet);
                            continue;
                        }
                        const bool key = (packet->flags & AV_PKT_FLAG_KEY) != 0;
                        const int64_t timeUs = packet->pts * 1000000 / s->fps;
                        const auto& stamp = submitted[static_cast<size_t>(packet->pts) % submitted.size()];
                        {
                            // Serialize publication with revocation and discard
                            // delayed packets from an older target authorization.
                            std::lock_guard lock(s->videoLock);
                            if (current() && (started || DiscordGrantCurrent(s->discordStartupGrant)) &&
                                stamp.pts == packet->pts &&
                                stamp.layout.status.sourceRevision == s->companionRevision &&
                                (publishedRevision == stamp.layout.status.sourceRevision || key))
                            {
                                const bool changed = !publishedLayout || !publishedLayout->SameComposition(stamp.layout);
                                auto nextLayout = changed ? std::make_shared<const DiscordFrameLayout>(stamp.layout) : publishedLayout;
                                if (auto* owned = MoveEncodedPacket(packet)) {
                                    publishedLayout = std::move(nextLayout);
                                    s->PushVideoLocked(owned, timeUs, key, source, NowUs(), publishedLayout);
                                    publishedRevision = stamp.layout.status.sourceRevision;
                                    auto& last = s->discordLayout;
                                    if (changed)
                                    {
                                        const auto sequence = last.sequence + 1;
                                        last = stamp.layout.status;
                                        last.sequence = sequence;
                                        last.frameUs = timeUs;
                                    }
                                    s->hasVideoOutput = true;
                                    if (!started) {
                                        started = true;
                                        SetEvent(s->videoStarted);
                                    }
                                }
                            }
                        }
                        av_packet_unref(packet);
                    }
                    if(rc!=AVERROR(EAGAIN) && rc!=AVERROR_EOF)
                        throw std::runtime_error("Companion packet encoding failed");
                    s->lastFrameUs=NowUs();
                    {
                        std::lock_guard lock(s->statsLock);
                        s->frameTimes.push_back(s->lastFrameUs);
                        while(!s->frameTimes.empty() && s->frameTimes.front()<s->lastFrameUs-1000000)
                            s->frameTimes.pop_front();
                    }
                    int64_t untilUs=s->t0+(index+1)*1000000/s->fps-NowUs();
                    if(untilUs>2000)
                        std::this_thread::sleep_for(std::chrono::microseconds(untilUs-1000));
                    else if(untilUs>0)
                        std::this_thread::sleep_for(std::chrono::milliseconds(1));
                }
            }
            catch(const std::exception& e)
            {
                fail(e.what());
            }
            av_frame_free(&frame);
            av_packet_free(&packet);
            pipe.Close();
            group.Close(); // Release WGC objects before clearing cached WinRT factories.
            // C++/WinRT caches activation factories across sessions. COM may unload
            // their implementation at CoUninitialize; keep no stale vtable pointers.
            ClearWinrtFactoryCache();
            av_buffer_unref(&device);
            timeEndPeriod(1);
            CoUninitialize();
            s->runningVideoThreads--;
        }

        void VideoLoop(std::shared_ptr<Engine::Shared> s, int generation)
        {
            PhysicalDpi dpi;
            if (s->companionMode) { GroupVideoLoop(s,generation); return; }
            s->runningVideoThreads++;
            CoInitializeEx(nullptr, COINIT_MULTITHREADED);
            // The capture source paces frames with short sleeps; at the default 15.6 ms timer granularity
            // a 60 fps frame interval often turns into two.
            timeBeginPeriod(1);
            AVBufferRef* device = nullptr;
            AVFrame* frame = av_frame_alloc();
            AVPacket* packet = av_packet_alloc();
            VideoPipe pipe;
            FlatWatch flat;
            bool reportStart = generation == 0; // the first thread tells Start how it went
            bool restartFailureReported = false;
            int64_t lastIndex = -1, lastKeyIndex = -1;
            int64_t retryDuplicationUs = 0, retryDuplicationWait = 5'000'000;
            int duplicationBusy = 0;
            AVRational sourceBase{ 1, 1000000 };
            int64_t sourceOffsetUs = INT64_MIN; // maps the capture source's timestamps onto the engine clock
            const bool diagnostics = s->videoOptions.diagnostics != 0;
            int64_t paceStartUs = 0, paceWaitUs = 0, paceEncodeUs = 0, paceFrames = 0, paceSkipped = 0, paceCaptured = 0;
            int64_t source = 0;
            struct
            {
                int64_t scaleUs = 0, scaled = 0, rejected = 0;
                int64_t submitUs = 0, drainUs = 0, ringUs = 0, packets = 0;
                int64_t maxWaitUs = 0, maxSubmitUs = 0;
            } timing;
            HMONITOR boundMonitor = nullptr;
            int64_t nextDisplayCheck = 0;
            auto current = [&] { return !s->stop && !s->VideoLost() && s->generation == generation; };
            auto verifySource = [&](bool checkDisplay) {
                auto loss = s->RequiresVisibleGame() ? CheckGameWindow(s->game, s->gameProcess, boundMonitor) :
                    GameOnMonitor(s->game, s->gameProcess, boundMonitor) ? VideoLoss::None : VideoLoss::Interrupted;
                if (loss == VideoLoss::None && checkDisplay && !MatchesDisplayIdentity(s->monitorDevice, s->displayIdentity))
                    loss = s->RequiresVisibleGame() ? VideoLoss::WindowChanged : VideoLoss::Interrupted;
                if (loss == VideoLoss::None) return true;
                if (current()) s->InvalidateVideo(loss);
                return false;
            };
            auto closeCapture = [&] {
                pipe.Close();
                av_buffer_unref(&device);
            };

            while (current())
            {
                if (!pipe.graph)
                {
                    std::string error;
                    MonitorTarget monitor;
                    Area area;
                    HWND window;
                    int windowWidth, windowHeight, kbps;
                    {
                        std::lock_guard guard(s->targetLock);
                        window = s->window;
                        windowWidth = s->windowWidth;
                        windowHeight = s->windowHeight;
                        kbps = window ? s->windowKbps : s->videoKbps;
                    }
                    if (s->FixedGameWindow())
                    {
                        window = s->game.handle;
                        windowWidth = s->outWidth;
                        windowHeight = s->outHeight;
                        kbps = s->videoKbps;
                    }
                    bool ok;
                    if (window && !s->FixedGameWindow())
                    {
                        // The graphics card of the monitor the window is on.
                        MONITORINFOEXW info{};
                        info.cbSize = sizeof info;
                        ok = GetMonitorInfoW(MonitorFromWindow(window, MONITOR_DEFAULTTONEAREST), &info) && FindMonitor(info.szDevice, monitor);
                        if (!ok) error = "The game window's monitor wasn't found.";
                    }
                    else
                    {
                        ok = FindMonitor(s->monitorDevice, monitor)
                            && MatchesDisplayIdentity(s->monitorDevice, s->displayIdentity);
                        boundMonitor = reinterpret_cast<HMONITOR>(monitor.hmonitor);
                        if (ok) ok = verifySource(false);
                        if (!ok) error = s->RequiresVisibleGame() ? GameWindowError(s->videoLoss) :
                            "The authorized display or game location changed before capture could start.";
                    }
                    if (ok)
                    {
                        area = CenterArea(monitor.width, monitor.height, s->aspectWidth, s->aspectHeight);
                        int ret = av_hwdevice_ctx_create(&device, AV_HWDEVICE_TYPE_D3D11VA, std::to_string(monitor.adapter).c_str(), nullptr, 0);
                        if (ret < 0)
                        {
                            ok = false;
                            error = "Couldn't open the graphics card: " + AvError(ret);
                        }
                    }
                    if (s->FixedGameWindow() || window)
                    {
                        if (ok && s->FixedGameWindow() && ProbeWindowItemRefusal(window))
                        {
                            ok = false;
                            s->windowCaptureUnavailable = verifySource(true);
                            error = s->windowCaptureUnavailable ? "Windows Graphics Capture could not open the game window." :
                                GameWindowError(s->videoLoss);
                        }
                        else if (ok && !pipe.BuildWindow(*s, window, windowWidth, windowHeight, device, error))
                        {
                            ok = false;
                            // FFmpeg graph failure does not identify the stage (item, conversion, sink,
                            // configuration). Never widen capture scope on an ambiguous failure.
                            if (s->FixedGameWindow() && !verifySource(true))
                                error = GameWindowError(s->videoLoss);
                        }
                    }
                    else ok = ok && pipe.Build(*s, monitor, area, device, kbps, error);
                    // Desktop Duplication is refused while an older capture thread still holds it; that one usually
                    // lets go within moments, so try again briefly before settling for Graphics Capture.
                    if (ok && pipe.fallback && duplicationBusy < 3 && current())
                    {
                        duplicationBusy++;
                        closeCapture();
                        Sleep(500);
                        continue;
                    }
                    duplicationBusy = 0;
                    if (window) ok = ok && pipe.OpenEncoder(*s, kbps, error);
                    MonitorTarget confirmed;
                    if (ok && !s->displayIdentity.empty() &&
                        (!verifySource(true) || !FindMonitor(s->monitorDevice, confirmed) ||
                            confirmed.hmonitor != monitor.hmonitor || confirmed.adapter != monitor.adapter ||
                            confirmed.output != monitor.output))
                    {
                        ok = false;
                        error = s->RequiresVisibleGame() ? GameWindowError(s->videoLoss) :
                            "The authorized display or game location changed while capture was starting.";
                    }
                    if (!ok)
                    {
                        closeCapture();
                        if (reportStart)
                        {
                            s->startError = error;
                            SetEvent(s->videoStarted);
                            break;
                        }
                        if (s->FixedGameWindow() || (!s->displayIdentity.empty() && (!boundMonitor || !verifySource(true))))
                        {
                            if (current()) s->InvalidateVideo();
                            break;
                        }
                        if (!restartFailureReported) Log(LogCategory::Capture, "Capture restart failed", LogSeverity::Error);
                        restartFailureReported = true;
                        Sleep(1000);
                        continue;
                    }
                    restartFailureReported = false;

                    auto info = std::make_shared<StreamInfo>();
                    info->params = avcodec_parameters_alloc();
                    avcodec_parameters_from_context(info->params, pipe.encoder);
                    info->timeBase = pipe.encoder->time_base;
                    {
                        std::scoped_lock guard(s->videoLock, s->infoLock);
                        if (!current()) break;
                        if (s->video && !SameVideoFormat(*s->video, *info))
                        {
                            Log(LogCategory::Capture, "Video format changed; starting a new replay buffer");
                            s->ring.Clear();
                        }
                        s->video = info;
                        source = ++s->nextSource;
                    }
                    s->width = pipe.encoder->width;
                    s->height = pipe.encoder->height;
                    s->usingDuplication = pipe.duplication;
                    s->usingFallback = pipe.fallback;
                    s->windowMode = window != nullptr;
                    {
                        RECT client{};
                        bool hasClient = window && GetClientRect(window, &client);
                        std::lock_guard guard(s->statsLock);
                        s->videoDescription = { pipe.duplication, window != nullptr, hasClient,
                            window ? (hasClient ? static_cast<int>(client.right - client.left) : windowWidth) : area.width,
                            window ? (hasClient ? static_cast<int>(client.bottom - client.top) : windowHeight) : area.height,
                            pipe.encoder->width, pipe.encoder->height, kbps };
                        s->videoSample.clear();
                        s->frameTimes.clear();
                        paceStartUs = diagnostics ? NowUs() : 0;
                        paceWaitUs = paceEncodeUs = paceFrames = paceSkipped = paceCaptured = 0;
                        timing = {};
                    }
                    lastKeyIndex = -1;
                    if (pipe.fallback) retryDuplicationUs = NowUs() + retryDuplicationWait;
                    else retryDuplicationWait = 5'000'000;
                    s->lastFrameUs = NowUs(); // the watchdog counts from here until the first frame
                    sourceBase = av_buffersink_get_time_base(pipe.sink);
                    sourceOffsetUs = INT64_MIN;
                    Log(LogCategory::Capture, pipe.duplication ? "Desktop Duplication capture started" :
                        window ? "Windows Graphics Capture started for a window" : "Windows Graphics Capture started for a display");
                    if (reportStart)
                    {
                        reportStart = false;
                        SetEvent(s->videoStarted);
                    }
                }

                if (s->game.handle && !s->RequiresVisibleGame() && !verifySource(false)) break;

                // Tests: hang the way a capture call that doesn't return would.
                if (int freeze = s->testFreezeMs.exchange(0); freeze > 0) Sleep(freeze);

                int64_t waitStartUs = diagnostics ? NowUs() : 0;
                int ret = av_buffersink_get_frame(pipe.sink, frame);
                int64_t gotFrameUs = diagnostics || !s->displayIdentity.empty() ? NowUs() : 0;
                if (!current())
                {
                    av_frame_unref(frame);
                    break;
                }
                bool checkDisplay = !s->displayIdentity.empty() && (ret < 0 || gotFrameUs >= nextDisplayCheck);
                if ((s->game.handle || checkDisplay) && !verifySource(checkDisplay))
                {
                    av_frame_unref(frame);
                    break;
                }
                if (checkDisplay) nextDisplayCheck = gotFrameUs + 250'000;
                if (ret < 0)
                {
                    if (s->AuthorizedVideo() && ret == AVERROR(EAGAIN))
                    {
                        Sleep(1);
                        continue;
                    }
                    if (s->AuthorizedVideo()) { s->InvalidateVideo(); break; }
                    Log(LogCategory::Capture, "Capture interrupted; restarting", LogSeverity::Warning, ret);
                    closeCapture();
                    Sleep(500);
                    continue;
                }
                if (s->rebuildRequested.exchange(false))
                {
                    av_frame_unref(frame);
                    Log(LogCategory::Capture, "Display changed; restarting capture");
                    closeCapture();
                    continue;
                }
                if (diagnostics)
                {
                    ++paceCaptured;
                    const int64_t waitUs = gotFrameUs - waitStartUs;
                    paceWaitUs += waitUs;
                    timing.maxWaitUs = std::max(timing.maxWaitUs, waitUs);
                }

                std::string scaleError;
                if (!pipe.scaler.Apply(frame, scaleError))
                {
                    av_frame_unref(frame);
                    if (s->AuthorizedVideo()) { s->InvalidateVideo(); break; }
                    Log(LogCategory::Capture, "Video scaling failed; restarting capture", LogSeverity::Error);
                    closeCapture();
                    Sleep(500);
                    continue;
                }

                // Place the frame on the fixed frame-rate grid by when it was captured. The source's own
                // timestamps are exact; anchor them to the engine clock once (again if they ever drift apart).
                int64_t now = NowUs();
                if (diagnostics && pipe.scaler.Frames())
                {
                    timing.scaleUs += now - gotFrameUs;
                    ++timing.scaled;
                }
                int64_t captureUs = now - s->t0;
                if (frame->pts != AV_NOPTS_VALUE)
                {
                    int64_t sourceUs = av_rescale_q(frame->pts, sourceBase, AVRational{ 1, 1000000 });
                    if (sourceOffsetUs == INT64_MIN || std::llabs(sourceUs + sourceOffsetUs - captureUs) > 200000)
                        sourceOffsetUs = captureUs - sourceUs;
                    captureUs = sourceUs + sourceOffsetUs;
                }
                // A frame that's a little late still takes the next slot; only a real gap skips slots.
                double slot = static_cast<double>(captureUs) * s->fps / 1e6;
                int64_t index;
                if (lastIndex < 0) index = std::llround(slot);
                else if (slot < lastIndex + 0.5) index = -1;                // same slot as the previous frame
                else if (slot < lastIndex + 2.0) index = lastIndex + 1;
                else index = std::llround(slot);
                if (index < 0)
                {
                    if (diagnostics) ++timing.rejected;
                    av_frame_unref(frame);
                    continue;
                }
                if (lastIndex >= 0 && index > lastIndex + 1 && pipe.duplication) s->dropped += index - lastIndex - 1;
                if (diagnostics && lastIndex >= 0 && index > lastIndex + 1) paceSkipped += index - lastIndex - 1;
                lastIndex = index;
                frame->pts = index;
                // A keyframe at least once a second by the clock, not only every `fps` frames: when the picture barely
                // changes Graphics Capture sends few frames, and a clip can only start on a keyframe.
                if (lastKeyIndex < 0 || index - lastKeyIndex >= s->fps)
                {
                    frame->pict_type = AV_PICTURE_TYPE_I;
                    lastKeyIndex = index;
                }
                else frame->pict_type = AV_PICTURE_TYPE_NONE;
                const int64_t submitStartUs = diagnostics ? NowUs() : 0;
                ret = avcodec_send_frame(pipe.encoder, frame);
                const int64_t submitEndUs = diagnostics ? NowUs() : 0;
                av_frame_unref(frame);
                if (ret < 0)
                {
                    if (s->AuthorizedVideo()) { s->InvalidateVideo(); break; }
                    Log(LogCategory::Capture, "Encoding failed; restarting capture", LogSeverity::Error, ret);
                    closeCapture();
                    continue;
                }
                bool flatPicture = false;
                if (diagnostics)
                {
                    const int64_t submitUs = submitEndUs - submitStartUs;
                    timing.submitUs += submitUs;
                    timing.maxSubmitUs = std::max(timing.maxSubmitUs, submitUs);
                }
                while (avcodec_receive_packet(pipe.encoder, packet) == 0)
                {
                    bool key = (packet->flags & AV_PKT_FLAG_KEY) != 0;
                    int flatBelow = s->testFlatBelow > 0 ? s->testFlatBelow.load() : std::max(4096, pipe.encoder->width * pipe.encoder->height / 1000);
                    if (!s->AuthorizedVideo() && key && flat.Keyframe(packet->size, flatBelow, now)) flatPicture = true;
                    int64_t timeUs = packet->pts * 1000000 / s->fps;
                    const int64_t ringStartUs = diagnostics ? NowUs() : 0;
                    {
                        std::lock_guard guard(s->videoLock);
                        if (current())
                            if (auto* owned = MoveEncodedPacket(packet))
                                s->PushVideoLocked(owned, timeUs, key, source, NowUs());
                    }
                    if (diagnostics)
                    {
                        ++timing.packets;
                        timing.ringUs += NowUs() - ringStartUs;
                    }
                    av_packet_unref(packet);
                }
                if (!s->AuthorizedVideo()) s->lastFrameUs = now;
                if (diagnostics)
                {
                    const int64_t pipelineEndUs = NowUs();
                    paceEncodeUs += pipelineEndUs - gotFrameUs;
                    timing.drainUs += pipelineEndUs - submitEndUs;
                    if (++paceFrames; pipelineEndUs - paceStartUs >= 5'000'000)
                    {
                        double seconds = (pipelineEndUs - paceStartUs) / 1e6;
                        char sample[640];
                        snprintf(sample, sizeof sample,
                            "%.1f source / %.1f submitted / %.1f encoded FPS | %lld same-slot rejects | %lld missing timeline slots\n"
                            "CPU wall time in ms: source wait %.2f (max %.2f), accepted frame pipeline %.2f, "
                            "local scale %.2f (%lld frames), submit %.2f (max %.2f), output handling %.2f, replay insertion %.2f per packet",
                            paceCaptured / seconds, paceFrames / seconds, timing.packets / seconds,
                            static_cast<long long>(timing.rejected), static_cast<long long>(paceSkipped),
                            paceWaitUs / 1000.0 / paceCaptured, timing.maxWaitUs / 1000.0, paceEncodeUs / 1000.0 / paceFrames,
                            timing.scaled ? timing.scaleUs / 1000.0 / timing.scaled : 0.0, static_cast<long long>(timing.scaled),
                            timing.submitUs / 1000.0 / paceFrames, timing.maxSubmitUs / 1000.0,
                            timing.drainUs / 1000.0 / paceFrames, timing.packets ? timing.ringUs / 1000.0 / timing.packets : 0.0);
                        std::lock_guard guard(s->statsLock);
                        s->videoSample = sample;
                        paceStartUs = pipelineEndUs;
                        paceWaitUs = paceEncodeUs = paceFrames = paceSkipped = paceCaptured = 0;
                        timing = {};
                    }
                }
                {
                    std::lock_guard guard(s->statsLock);
                    s->frameTimes.push_back(now);
                    while (!s->frameTimes.empty() && s->frameTimes.front() < now - 1000000) s->frameTimes.pop_front();
                }
                if (flatPicture)
                {
                    Log(LogCategory::Capture, "Flat picture detected; restarting capture", LogSeverity::Warning);
                    flat.Restarted();
                    closeCapture();
                }
                else if (pipe.fallback && now >= retryDuplicationUs)
                {
                    // Desktop Duplication may be free again (an old capture that held it has finished).
                    Log(LogCategory::Capture, "Retrying desktop duplication");
                    retryDuplicationWait = std::min<int64_t>(retryDuplicationWait * 2, 60'000'000);
                    closeCapture();
                }
            }

            closeCapture();
            av_packet_free(&packet);
            av_frame_free(&frame);
            // Same COM/WinRT factory-cache lifetime rule as companion capture.
            ClearWinrtFactoryCache();
            timeEndPeriod(1);
            CoUninitialize();
            s->runningVideoThreads--;
        }
    }

    // ---------------------------------------------------------------------------------------------
    // Engine
    // ---------------------------------------------------------------------------------------------

    Engine::Engine(const QcConfig& c, bool endpointMode, const QcEndpointTrack* endpoints, int endpointCount,
        QcVideoOptions video, const wchar_t* displayIdentity, const QcGameWindow* game,
        const QcGameWindow* companion, int companionCount, HWND companionMain, const QcDiscordConfig* discord)
        : shared_(std::make_shared<Shared>(static_cast<int64_t>(c.bufferSeconds) * 1000000)),
          monitor_(c.monitorDevice ? c.monitorDevice : L""),
          splitChat_(c.splitChat != 0), splitMusic_(c.splitMusic != 0), micSeparate_(c.micSeparate != 0),
          endpointMode_(endpointMode), audioKbps_(c.audioKbps)
    {
        shared_->videoOptions = video;
        shared_->companionMode = companionCount > 0;
        if (shared_->companionMode)
        {
            shared_->companionWindows.assign(companion, companion + companionCount);
            shared_->companionMain = companionMain;
            shared_->discordStartupGrant = discord->grantUntil;
            shared_->discordOptions.mainWidth = std::clamp(discord->mainWidth, DiscordMainWidthMinimum,
                DiscordMainWidthMaximum);
            shared_->discordOptions.allowWide = discord->allowWide != 0;
            if (discord->imagePath && wcsnlen_s(discord->imagePath, 32768) < 32768)
                shared_->discordOptions.imagePath = discord->imagePath;
        }
        if (displayIdentity) shared_->displayIdentity = displayIdentity;
        if (game) shared_->game = *game;
        for (int i = 0; !endpointMode_ && i < c.micCount; i++)
        {
            const wchar_t* id = c.micDeviceIds ? c.micDeviceIds[i] : nullptr;
            const wchar_t* title = c.micTitles ? c.micTitles[i] : nullptr;
            mics_.push_back({ SourceKind::Microphone, id ? id : L"", title && *title ? Narrow(title) : "Mic " + std::to_string(i + 1) });
        }
        for (int i = 0; i < endpointCount; i++)
            endpoints_.push_back({ endpoints[i].flow == 0 ? SourceKind::RenderLoopback : SourceKind::Microphone,
                endpoints[i].deviceId, Narrow(endpoints[i].title) });
        shared_->fps = std::clamp(c.fps, 10, 240);
        shared_->outWidth = c.outWidth & ~7;
        shared_->outHeight = c.outHeight & ~1;
        shared_->aspectWidth = std::max(0, c.aspectWidth);
        shared_->aspectHeight = std::max(0, c.aspectHeight);
        shared_->videoKbps = c.videoKbps;
        shared_->cursor = c.captureCursor != 0;
        shared_->encoder = c.encoder ? c.encoder : "libx264";
    }

    bool Engine::Start(std::string& error, bool& windowUnavailable)
    {
        if (shared_->RequiresVisibleGame() && (!shared_->game.handle || shared_->displayIdentity.empty()))
        {
            error = "The game window and its authorized display could not be verified.";
            return false;
        }
        // DWM mirrors only authenticated companion sources, never games or desktops.
        if (shared_->videoOptions.backend == 5 &&
            (!shared_->companionMode || shared_->companionWindows.empty() ||
             shared_->companionWindows.size() > DiscordMaxSources))
        {
            error = "Discord DWM mirroring requires authorized companion windows.";
            return false;
        }
        MonitorTarget monitor;
        if (shared_->companionMode)
        {
            MONITORINFOEXW mi{}; mi.cbSize=sizeof mi;
            const auto& first = shared_->companionWindows.front();
            if (!DiscordDisplayCurrent(first) || !GetMonitorInfoW(first.monitor, &mi) || !FindMonitor(mi.szDevice, monitor))
            {
                error="Companion GPU adapter unavailable.";
                return false;
            }
            monitor_ = mi.szDevice; // device selection only; no display capture
        }
        else if (!FindMonitor(monitor_, monitor) || !MatchesDisplayIdentity(monitor_, shared_->displayIdentity))
        {
            error = "The selected monitor is missing or could not be verified.";
            return false;
        }
        if (const auto& game = shared_->game; game.handle)
        {
            shared_->gameMonitor = reinterpret_cast<HMONITOR>(monitor.hmonitor);
            shared_->gameProcess = OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION | SYNCHRONIZE, FALSE, game.process);
            FILETIME created{}, exited{}, kernel{}, user{};
            if (!shared_->gameProcess || !GetProcessTimes(shared_->gameProcess, &created, &exited, &kernel, &user) ||
                ((static_cast<uint64_t>(created.dwHighDateTime) << 32) | created.dwLowDateTime) != static_cast<uint64_t>(game.started))
            {
                error = "The game moved or closed before capture could start.";
                return false;
            }
            if (shared_->RequiresVisibleGame())
            {
                const auto loss = CheckGameWindow(game, shared_->gameProcess, shared_->gameMonitor);
                if (loss != VideoLoss::None) { error = GameWindowError(loss); return false; }
            }
            else if (!GameOnMonitor(game, shared_->gameProcess, shared_->gameMonitor))
            {
                error = "The game moved or closed before capture could start.";
                return false;
            }
        }
        shared_->monitorDevice = monitor_;
        shared_->t0 = NowUs();
        static std::atomic<int64_t> nextReplaySession{ 0 };
        shared_->replaySession = ++nextReplaySession;
        shared_->startedUtcUs = av_gettime();

        auto addTrack = [&](const char* title, bool measureSignal = false) {
            auto track = std::make_unique<Track>();
            track->title = title;
            track->mixer = std::make_unique<TrackMixer>(shared_->t0, measureSignal, endpointMode_ && shared_->videoOptions.diagnostics != 0);
            if (!track->encoder.Open(audioKbps_, error)) return -1;
            tracks_.push_back(std::move(track));
            return static_cast<int>(tracks_.size()) - 1;
        };
        std::vector<int> micTracks;
        if (endpointMode_)
        {
            for (const auto& endpoint : endpoints_)
                if (addTrack(endpoint.title.c_str(), true) < 0) return false;
        }
        else
        {
            if (addTrack("Desktop") < 0) return false;
            if (splitChat_ && (chatTrack_ = addTrack("Chat")) < 0) return false;
            if (splitMusic_ && (musicTrack_ = addTrack("Music")) < 0) return false;
            // Microphones on one track are mixed together, each keeping its own place on the timeline.
            for (size_t i = 0; i < mics_.size(); i++)
            {
                int track = micSeparate_ ? addTrack(mics_[i].title.c_str(), true) : i == 0 ? addTrack("Mic", true) : micTracks[0];
                if (track < 0) return false;
                micTracks.push_back(track);
            }
        }
        // Voice clipping may only hear a microphone the user chose to record: the first such track, never a playback one.
        voiceTrack_ = -1;
        if (endpointMode_)
        {
            for (size_t i = 0; i < endpoints_.size() && voiceTrack_ < 0; i++)
                if (endpoints_[i].kind == SourceKind::Microphone) voiceTrack_ = static_cast<int>(i);
        }
        else if (!micTracks.empty()) voiceTrack_ = micTracks[0];

        // An ordinary player chooses one audio stream. With at least two stems,
        // encode a complete listening mix as stream 1 and keep the stems at 2..N.
        hybridAudio_ = tracks_.size() > 1;
        if (hybridAudio_ && !playbackMixEncoder_.Open(audioKbps_, error)) return false;

        if (shared_->AuthorizedVideo())
        {
            if (++authorizedVideoWorkers > 2)
            {
                --authorizedVideoWorkers;
                error = "Waiting for an earlier capture to release its device.";
                return false;
            }
            try
            {
                videoThread_ = std::thread([state = shared_] {
                    VideoLoop(state, 0);
                    --authorizedVideoWorkers;
                });
            }
            catch (const std::system_error&)
            {
                --authorizedVideoWorkers;
                error = "Could not start the capture worker.";
                return false;
            }
        }
        else videoThread_ = std::thread(VideoLoop, shared_, 0);
        if (WaitForSingleObject(shared_->videoStarted, 15000) != WAIT_OBJECT_0)
        {
            error = "Screen capture initialization timed out.";
            return false;
        }
        if (!shared_->startError.empty() || !shared_->video)
        {
            error = shared_->startError.empty() ? "Screen capture didn't start." : shared_->startError;
            windowUnavailable = shared_->windowCaptureUnavailable && !shared_->VideoLost();
            return false;
        }
        if (VideoSourceLost())
        {
            error = GameWindowError(shared_->videoLoss);
            return false;
        }

        auto captureEndpoint = [&](const Endpoint& endpoint, size_t track)
        {
            endpointSources_.push_back(std::make_unique<AudioSource>(endpoint.kind, 0, endpoint.deviceId, SampleRate,
                std::make_unique<MixerSink>(*tracks_[track]->mixer, SampleRate), static_cast<int>(track),
                endpointMode_ && shared_->videoOptions.diagnostics != 0));
        };
        if (endpointMode_)
        {
            for (size_t i = 0; i < endpoints_.size(); i++) captureEndpoint(endpoints_[i], i);
        }
        else
        {
            nativeRate_ = DefaultOutputRate();
            canceller_ = std::make_unique<Canceller>(nativeRate_, std::make_unique<MixerSink>(*tracks_[0]->mixer, nativeRate_));
            // Until the app reports its chat and music apps: everything except QuickClip's own previews.
            SetAudioProcesses(GetCurrentProcessId(), {}, {}, {}, {});
            for (size_t i = 0; i < mics_.size(); i++) captureEndpoint(mics_[i], static_cast<size_t>(micTracks[i]));
        }
        if (!tracks_.empty()) audioThread_ = std::thread([this] { AudioLoop(); });
        watchThread_ = std::thread([this] { WatchLoop(); });
        return true;
    }

    bool Engine::VideoSourceLost() const
    {
        return VideoSourceLoss() != 0;
    }

    int Engine::VideoSourceLoss() const
    {
        if (shared_->RequiresVisibleGame() && !shared_->VideoLost())
        {
            PhysicalDpi dpi;
            auto loss = CheckGameWindow(shared_->game, shared_->gameProcess, shared_->gameMonitor);
            if (loss == VideoLoss::None && !MatchesDisplayIdentity(shared_->monitorDevice, shared_->displayIdentity))
                loss = VideoLoss::WindowChanged;
            if (loss != VideoLoss::None) shared_->InvalidateVideo(loss);
        }
        return static_cast<int>(shared_->videoLoss.load());
    }

    bool Engine::HasVideoOutput() const
    {
        return shared_->hasVideoOutput && !VideoSourceLost();
    }

    void Engine::RequestRebuild()
    {
        if (shared_->AuthorizedVideo()) shared_->InvalidateVideo();
        else shared_->rebuildRequested = true;
    }

    bool Engine::UpdateCompanionWindows(const QcGameWindow* windows, int count, HWND main)
    {
        const bool placeholderOnly = count == 0 && !main;
        if (!shared_->companionMode || shared_->stop || shared_->VideoLost()) return false;
        std::vector<QcGameWindow> next, previous;
        if (!placeholderOnly) next.assign(windows, windows + count);
        bool unchanged = false;
        {
            std::lock_guard lock(shared_->companionLock);
            const auto& current = shared_->companionWindows;
            // A monitor change alone is a new display binding: publish it so the
            // capture thread resumes the held source and forces a keyframe.
            unchanged = main == shared_->companionMain && next.size() == current.size() &&
                std::equal(next.begin(), next.end(), current.begin(), [](const auto& a, const auto& b) {
                    return SameDiscordOwner(a, b) && a.monitor == b.monitor;
                });
            previous = current;
        }
        // Unchanged identities and bindings were validated when published; per-source
        // display holds and managed display checks cover later moves.
        if (unchanged) return true;
        if (!placeholderOnly && !ValidateDiscordGroup(windows, count, main, previous)) return false;
        if (!placeholderOnly && !VerifyDiscordPublishers(windows, count, previous)) return false;
        std::scoped_lock lock(shared_->videoLock, shared_->companionLock);
        if (shared_->stop || shared_->VideoLost()) return false;
        shared_->companionWindows = std::move(next);
        shared_->companionMain = main;
        ++shared_->companionRevision;
        return true;
    }

    bool Engine::GetDiscordLayout(QcDiscordLayout& layout) const
    {
        if (!shared_->companionMode) return false;
        std::lock_guard lock(shared_->videoLock);
        if (!shared_->discordLayout.sequence || shared_->VideoLost() || shared_->stop) return false;
        layout = shared_->discordLayout;
        return true;
    }

    void Engine::SetCaptureWindow(HWND window, int width, int height, int videoKbps)
    {
        if (shared_->videoOptions.backend >= 3) return; // Only legacy graphs accept HWND changes.
        {
            std::lock_guard guard(shared_->targetLock);
            shared_->window = window;
            // Encoders want an even size; AMD's AV1 encoder pads widths that aren't a multiple of 8.
            shared_->windowWidth = std::max(16, width & ~7);
            shared_->windowHeight = std::max(16, height & ~1);
            shared_->windowKbps = videoKbps > 0 ? videoKbps : shared_->videoKbps;
        }
        Log(LogCategory::Capture, window ? "Requested game window capture" : "Requested monitor capture");
        RestartVideo();
    }

    void Engine::TestFreezeVideo(int ms)
    {
        shared_->testFreezeMs = ms;
    }

    void Engine::TestFlatBelow(int bytes)
    {
        shared_->testFlatBelow = bytes;
    }

    /// Starts a new capture thread; the old one may be stuck in a call that doesn't return, and ends by itself
    /// (without touching the ring again) once it does.
    void Engine::RestartVideo()
    {
        std::lock_guard restart(videoRestartLock_);
        if (shared_->stop || VideoSourceLost()) return;
        int generation;
        {
            std::lock_guard guard(shared_->videoLock);
            generation = ++shared_->generation;
        }
        shared_->lastFrameUs = NowUs();
        if (videoThread_.joinable()) videoThread_.detach();
        videoThread_ = std::thread(VideoLoop, shared_, generation);
    }

    /// Watches for the picture stopping: a capture call stuck after a display change or a game switching modes
    /// would otherwise leave clips with sound but no video.
    void Engine::WatchLoop()
    {
        int64_t lastRestartUs = 0, retryUs = 3'000'000;
        while (!shared_->stop)
        {
            Sleep(250);
            int64_t now = NowUs(), quiet = now - shared_->lastFrameUs;
            if (shared_->AuthorizedVideo())
            {
                if (!VideoSourceLost()) shared_->CheckAuthorizedVideoStall(now);
                continue;
            }
            if (quiet < 1'000'000) retryUs = 3'000'000;
            // Desktop Duplication repeats the last frame while nothing changes, so it never goes quiet; Graphics
            // Capture only sends a frame when something does. As a stand-in for Desktop Duplication, though, it
            // shouldn't last: starting again moves back to Desktop Duplication once that's free.
            int64_t limit = shared_->usingDuplication ? retryUs
                : std::max<int64_t>(retryUs, shared_->usingFallback ? 5'000'000 : 15'000'000);
            // A game window sends nothing while it's minimized; starting again wouldn't change that.
            if (shared_->windowMode || VideoSourceLost()) continue;
            if (shared_->lastFrameUs == 0 || quiet < limit || now - lastRestartUs < limit) continue;
            if (shared_->runningVideoThreads >= 4) continue; // several are stuck already; wait for one to come back
            Log(LogCategory::Capture, "No picture received; restarting capture", LogSeverity::Warning);
            RestartVideo();
            lastRestartUs = now;
            retryUs = std::min<int64_t>(retryUs * 2, 60'000'000);
        }
    }

    Engine::~Engine()
    {
        shared_->stop = true;
        if (watchThread_.joinable()) watchThread_.join();
        if (audioThread_.joinable()) audioThread_.join();
        {
            // A stalled video worker can keep Shared alive after this engine stops. Wait for any in-flight
            // packet publication under videoLock, then release the replay independently of that worker.
            std::lock_guard guard(shared_->videoLock);
            shared_->ring.Clear();
        }
        {
            std::lock_guard guard(sourcesLock_);
            sources_.clear();
        }
        endpointSources_.clear();
        canceller_.reset(); // after the sources that feed it
        // A capture call returns with the next frame; with a frozen screen that may take a while.
        for (int i = 0; i < 150 && shared_->runningVideoThreads > 0; i++) Sleep(20);
        if (videoThread_.joinable())
        {
            if (shared_->runningVideoThreads == 0) videoThread_.join();
            else videoThread_.detach();
        }
    }

    void Engine::SetAudioProcesses(DWORD desktopExclude, const std::vector<DWORD>& desktopInclude,
        const std::vector<DWORD>& chat, const std::vector<DWORD>& music, const std::vector<DWORD>& desktopSubtract)
    {
        if (endpointMode_) return;
        std::set<SourceKey> wanted;
        bool subtracting = false;
        if (PerAppCaptureAvailable())
        {
            auto subtract = [&](DWORD pid) { return std::find(desktopSubtract.begin(), desktopSubtract.end(), pid) != desktopSubtract.end(); };
            for (DWORD pid : chat) subtracting |= chatTrack_ >= 0 && subtract(pid);
            for (DWORD pid : music) subtracting |= musicTrack_ >= 0 && subtract(pid);
            subtracting &= desktopExclude != 0;
            if (desktopExclude != 0) wanted.insert({ SourceKind::ProcessExclude, desktopExclude, 0, subtracting });
            for (DWORD pid : desktopInclude) wanted.insert({ SourceKind::ProcessInclude, pid, 0, false });
            if (chatTrack_ >= 0) for (DWORD pid : chat) wanted.insert({ SourceKind::ProcessInclude, pid, chatTrack_, subtracting && subtract(pid) });
            if (musicTrack_ >= 0) for (DWORD pid : music) wanted.insert({ SourceKind::ProcessInclude, pid, musicTrack_, subtracting && subtract(pid) });
        }
        else
            wanted.insert({ SourceKind::ProcessExclude, GetCurrentProcessId(), 0, false }); // falls back to all system audio

        std::lock_guard guard(sourcesLock_);
        size_t stopped = 0;
        for (auto it = sources_.begin(); it != sources_.end();)
        {
            if (wanted.contains(it->first)) { ++it; continue; }
            SourceKey key = it->first;
            it = sources_.erase(it); // stops it, so it no longer feeds the subtraction
            if (key.subtract && key.kind == SourceKind::ProcessInclude) canceller_->RemoveReference(key.pid);
            stopped++;
        }
        // Old streams stop before new ones start: a moment of silence rather than the same sound twice.
        size_t started = 0;
        for (const auto& key : wanted)
            if (!sources_.contains(key))
            {
                auto& mixer = *tracks_[static_cast<size_t>(key.track)]->mixer;
                std::unique_ptr<AudioSink> sink;
                int rate = SampleRate;
                if (!key.subtract) sink = std::make_unique<MixerSink>(mixer, SampleRate);
                else
                {
                    // Everything goes to Desktop only through the subtraction; an app taken out of it goes to its own
                    // track as well. Both at the output's own rate, where the app's sound is the same in each.
                    rate = nativeRate_;
                    sink = key.kind == SourceKind::ProcessExclude
                        ? std::make_unique<TeeSink>(nullptr, &canceller_->Everything())
                        : std::make_unique<TeeSink>(std::make_unique<MixerSink>(mixer, nativeRate_), &canceller_->Reference(key.pid));
                }
                sources_.emplace(key, std::make_unique<AudioSource>(key.kind, key.pid, L"", rate, std::move(sink)));
                started++;
            }
        if (stopped > 0 || started > 0)
            Log(LogCategory::Audio, "App audio routing changed");
    }

    void Engine::AudioLoop()
    {
        std::vector<float> samples, playbackMix;
        const int64_t latency = SampleRate / 5; // wait 200 ms for late packets before encoding a block
        while (!shared_->stop)
        {
            Sleep(20);
            if (canceller_) canceller_->Process();
            int64_t upTo = (NowUs() - shared_->t0) * SampleRate / 1000000 - latency;
            playbackMix.clear();
            for (size_t i = 0; i < tracks_.size(); i++)
            {
                tracks_[i]->mixer->Take(upTo, samples);
                if (static_cast<int>(i) == voiceTrack_ && !samples.empty() && voiceTap_.IsOpen())
                    voiceTap_.Push(samples.data(), samples.size() / Channels);
                if (hybridAudio_ && !samples.empty())
                {
                    if (playbackMix.size() < samples.size())
                        playbackMix.resize(samples.size(), 0.f);
                    for (size_t j = 0; j < samples.size(); ++j)
                        playbackMix[j] += samples[j];
                }
                // Existing source streams are shifted by one only when the
                // virtual composite is present. Diagnostic track IDs are unchanged.
                int stream = static_cast<int>(i) + 1 + (hybridAudio_ ? 1 : 0);
                tracks_[i]->encoder.Encode(samples, [&](AVPacket* p) {
                    if (endpointMode_ && shared_->videoOptions.diagnostics)
                        tracks_[i]->encodedPackets.fetch_add(1, std::memory_order_relaxed);
                    shared_->PushAudio(p, stream, p->pts * 1000000 / SampleRate);
                });
            }
            if (hybridAudio_ && !playbackMix.empty())
            {
                for (auto& sample : playbackMix) sample = SoftLimitPlaybackSample(sample);
                playbackMixEncoder_.Encode(playbackMix, [&](AVPacket* p) {
                    shared_->PushAudio(p, 1, p->pts * 1000000 / SampleRate);
                });
            }
        }
    }

    void Engine::GetReplayPosition(QcReplayPosition& position, int64_t* sourceStartUs)
    {
        // Match the position to the active encoder, including a handoff whose
        // new encoder has opened but has yet to emit its first packet.
        std::unique_lock guard(shared_->videoLock, std::defer_lock);
        if (sourceStartUs) guard.lock();
        position = {};
        position.session = shared_->replaySession;
        position.eventUs = NowUs() - shared_->t0;
        shared_->ring.Position(position, sourceStartUs);
        if (sourceStartUs && position.source != shared_->nextSource) *sourceStartUs = -1;
    }

    bool Engine::TestStoppedReplayOwnership()
    {
        QcConfig config{};
        config.bufferSeconds = 60;
        auto engine = std::make_unique<Engine>(config, false, nullptr, 0, QcVideoOptions{}, nullptr, nullptr);
        auto workerState = engine->shared_;
        auto* packet = av_packet_alloc();
        if (!packet || av_new_packet(packet, 1) < 0)
        {
            av_packet_free(&packet);
            return false;
        }
        auto* observer = av_buffer_ref(packet->buf);
        workerState->ring.Push(packet, 0, 0, true, 1);
        QcReplayMemoryStats memory{};
        const bool before = workerState->ring.TryMemoryStats(memory) && memory.videoPayloadBytes == 1 &&
            observer && av_buffer_get_ref_count(observer) == 2;
        engine.reset();
        const bool released = before && workerState->ring.TryMemoryStats(memory) &&
            memory.videoPackets == 0 && memory.referencedBufferBytes == 0 && av_buffer_get_ref_count(observer) == 1;
        av_buffer_unref(&observer);
        return released;
    }

    bool Engine::TestDiscordReplayLayout(const std::wstring& inputPath, const std::wstring& outputPath)
    {
        AVFormatContext* input = nullptr;
        if (avformat_open_input(&input, Narrow(inputPath).c_str(), nullptr, nullptr) < 0) return false;
        const auto demuxer = std::unique_ptr<AVFormatContext, void(*)(AVFormatContext*)>(
            input, [](AVFormatContext* p) { avformat_close_input(&p); });
        const int videoIndex = av_find_best_stream(input, AVMEDIA_TYPE_VIDEO, -1, -1, nullptr, 0);
        if (videoIndex < 0) return false;
        const auto* stream = input->streams[videoIndex];
        if (stream->codecpar->width != 320 || stream->codecpar->height != 180) return false;
        QcConfig config{};
        config.fps = 10;
        config.bufferSeconds = 2;
        Engine engine(config, false, nullptr, 0, QcVideoOptions{}, nullptr, nullptr);
        auto& state = *engine.shared_;
        state.companionMode = true;
        state.t0 = NowUs() - 2'000'000;
        state.video = std::make_shared<StreamInfo>();
        state.video->params = avcodec_parameters_alloc();
        if (!state.video->params || avcodec_parameters_copy(state.video->params, stream->codecpar) < 0) return false;
        state.video->timeBase = stream->time_base;

        const auto makeLayout = [](const DiscordLayoutType type, int nativeWidth, int nativeHeight) {
            auto layout = std::make_shared<DiscordFrameLayout>();
            layout->status.width = 320;
            layout->status.height = 180;
            layout->type = type;
            layout->crop = {0, 0, 320, 180};
            const bool available = type != DiscordLayoutType::Placeholder;
            layout->slots[0] = {1, nativeWidth, nativeHeight, true, available, available};
            if (available) {
                auto& slot = layout->slots[0];
                slot.tile = {0, 0, 320, 180};
                slot.fitted = FitDiscordSource(slot.tile, nativeWidth, nativeHeight);
                layout->crop = slot.fitted;
            }
            return layout;
        };
        const auto initial = makeLayout(DiscordLayoutType::Main, 1920, 1080);
        const auto hidden = makeLayout(DiscordLayoutType::Placeholder, 0, 0);
        const auto restored = makeLayout(DiscordLayoutType::Main, 2560, 1080);
        const auto packet = std::unique_ptr<AVPacket, void(*)(AVPacket*)>(
            av_packet_alloc(), [](AVPacket* p) { av_packet_free(&p); });
        if (!packet) return false;
        while (av_read_frame(input, packet.get()) >= 0) {
            if (packet->stream_index == videoIndex) {
                const auto timeUs = av_rescale_q(packet->pts, stream->time_base, AVRational{1, 1'000'000});
                const auto key = (packet->flags & AV_PKT_FLAG_KEY) != 0;
                auto* owned = MoveEncodedPacket(packet.get());
                if (!owned) return false;
                state.ring.Push(owned, 0, timeUs, key, 1, timeUs < 600'000 ? initial : timeUs < 800'000 ? hidden : restored);
            }
            av_packet_unref(packet.get());
        }
        std::string error;
        // Exercise the same mux with synthetic PCM throughout the video
        // transitions, without opening audio endpoints or capture devices.
        std::vector<float> samples;
        int audioStream = 1;
        const auto pushAudio = [&](AVPacket* p) {
            state.PushAudio(p, audioStream, p->pts * 1'000'000 / SampleRate);
        };
        engine.hybridAudio_ = true;
        if (!engine.playbackMixEncoder_.Open(128, error)) return false;
        for (const char* name : { "Game", "Chat", "Mic" }) {
            auto track = std::make_unique<Track>();
            track->title = name;
            track->mixer = std::make_unique<TrackMixer>(state.t0);
            track->mixer->Take(2 * SampleRate, samples);
            if (!track->encoder.Open(128, error)) return false;
            if (audioStream == 1) engine.playbackMixEncoder_.Encode(samples, pushAudio);
            ++audioStream;
            track->encoder.Encode(samples, pushAudio);
            engine.tracks_.push_back(std::move(track));
        }
        return engine.Save(outputPath, 1, L"Discord Layout Fixture", error, nullptr, nullptr, 0, 1'000'000,
            nullptr, 450'000);
    }

    bool Engine::TestAuthorizedVideoInvalidation(int backend, bool stall)
    {
        Shared state(30'000'000);
        state.displayIdentity = L"fixture";
        state.videoOptions.backend = backend;
        state.lastFrameUs = 1;
        const auto packet = []() -> AVPacket* {
            auto* p = av_packet_alloc();
            if (p && av_new_packet(p, 1) < 0) av_packet_free(&p);
            if (p) p->data[0] = 0;
            return p;
        };
        // Identical payloads model duplicated static frames. Marker freshness may
        // expire long before the packet watchdog decides the source is stalled.
        for (int64_t now : { 1'000'000LL, 8'000'000LL, 15'000'000LL })
        {
            state.CheckAuthorizedVideoStall(now);
            if (state.VideoLost()) return false;
            auto* p = packet();
            if (!p) return false;
            state.PushVideoLocked(p, now, true, 1, now);
        }
        QcReplayPosition position{};
        position.eventUs = 15'000'000;
        state.ring.Position(position);
        if (!state.hasVideoOutput || position.sequence != 3) return false;
        auto* audio = packet();
        if (!audio) return false;
        state.PushAudio(audio, 1, 15'000'000);
        if (stall)
        {
            state.CheckAuthorizedVideoStall(24'999'999);
            if (state.VideoLost()) return false;
            state.CheckAuthorizedVideoStall(25'000'000);
        }
        else state.InvalidateVideo(state.RequiresVisibleGame() ? VideoLoss::WindowOccluded : VideoLoss::Interrupted);
        audio = packet();
        if (!audio) return false;
        state.PushAudio(audio, 1, 25'000'000);
        int64_t bytes = -1;
        double seconds = -1;
        state.ring.Stats(bytes, seconds);
        position = {};
        position.eventUs = 25'000'000;
        state.ring.Position(position);
        return state.VideoLost() && bytes == 0 && position.sequence == 0;
    }

    static std::string DiscordTimeline(const std::vector<PacketRing::Entry>& entries, int64_t originPts,
        AVRational timeBase)
    {
        std::ostringstream json;
        json.imbue(std::locale::classic());
        json.precision(std::numeric_limits<double>::max_digits10);
        const DiscordFrameLayout* previous = nullptr;
        for (const auto& entry : entries)
        {
            const auto* layout = entry.discordLayout.get();
            if (!layout || !entry.packet || layout == previous) continue;
            const auto& status = layout->status;
            if (!previous)
                json << "{\"version\":1,\"canvas\":[" << status.width << ',' << status.height <<
                    "],\"timeBase\":[" << timeBase.num << ',' << timeBase.den << "],\"events\":[";
            else
                json << ',';
            previous = layout;

            // PTS uses the same offset as the muxer. Repeated composition is
            // implicit through the next transition, even at a retained-ring boundary.
            constexpr const char* names[] = { "placeholder", "main", "popouts", "mixed", "transition" };
            json << "{\"pts\":" << entry.packet->pts - originPts <<
                ",\"revision\":" << status.sourceRevision <<
                ",\"type\":\"" << names[static_cast<int>(layout->type)] << "\",\"crop\":";
            const auto rect = [&](double x, double y, double w, double h) {
                json << '[' << x / status.width << ',' << y / status.height << ',' <<
                    w / status.width << ',' << h / status.height << ']';
            };
            rect(layout->crop.x, layout->crop.y, layout->crop.width, layout->crop.height);
            json << ",\"slots\":[";
            bool first = true;
            for (const auto& slot : layout->slots)
            {
                if (!slot.id) continue;
                if (!first) json << ',';
                first = false;
                json << "{\"id\":" << slot.id << ",\"role\":\"" << (slot.main ? "main" : "popout") <<
                    "\",\"native\":[" << slot.width << ',' << slot.height << "],\"available\":" <<
                    (slot.available ? "true" : "false") << ",\"displayed\":" << (slot.displayed ? "true" : "false");
                if (slot.displayed)
                {
                    const auto& tile = slot.tile;
                    const auto& fit = slot.fitted;
                    json << ",\"tile\":";
                    rect(tile.left, tile.top, tile.right - tile.left, tile.bottom - tile.top);
                    json << ",\"fitted\":";
                    rect(fit.x, fit.y, fit.width, fit.height);
                    // Top, bottom, left, right. Zero-area bars are omitted.
                    json << ",\"blackBars\":[";
                    bool firstBar = true;
                    const auto bar = [&](double x, double y, double w, double h) {
                        if (w <= 0 || h <= 0) return;
                        if (!firstBar) json << ',';
                        firstBar = false;
                        rect(x, y, w, h);
                    };
                    const double right = static_cast<double>(fit.x) + fit.width;
                    const double bottom = static_cast<double>(fit.y) + fit.height;
                    bar(tile.left, tile.top, tile.right - tile.left, fit.y - tile.top);
                    bar(tile.left, bottom, tile.right - tile.left, tile.bottom - bottom);
                    bar(tile.left, fit.y, fit.x - tile.left, fit.height);
                    bar(right, fit.y, tile.right - right, fit.height);
                    json << ']';
                }
                json << '}';
            }
            json << "]}";
        }
        if (previous) json << "]}";
        return json.str();
    }

    bool Engine::Save(const std::wstring& path, int seconds, const std::wstring& title, std::string& error,
        QcReplaySpan* span, QcReplayAnchor* anchors, int count, int64_t requestUs, QcReplayVideo* savedVideo,
        int64_t requestedFromUs, bool* shortenedAtSessionStart, int64_t requiredSource, bool roundStartForward,
        const wchar_t* packetProof)
    {
        if (VideoSourceLost())
        {
            error = "The recording source changed before the replay could be saved.";
            return false;
        }
        // The clip ends now, when it was asked for. Audio is encoded ~200 ms behind, so wait for every
        // track to get past this moment (they always do unless something is badly stuck).
        int64_t endUs = NowUs() - shared_->t0;
        const bool bounded = requestUs >= 0;
        if (bounded) endUs = std::min(endUs, requestUs);
        if (requestedFromUs >= 0 &&
            (requestUs < 0 || requestedFromUs >= endUs || endUs - requestedFromUs > 3'600'000'000LL))
        {
            error = "Invalid source segment time bounds.";
            return false;
        }
        int64_t endSample = endUs * SampleRate / 1000000;
        for (int i = 0; i < 50; i++)
        {
            bool ready = std::all_of(tracks_.begin(), tracks_.end(), [&](const auto& t) { return t->mixer->Position() >= endSample + 2048; });
            if (ready) break;
            Sleep(20);
        }
        int64_t startUs = 0;
        std::vector<PacketRing::Entry> entries;
        // Revalidate after the audio wait, before taking videoLock.
        if (VideoSourceLost())
        {
            error = "The recording source changed before the replay could be saved.";
            return false;
        }
        ReplayUnionAudioHistory history;
        std::shared_ptr<StreamInfo> video;
        {
            // A size change clears the ring under the same lock. Snapshot matching stream parameters and packets.
            std::scoped_lock guard(shared_->infoLock, shared_->videoLock);
            video = shared_->video;
            if (video && !shared_->VideoLost() && (!requiredSource || requiredSource == shared_->nextSource))
                entries = shared_->ring.Snapshot(
                    requestedFromUs >= 0 ? requestedFromUs : endUs - static_cast<int64_t>(seconds) * 1000000,
                    endUs, startUs, span, anchors, count,
                    // Segment ranges deliberately include the preceding IDR for
                    // correct decode/seek of the exact logical slice. Ordinary
                    // bounded Replay requests still begin at the next keyframe.
                    bounded && (requestedFromUs < 0 || roundStartForward) ? 1'000'000 / shared_->fps : 0,
                    shortenedAtSessionStart, requiredSource, packetProof && requiredSource > 0 ? &history.entries : nullptr);
        }
        if (entries.empty())
        {
            error = bounded ? "No decodable video is retained for this replay request." : "Nothing has been recorded yet.";
            return false;
        }
        std::stable_sort(entries.begin(), entries.end(), [](const auto& a, const auto& b) { return a.timeUs < b.timeUs; });

        auto freeEntries = [&] { for (auto& e : entries) av_packet_free(&e.packet); };
        std::string utf8 = Narrow(path);
        // Personal's original source segments use Matroska, preserving the same
        // compressed H.264/HEVC/AV1 packets and independently named AAC stems.
        // The muxer comes from the requested file extension; MKV does not
        // retroactively make a RAM-only replay crash-resilient.
        const bool matroska = path.size() >= 4 &&
            _wcsicmp(path.c_str() + path.size() - 4, L".mkv") == 0;
        const auto videoOffset = av_rescale_q(startUs, AVRational{ 1, 1'000'000 }, video->timeBase);
        const auto discordTimeline = matroska && shared_->companionMode
            ? DiscordTimeline(entries, videoOffset, video->timeBase) : std::string{};
        AVFormatContext* out = nullptr;
        int ret = avformat_alloc_output_context2(&out, nullptr,
            matroska ? "matroska" : "mp4", utf8.c_str());
        if (ret < 0) { error = "Couldn't create the clip: " + AvError(ret); freeEntries(); return false; }

        auto failStream = [&] {
            error = "Couldn't create the clip: out of memory";
            avformat_free_context(out);
            freeEntries();
            return false;
        };
        AVStream* vs = avformat_new_stream(out, nullptr);
        if (!vs) return failStream();
        ret = avcodec_parameters_copy(vs->codecpar, video->params);
        if (ret < 0) { error = "Couldn't create the clip: " + AvError(ret); avformat_free_context(out); freeEntries(); return false; }
        vs->codecpar->codec_tag = 0;
        vs->time_base = video->timeBase;
        vs->avg_frame_rate = AVRational{ shared_->fps, 1 };
        std::vector<AVRational> sourceBase{ video->timeBase };
        if (hybridAudio_)
        {
            AVStream* mix = avformat_new_stream(out, nullptr);
            if (!mix) return failStream();
            ret = avcodec_parameters_from_context(mix->codecpar, playbackMixEncoder_.Context());
            if (ret < 0) { error = "Couldn't create the clip: " + AvError(ret); avformat_free_context(out); freeEntries(); return false; }
            mix->codecpar->codec_tag = 0;
            mix->time_base = AVRational{ 1, SampleRate };
            mix->disposition = AV_DISPOSITION_DEFAULT;
            av_dict_set(&mix->metadata, "title", "QuickClip Full Mix", 0);
            av_dict_set(&mix->metadata, "handler_name", "QuickClip Full Mix", 0);
            sourceBase.push_back(AVRational{ 1, SampleRate });
        }
        for (const auto& track : tracks_)
        {
            AVStream* as = avformat_new_stream(out, nullptr);
            if (!as) return failStream();
            ret = avcodec_parameters_from_context(as->codecpar, track->encoder.Context());
            if (ret < 0) { error = "Couldn't create the clip: " + AvError(ret); avformat_free_context(out); freeEntries(); return false; }
            as->codecpar->codec_tag = 0;
            as->time_base = AVRational{ 1, SampleRate };
            if (hybridAudio_) as->disposition = 0;
            av_dict_set(&as->metadata, "title", track->title.c_str(), 0);
            av_dict_set(&as->metadata, "handler_name", track->title.c_str(), 0);
            sourceBase.push_back(AVRational{ 1, SampleRate });
        }
        if (!title.empty()) av_dict_set(&out->metadata, "title", Narrow(title).c_str(), 0);
        av_dict_set(&out->metadata, "comment", "Recorded with QuickClip", 0);
        if (!discordTimeline.empty())
            av_dict_set(&out->metadata, "QUICKCLIP_DISCORD_LAYOUT", discordTimeline.c_str(), 0);
        // QPC identifies the first retained keyframe. Map it to UTC using the recording session's clock anchor.
        std::time_t capturedAt = static_cast<std::time_t>((shared_->startedUtcUs + startUs) / 1000000);
        std::tm utc{};
        char timestamp[32];
        if (gmtime_s(&utc, &capturedAt) == 0 && std::strftime(timestamp, sizeof timestamp, "%Y-%m-%dT%H:%M:%SZ", &utc) > 0)
            av_dict_set(&out->metadata, "creation_time", timestamp, 0);

        ret = avio_open(&out->pb, utf8.c_str(), AVIO_FLAG_WRITE);
        AVDictionary* options = nullptr;
        if (!matroska) av_dict_set(&options, "movflags", "+faststart", 0);
        if (ret >= 0) ret = avformat_write_header(out, &options);
        av_dict_free(&options);

        if (ret >= 0 && packetProof && matroska && requiredSource > 0)
            WriteReplayUnionProof(packetProof, shared_->replaySession, requiredSource, startUs, entries, sourceBase, history);

        for (auto& e : entries)
        {
            AVPacket* p = e.packet;
            if (ret >= 0)
            {
                AVRational src = sourceBase[e.stream];
                // A sparse source must not extend the explicit replay's last picture by the preceding frame gap.
                if (bounded && span && e.stream == 0 && e.timeUs == span->lastUs && p->duration <= 0)
                    p->duration = av_rescale_q(1, AVRational{ 1, shared_->fps }, src);
                int64_t offset = av_rescale_q(startUs, AVRational{ 1, 1000000 }, src);
                p->stream_index = e.stream;
                if (p->pts != AV_NOPTS_VALUE) p->pts -= offset;
                if (p->dts != AV_NOPTS_VALUE) p->dts -= offset;
                av_packet_rescale_ts(p, src, out->streams[e.stream]->time_base);
                ret = av_interleaved_write_frame(out, p);
            }
            av_packet_free(&e.packet);
        }
        if (ret >= 0) ret = av_write_trailer(out);
        int closeResult = avio_closep(&out->pb);
        if (ret >= 0) ret = closeResult;
        avformat_free_context(out);
        if (ret < 0)
        {
            error = "Writing the clip failed: " + AvError(ret);
            DeleteFileW(path.c_str());
            return false;
        }
        if (span)
        {
            // The muxer decides final duration; probe the saved container
            // rather than hard-coding MOV, which cannot read Matroska.
            AVFormatContext* saved = nullptr;
            if (avformat_open_input(&saved, utf8.c_str(), nullptr, nullptr) >= 0)
            {
                for (unsigned i = 0; i < saved->nb_streams; ++i)
                {
                    auto* stream = saved->streams[i];
                    if (stream->codecpar->codec_type != AVMEDIA_TYPE_VIDEO) continue;
                    if (stream->duration > 0 && stream->duration != AV_NOPTS_VALUE)
                        span->durationUs = av_rescale_q(stream->duration, stream->time_base, AVRational{ 1, 1'000'000 });
                    else if (saved->duration > 0 && saved->duration != AV_NOPTS_VALUE)
                        // Matroska may provide only container duration. AVFormatContext.duration is already in microseconds.
                        span->durationUs = saved->duration;
                    if (savedVideo)
                        *savedVideo = { stream->codecpar->width, stream->codecpar->height,
                            stream->avg_frame_rate.num, stream->avg_frame_rate.den };
                    break;
                }
                avformat_close_input(&saved);
            }
        }
        if (VideoSourceLost())
        {
            error = "The recording source changed before the replay could be saved.";
            DeleteFileW(path.c_str());
            return false;
        }
        return true;
    }

    std::string Engine::VideoDiagnostics()
    {
        Shared::VideoDescription video;
        std::string sample;
        {
            std::lock_guard guard(shared_->statsLock);
            video = shared_->videoDescription;
            sample = shared_->videoSample;
        }
        std::string text;
        if (video.outputWidth > 0)
        {
            int preset = shared_->videoOptions.nvencPreset;
            char description[512];
            snprintf(description, sizeof description, "%s%s | %s %dx%d | output %dx%d | %s%s | %d fps target | %d kbps target | %s",
                video.duplication ? "Desktop Duplication" : "Windows Graphics Capture", video.window ? " (window)" : "",
                video.window ? (video.hasClient ? "window client" : "window request") : "source",
                video.sourceWidth, video.sourceHeight, video.outputWidth, video.outputHeight, shared_->encoder.c_str(),
                shared_->encoder.ends_with("_nvenc") ? (preset == 2 ? " p2/HQ" : preset == 1 ? " p3/HQ" : " p4/HQ") : "",
                shared_->fps, video.kbps, VideoPipe::NeedsSystemFrames(*shared_) ? "CPU readback + NV12 conversion" : "D3D11 hardware frames");
            text = description;
            if (!sample.empty()) text += "\n" + sample;
        }
        if (endpointMode_ && shared_->videoOptions.diagnostics)
        {
            text += "\nAudio capture peaks are per device stream. Mixer and encoder totals are per recording.";
            for (size_t i = 0; i < endpointSources_.size(); ++i)
            {
                const auto signal = endpointSources_[i]->SignalStatus();
                const auto& track = *tracks_[i];
                const auto& mixer = *track.mixer;
                text += "\nAudio lane " + std::to_string(i + 1) +
                    ": capture peak " + std::to_string(signal.maxPeak) +
                    ", mixer peak " + std::to_string(mixer.MaxPeak()) +
                    ", late frames " + std::to_string(mixer.LateFrames()) +
                    ", overlap frames " + std::to_string(mixer.OverlapFrames()) +
                    ", ahead frames " + std::to_string(mixer.AheadFrames()) +
                    ", nonzero blocks " + std::to_string(mixer.NonzeroBlocks()) +
                    ", AAC packets " + std::to_string(track.encodedPackets.load(std::memory_order_relaxed));
            }
        }
        return text;
    }

    int Engine::GetEndpointStatus(QcEndpointStatus* statuses, int capacity) const
    {
        if (!endpointMode_) return 0;
        int count = std::min(capacity, static_cast<int>(endpointSources_.size()));
        for (int i = 0; i < count; ++i) statuses[i] = endpointSources_[i]->Status();
        return count;
    }

    int Engine::GetAudioSignals(QcAudioSignal* signals, int capacity) const
    {
        int count = std::min(capacity, static_cast<int>(endpointSources_.size()));
        for (int i = 0; i < count; ++i)
        {
            signals[i] = endpointSources_[i]->SignalStatus();
            signals[i].nonzeroMixerBlocks = tracks_[signals[i].trackIndex]->mixer->NonzeroBlocks();
        }
        return count;
    }

    bool Engine::TryReplayMemoryStats(QcReplayMemoryStats& stats)
    {
        return shared_->ring.TryMemoryStats(stats);
    }

    void Engine::GetStats(QcStats& stats)
    {
        stats.running = 1;
        stats.width = shared_->width;
        stats.height = shared_->height;
        {
            std::lock_guard guard(shared_->statsLock);
            int64_t cutoff = NowUs() - 1000000;
            while (!shared_->frameTimes.empty() && shared_->frameTimes.front() < cutoff) shared_->frameTimes.pop_front();
            stats.fps = static_cast<double>(shared_->frameTimes.size());
        }
        shared_->ring.Stats(stats.bufferBytes, stats.bufferSeconds);
        stats.droppedFrames = shared_->dropped;
    }
}
