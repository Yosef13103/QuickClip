// C API used by the QuickClip app (see QuickClip/Recording/CaptureEngine.cs).
#include "Engine.h"
#include "GroupCapture.h"
#include "DiscordPlaceholder.h"
#include <objbase.h>
#include <algorithm>
#include <cmath>
#include <future>

#include <shared_mutex>

namespace
{
    typedef void(__stdcall* LogCallback)(qc::LogCategory, qc::LogSeverity, const char*, int);
    std::atomic<LogCallback> g_log{ nullptr };

    std::shared_mutex g_engineLock;   // Save holds it shared; start/stop exclusively
    std::unique_ptr<qc::Engine> g_engine;
    std::mutex g_micTestLock;
    std::unique_ptr<qc::AudioSource> g_micTest;
    int64_t g_micTestToken = 0;
    constexpr int MicSampleMilliseconds = 5000;
    constexpr int MicSampleCount = qc::SampleRate * qc::Channels * MicSampleMilliseconds / 1000;
    // Allocated only by an explicit sample request. One worker writes; the consumer
    // copies only after TestFinished publishes completion. No audio is written to disk.
    struct MicSample
    {
        std::vector<int16_t> pcm = std::vector<int16_t>(MicSampleCount);
        size_t used = 0;
        std::mutex lock;
        bool discarded = false;
        void Discard()
        {
            std::lock_guard guard(lock);
            discarded = true;
            std::fill(pcm.begin(), pcm.end(), 0);
            used = 0;
        }
    };
    std::shared_ptr<MicSample> g_micSample;

    class MicSampleSink final : public qc::AudioSink
    {
    public:
        explicit MicSampleSink(std::shared_ptr<MicSample> sample) : sample_(std::move(sample)) {}
        void Push(const float* data, uint32_t frames, int64_t, bool) override
        {
            auto& sample = *sample_;
            std::lock_guard guard(sample.lock);
            if (sample.discarded) return;
            size_t count = std::min(static_cast<size_t>(frames) * qc::Channels, sample.pcm.size() - sample.used);
            for (size_t i = 0; i < count; ++i)
            {
                float value = data && std::isfinite(data[i]) ? std::clamp(data[i], -1.f, 1.f) : 0.f;
                sample.pcm[sample.used + i] = static_cast<int16_t>(std::lround(value * (value < 0 ? 32768.f : 32767.f)));
            }
            sample.used += count;
        }
    private:
        std::shared_ptr<MicSample> sample_;
    };

    // Called with the engine lock held. Release the test lock before joining its worker.
    void DrainMicrophoneTest()
    {
        std::unique_ptr<qc::AudioSource> test;
        {
            std::lock_guard guard(g_micTestLock);
            test = std::move(g_micTest);
            if (g_micSample) g_micSample->Discard();
            g_micSample.reset();
        }
    }

    void CopyError(const std::string& message, wchar_t* error, int length)
    {
        if (!error || length <= 0) return;
        wcsncpy_s(error, static_cast<size_t>(length), qc::Widen(message).c_str(), _TRUNCATE);
    }

    int StartEngine(const QcConfig& config, bool endpointMode, const QcEndpointTrack* endpoints, int count, wchar_t* error, int length,
        QcVideoOptions video = {}, const wchar_t* displayIdentity = nullptr, const QcGameWindow* game = nullptr,
        const QcGameWindow* companion = nullptr, int companionCount = 0, HWND companionMain = nullptr,
        const QcDiscordConfig* discord = nullptr)
    {
        std::unique_lock guard(g_engineLock);
        DrainMicrophoneTest();
        g_engine.reset();
        try
        {
            auto engine = std::make_unique<qc::Engine>(config, endpointMode, endpoints, count, video, displayIdentity, game, companion, companionCount, companionMain, discord);
            std::string message;
            bool windowUnavailable = false;
            if (engine->Start(message, windowUnavailable))
            {
                g_engine = std::move(engine);
                return 1;
            }
            CopyError(message, error, length);
            if (windowUnavailable) return -1;
        }
        catch (const std::exception& ex)
        {
            CopyError(ex.what(), error, length);
        }
        return 0;
    }
}

namespace qc
{
    void Log(LogCategory category, const char* message, LogSeverity severity, int code)
    {
        if (auto callback = g_log.load(std::memory_order_relaxed)) callback(category, severity, message, code);
    }

    std::string AvError(int err)
    {
        char buffer[AV_ERROR_MAX_STRING_SIZE] = {};
        av_strerror(err, buffer, sizeof buffer);
        return buffer;
    }

    std::string Narrow(const std::wstring& s)
    {
        if (s.empty()) return {};
        int n = WideCharToMultiByte(CP_UTF8, 0, s.data(), static_cast<int>(s.size()), nullptr, 0, nullptr, nullptr);
        std::string out(static_cast<size_t>(n), '\0');
        WideCharToMultiByte(CP_UTF8, 0, s.data(), static_cast<int>(s.size()), out.data(), n, nullptr, nullptr);
        return out;
    }

    std::wstring Widen(const std::string& s)
    {
        if (s.empty()) return {};
        int n = MultiByteToWideChar(CP_UTF8, 0, s.data(), static_cast<int>(s.size()), nullptr, 0);
        std::wstring out(static_cast<size_t>(n), L'\0');
        MultiByteToWideChar(CP_UTF8, 0, s.data(), static_cast<int>(s.size()), out.data(), n);
        return out;
    }
}

extern "C"
{
    __declspec(dllexport) void qc_set_diagnostic_log(LogCallback callback)
    {
        // FFmpeg text can include paths and may be generated on individual frames. Native operations
        // report failures through their existing result/status APIs and curated events instead.
        static std::once_flag quietFfmpeg;
        std::call_once(quietFfmpeg, [] { av_log_set_level(AV_LOG_QUIET); });
        g_log.store(callback, std::memory_order_relaxed);
    }

    __declspec(dllexport) int qc_enum_outputs(QcOutput* outputs, int max)
    {
        return qc::EnumOutputs(outputs, max);
    }

    __declspec(dllexport) int qc_enum_microphones(QcAudioDevice* devices, int max)
    {
        return qc::EnumMicrophones(devices, max);
    }

    __declspec(dllexport) void qc_enum_audio_endpoints(QcEndpointCallback callback)
    {
        if (callback) qc::EnumAudioEndpoints(callback);
    }

    __declspec(dllexport) int qc_get_endpoint_status(QcEndpointStatus* statuses, int capacity)
    {
        if (!statuses || capacity <= 0) return 0;
        std::shared_lock guard(g_engineLock);
        return g_engine ? g_engine->GetEndpointStatus(statuses, capacity) : 0;
    }

    __declspec(dllexport) int qc_read_audio_signals(QcAudioSignal* signals, int capacity, int size)
    {
        if (!signals || capacity <= 0 || size != sizeof(QcAudioSignal)) return 0;
        std::shared_lock guard(g_engineLock, std::try_to_lock);
        return guard.owns_lock() && g_engine ? g_engine->GetAudioSignals(signals, capacity) : 0;
    }

    // Voice clipping: a mono copy of the selected microphone stem this recording already captures. It opens no device;
    // with no recording, or no microphone in it, there is nothing to open. A new recording starts closed, so a reader's
    // token stops working when the recording stops or restarts.
    __declspec(dllexport) int qc_voice_tap_available()
    {
        std::shared_lock guard(g_engineLock);
        return g_engine && g_engine->VoiceTrack() >= 0 ? 1 : 0;
    }

    __declspec(dllexport) int64_t qc_voice_tap_open()
    {
        static std::atomic<int64_t> lastToken{ 0 };
        std::shared_lock guard(g_engineLock);
        if (!g_engine || g_engine->VoiceTrack() < 0) return 0;
        int64_t token = ++lastToken;
        g_engine->Voice().Open(token);
        return token;
    }

    __declspec(dllexport) void qc_voice_tap_close(int64_t token)
    {
        std::shared_lock guard(g_engineLock);
        if (g_engine) g_engine->Voice().Close(token);
    }

    /// Mono 48 kHz samples moved out, 0 when none are ready (or busy), -1 when the tap is closed or this token is stale.
    __declspec(dllexport) int qc_voice_tap_read(int64_t token, float* samples, int capacity, int64_t* dropped)
    {
        if (dropped) *dropped = 0;
        if (!samples || capacity <= 0 || !dropped) return -1;
        std::shared_lock guard(g_engineLock, std::try_to_lock);
        if (!guard.owns_lock()) return 0;
        if (!g_engine) return -1;
        return g_engine->Voice().Read(token, samples, capacity, *dropped);
    }

    static HRESULT StartMicTest(const wchar_t* id, int milliseconds, int64_t* token, bool recordSample)
    {
        if (!id || wcsnlen_s(id, 512) >= 512 || milliseconds <= 0 || milliseconds > 10000 || !token)
            return E_INVALIDARG;
        std::shared_lock engineGuard(g_engineLock, std::try_to_lock);
        if (!engineGuard.owns_lock() || g_engine) return HRESULT_FROM_WIN32(ERROR_BUSY);
        std::lock_guard guard(g_micTestLock);
        if (g_micTest && !g_micTest->TestFinished()) return HRESULT_FROM_WIN32(ERROR_BUSY);
        try
        {
            auto sample = recordSample ? std::make_shared<MicSample>() : nullptr;
            std::unique_ptr<qc::AudioSink> sink;
            if (sample) sink = std::make_unique<MicSampleSink>(sample);
            g_micTest = std::make_unique<qc::AudioSource>(qc::SourceKind::Microphone, 0, id, qc::SampleRate, std::move(sink),
                -1, false, static_cast<DWORD>(milliseconds));
            g_micSample = std::move(sample);
            *token = ++g_micTestToken;
            return S_OK;
        }
        catch (const std::bad_alloc&) { return E_OUTOFMEMORY; }
        catch (...) { return E_FAIL; }
    }

    __declspec(dllexport) HRESULT qc_start_mic_test(const wchar_t* id, int milliseconds, int64_t* token)
    {
        return StartMicTest(id, milliseconds, token, false);
    }

    __declspec(dllexport) HRESULT qc_start_mic_sample(const wchar_t* id, int64_t* token)
    {
        return StartMicTest(id, MicSampleMilliseconds, token, true);
    }

    // Positive = actual interleaved sample count; zero = still finishing; negative = unavailable.
    __declspec(dllexport) int qc_read_mic_sample(int64_t token, int16_t* pcm, int capacity)
    {
        if (!pcm || capacity < MicSampleCount) return -1;
        std::lock_guard guard(g_micTestLock);
        if (!g_micTest || !g_micSample || token != g_micTestToken) return -1;
        if (!g_micTest->TestFinished()) return 0;
        const auto status = g_micTest->SignalStatus();
        std::lock_guard sampleGuard(g_micSample->lock);
        if (FAILED(status.error) || status.stage != static_cast<int>(qc::AudioStage::Complete) ||
            status.actualFlow != 1 /* eCapture */ || !g_micSample->used) return -1;
        std::copy_n(g_micSample->pcm.data(), g_micSample->used, pcm);
        return static_cast<int>(g_micSample->used);
    }

    __declspec(dllexport) int qc_read_mic_test(int64_t token, QcAudioSignal* signal, int size)
    {
        if (!signal || size != sizeof(QcAudioSignal)) return 0;
        std::lock_guard guard(g_micTestLock);
        if (!g_micTest || g_micTestToken != token) return 0;
        *signal = g_micTest->SignalStatus();
        return 1;
    }

    // Finish an explicit sample without discarding its captured PCM. The normal
    // read endpoint remains unavailable until the source has actually stopped.
    __declspec(dllexport) int qc_finish_mic_sample(int64_t token)
    {
        std::lock_guard guard(g_micTestLock);
        if (!g_micTest || !g_micSample || g_micTestToken != token) return 0;
        g_micTest->RequestStop();
        return 1;
    }

    __declspec(dllexport) void qc_stop_mic_test(int64_t token)
    {
        std::lock_guard guard(g_micTestLock);
        if (g_micTest && g_micTestToken == token)
        {
            g_micTest->RequestStop();
            if (g_micSample) g_micSample->Discard();
            g_micSample.reset();
            ++g_micTestToken;
        }
    }

    // Synthetic samples only; opens no device. Checks the voice tap's bounds, downmix, tokens, busy drops and freeing,
    // and times one 20 ms audio block (960 stereo frames) pushed while open and while closed. 1 = passed.
    __declspec(dllexport) int qc_test_voice_tap(double* openNsPerBlock, double* closedNsPerBlock)
    {
        constexpr size_t Block = qc::SampleRate / 50;
        auto tap = std::make_unique<qc::VoiceTap>();
        std::vector<float> block(Block * 2), out(qc::VoiceTap::Capacity + 1000);
        int64_t dropped = 0;
        auto fill = [&](size_t first) {
            for (size_t i = 0; i < Block; i++) block[2 * i] = block[2 * i + 1] = static_cast<float>(first + i);
        };

        tap->Push(block.data(), Block);
        if (tap->AllocatedSamples() != 0 || tap->Read(1, out.data(), 10, dropped) != -1) return -1;

        tap->Open(7);
        if (tap->Read(8, out.data(), 10, dropped) != -1 || tap->Read(7, out.data(), 10, dropped) != 0) return -2;
        for (size_t i = 0; i < Block; i++) { block[2 * i] = static_cast<float>(i); block[2 * i + 1] = static_cast<float>(i) + 1; }
        tap->Push(block.data(), Block);
        if (tap->Read(7, out.data(), static_cast<int>(out.size()), dropped) != static_cast<int>(Block) || dropped != 0) return -3;
        for (size_t i = 0; i < Block; i++)
            if (out[i] != static_cast<float>(i) + 0.5f) return -4;

        // Over capacity: the oldest go first and are counted.
        size_t pushed = 0;
        while (pushed < qc::VoiceTap::Capacity + 100)
        {
            size_t n = std::min(Block, qc::VoiceTap::Capacity + 100 - pushed);
            fill(pushed);
            tap->Push(block.data(), n);
            pushed += n;
        }
        int n = tap->Read(7, out.data(), static_cast<int>(out.size()), dropped);
        if (n != static_cast<int>(qc::VoiceTap::Capacity) || dropped != 100) return -5;
        if (out[0] != 100.0f || out[static_cast<size_t>(n) - 1] != static_cast<float>(pushed - 1)) return -6;

        // A reader holding the lock: the audio thread drops the block instead of waiting.
        {
            std::atomic<int> stage{ 0 };
            std::thread holder([&] {
                auto hold = tap->TestHold();
                stage = 1;
                while (stage.load() != 2) Sleep(1);
            });
            while (stage.load() != 1) Sleep(1);
            fill(0);
            tap->Push(block.data(), Block);
            stage = 2;
            holder.join();
        }
        if (tap->Read(7, out.data(), static_cast<int>(out.size()), dropped) != 0 || dropped != static_cast<int64_t>(Block)) return -7;

        // Closing frees everything; a stale token neither closes nor reads a newer opening.
        if (tap->Close(8) || !tap->Close(7) || tap->AllocatedSamples() != 0 || tap->Read(7, out.data(), 10, dropped) != -1) return -8;
        tap->Push(block.data(), Block);
        tap->Open(9);
        if (tap->Read(7, out.data(), 10, dropped) != -1 || tap->Close(7)) return -9;
        if (tap->Read(9, out.data(), 10, dropped) != 0 || dropped != 0) return -10;

        LARGE_INTEGER frequency{}, start{}, end{};
        QueryPerformanceFrequency(&frequency);
        constexpr int Rounds = 2000;
        int64_t openTicks = 0;
        for (int round = 0; round < Rounds; round++)
        {
            fill(static_cast<size_t>(round) * Block);
            QueryPerformanceCounter(&start);
            if (tap->IsOpen()) tap->Push(block.data(), Block);
            QueryPerformanceCounter(&end);
            openTicks += end.QuadPart - start.QuadPart;
            if (round % 5 == 4) tap->Read(9, out.data(), static_cast<int>(out.size()), dropped);
        }
        tap->Close(9);
        QueryPerformanceCounter(&start);
        for (int round = 0; round < Rounds; round++)
            if (tap->IsOpen()) tap->Push(block.data(), Block);
        QueryPerformanceCounter(&end);
        if (openNsPerBlock) *openNsPerBlock = openTicks * 1e9 / frequency.QuadPart / Rounds;
        if (closedNsPerBlock) *closedNsPerBlock = (end.QuadPart - start.QuadPart) * 1e9 / frequency.QuadPart / Rounds;
        return tap->AllocatedSamples() == 0 ? 1 : -11;
    }

    // Synthetic float fixture only: validates the default listening mix's
    // summation/soft limit without capturing any private device audio.
    __declspec(dllexport) int qc_test_playback_mix(const float* left, const float* right, int count, float* output)
    {
        if (!left || !right || !output || count < 0 || count > 192000) return -1;
        for (int i = 0; i < count; ++i)
            output[i] = qc::SoftLimitPlaybackSample(left[i] + right[i]);
        return count;
    }

    // Synthetic float fixture only. Does not open an endpoint.
    __declspec(dllexport) float qc_test_audio_packet_peak(const float* samples, int count)
    {
        return count >= 0 && count <= 48000 ? qc::AudioPacketPeak(samples, static_cast<size_t>(count)) : -1;
    }

    // Feed synthetic 20 ms packets through the production mixer without opening an endpoint.
    __declspec(dllexport) int qc_test_audio_timeline(const int* startsMs, const int* sources, const int* restarts,
        int packets, int drainBeforePacket, int drainMs, float* left, int outputFrames)
    {
        if (!startsMs || !sources || !restarts || !left || packets <= 0 || packets > 128 ||
            outputFrames <= 0 || outputFrames > qc::SampleRate ||
            drainBeforePacket < 0 || drainBeforePacket > packets ||
            drainMs < 0 || drainMs > outputFrames / (qc::SampleRate / 1000)) return 0;
        qc::TrackMixer mixer(0, true);
        qc::MixerSink first(mixer, qc::SampleRate), second(mixer, qc::SampleRate);
        constexpr int frames = qc::SampleRate / 50;
        const std::vector<float> samples(frames * qc::Channels, 0.75f);
        std::vector<float> mixed;
        int written = 0;
        auto drain = [&](int until) {
            mixer.Take(until, mixed);
            for (size_t i = 0; i < mixed.size(); i += qc::Channels)
                left[written++] = mixed[i];
        };
        for (int i = 0; i < packets; ++i)
        {
            if (startsMs[i] < 0 || startsMs[i] > 10000 ||
                (sources[i] != 0 && sources[i] != 1)) return 0;
            if (i == drainBeforePacket) drain(drainMs * (qc::SampleRate / 1000));
            auto& sink = sources[i] == 0 ? first : second;
            sink.Push(samples.data(), frames, 1000LL * startsMs[i], restarts[i] != 0);
        }
        drain(outputFrames);
        return written;
    }

    // Synthetic float fixture only. Does not open an endpoint.
    __declspec(dllexport) int qc_test_audio_levels(const float* samples, int count, float* peak, float* rms, int64_t* mixerBlocks)
    {
        if (count < 0 || count > 48000 || count % qc::Channels != 0 || !peak || !rms || !mixerBlocks) return 0;
        auto levels = qc::MeasureAudioLevels(samples, static_cast<size_t>(count));
        *peak = levels.peak;
        *rms = levels.rms;
        qc::TrackMixer mixer(0, true);
        qc::MixerSink sink(mixer, qc::SampleRate);
        sink.Push(samples, static_cast<uint32_t>(count / qc::Channels), 0, true);
        std::vector<float> mixed;
        mixer.Take(count / qc::Channels, mixed);
        *mixerBlocks = mixer.NonzeroBlocks();
        return 1;
    }

    __declspec(dllexport) void qc_display_diagnostics(wchar_t* text, int length)
    {
        CopyError(qc::DisplayDiagnostics(), text, length);
    }

    __declspec(dllexport) int qc_start(const QcConfig* config, wchar_t* error, int errorLength)
    {
        if (!config) return 0;
        return StartEngine(*config, false, nullptr, 0, error, errorLength);
    }

    __declspec(dllexport) int qc_start_with_source(const QcConfig* config, const QcEndpointTrack* endpoints, int count,
        const QcVideoOptions* video, const wchar_t* displayIdentity, const QcGameWindow* game, wchar_t* error, int errorLength)
    {
        if (!config || !video || count < -1 || count > 16 || (count > 0 && !endpoints) ||
            video->backend < 0 || video->backend == 5 || video->backend > GameDisplayFallbackBackend ||
            video->nvencPreset < 0 || video->nvencPreset > 2)
        {
            CopyError("Invalid endpoint audio configuration.", error, errorLength);
            return 0;
        }
        for (int i = 0; i < count; i++)
        {
            const auto& track = endpoints[i];
            if ((track.flow != 0 && track.flow != 1) || !track.deviceId || !*track.deviceId || !track.title || !*track.title)
            {
                CopyError("Each audio track needs a playback or microphone endpoint and a name.", error, errorLength);
                return 0;
            }
            for (int prior = 0; prior < i; prior++)
                if (_wcsicmp(track.deviceId, endpoints[prior].deviceId) == 0)
                {
                    CopyError("An audio endpoint can only be recorded once.", error, errorLength);
                    return 0;
                }
        }
        const bool requiresGame = video->backend == GameWindowGraphicsBackend || video->backend == GameDisplayFallbackBackend;
        if (video->backend == GameWindowGraphicsBackend && (config->outWidth < 16 || config->outHeight < 16))
        {
            CopyError("The game window capture area is too small.", error, errorLength);
            return 0;
        }
        if (displayIdentity && (!*displayIdentity || (video->backend != 3 && !requiresGame) || !config->monitorDevice || !*config->monitorDevice))
        {
            CopyError("Authorized capture requires a named physical display and a fixed source.", error, errorLength);
            return 0;
        }
        if ((requiresGame && !game) || (game && (!displayIdentity || !game->handle || !game->thread || !game->process || game->started <= 0)))
        {
            CopyError("The game window and its authorized display could not be verified.", error, errorLength);
            return 0;
        }
        return StartEngine(*config, count >= 0, endpoints, std::max(0, count), error, errorLength, *video, displayIdentity, game);
    }


    // Companion acquisition is isolated from all monitor capture backends.
    __declspec(dllexport) int qc_start_discord_group(const QcConfig* config, const QcEndpointTrack* endpoints,
        int count, const QcVideoOptions* video, const QcGameWindow* windows, int windowCount, HWND main,
        const QcDiscordConfig* discord, wchar_t* error, int errorLength)
    {
        if (!config || !video || !discord ||
            (discord->allowWide != 0 && discord->allowWide != 1) ||
            video->backend < 0 || video->backend > 5 ||
            count < -1 || count > 16 || (count > 0 && !endpoints) ||
            video->nvencPreset < 0 || video->nvencPreset > 2 ||
            config->outWidth < 64 || config->outWidth > qc::DiscordMaxDimension ||
            config->outHeight < 64 || config->outHeight > qc::DiscordMaxDimension ||
            config->outWidth * config->outHeight > qc::DiscordCanvasPixelBudget ||
            config->outWidth > (discord->allowWide ? qc::DiscordMaximumWidth(config->outHeight) :
                qc::DiscordStandardWidth(config->outHeight)) ||
            (config->outWidth & 7) || (config->outHeight & 1))
        {
            CopyError("Invalid companion capture configuration.", error, errorLength);
            return 0;
        }
        for (int i = 0; i < count; ++i)
        {
            if ((endpoints[i].flow != 0 && endpoints[i].flow != 1) ||
                !endpoints[i].deviceId || !*endpoints[i].deviceId ||
                !endpoints[i].title || !*endpoints[i].title)
            {
                CopyError("Invalid companion audio endpoint.", error, errorLength);
                return 0;
            }
            for (int j = 0; j < i; ++j)
                if (_wcsicmp(endpoints[i].deviceId, endpoints[j].deviceId) == 0)
                {
                    CopyError("Duplicate companion audio endpoint.", error, errorLength);
                    return 0;
                }
        }
        try
        {
            if (qc::DiscordGrantCurrent(discord->grantUntil) &&
                qc::ValidateDiscordGroup(windows, windowCount, main) &&
                qc::VerifyDiscordPublishers(windows, windowCount) &&
                qc::DiscordGrantCurrent(discord->grantUntil))
                return StartEngine(*config, count >= 0, endpoints, std::max(0, count),
                    error, errorLength, *video, nullptr, nullptr, windows, windowCount, main, discord);
        }
        catch (const std::exception&) {}
        CopyError(qc::DiscordGrantCurrent(discord->grantUntil)
            ? "Discord window identity or publisher could not be verified."
            : "Discord startup authorization expired.", error, errorLength);
        return 0;
    }

    __declspec(dllexport) int qc_update_discord_group(const QcGameWindow* windows, int count, HWND main)
    {
        std::shared_lock guard(g_engineLock);
        try { return g_engine && g_engine->UpdateCompanionWindows(windows, count, main) ? 1 : 0; }
        catch (const std::exception&) { return 0; }
    }

    __declspec(dllexport) int qc_get_discord_layout(QcDiscordLayout* layout)
    {
        std::shared_lock guard(g_engineLock);
        return layout && g_engine && g_engine->GetDiscordLayout(*layout) ? 1 : 0;
    }

    __declspec(dllexport) int qc_plan_discord_layout(int width, int height, int allowWide, int mainWidth,
        int mainSlot, int mask, qc::DiscordRect* tiles)
    {
        if (!tiles || width < 64 || height < 64 || width > qc::DiscordMaxDimension || height > qc::DiscordMaxDimension ||
            mainSlot < -1 || mainSlot >= qc::DiscordMaxSources) return 0;
        const auto plan = qc::PlanDiscordLayout(width, height, allowWide != 0, mainWidth, mainSlot, mask);
        std::copy(plan.tiles.begin(), plan.tiles.end(), tiles);
        return plan.displayedMask;
    }

    __declspec(dllexport) int qc_start_with_display(const QcConfig* config, const QcEndpointTrack* endpoints, int count,
        const QcVideoOptions* video, const wchar_t* displayIdentity, wchar_t* error, int errorLength)
    {
        return qc_start_with_source(config, endpoints, count, video, displayIdentity, nullptr, error, errorLength);
    }

    __declspec(dllexport) int qc_start_with_video(const QcConfig* config, const QcEndpointTrack* endpoints, int count,
        const QcVideoOptions* video, wchar_t* error, int errorLength)
    {
        return qc_start_with_display(config, endpoints, count, video, nullptr, error, errorLength);
    }

    __declspec(dllexport) int qc_start_endpoints(const QcConfig* config, const QcEndpointTrack* endpoints, int count,
        wchar_t* error, int errorLength)
    {
        if (count < 0) return 0;
        QcVideoOptions video{};
        return qc_start_with_video(config, endpoints, count, &video, error, errorLength);
    }

    __declspec(dllexport) void qc_video_diagnostics(wchar_t* text, int length)
    {
        std::shared_lock guard(g_engineLock);
        CopyError(g_engine ? g_engine->VideoDiagnostics() : "", text, length);
    }

    __declspec(dllexport) void qc_stop()
    {
        std::unique_lock guard(g_engineLock);
        DrainMicrophoneTest();
        g_engine.reset();
    }

    __declspec(dllexport) void qc_set_audio_processes(uint32_t desktopExclude, const uint32_t* desktopInclude, int desktopCount,
        const uint32_t* chat, int chatCount, const uint32_t* music, int musicCount, const uint32_t* subtract, int subtractCount)
    {
        std::shared_lock guard(g_engineLock);
        if (!g_engine) return;
        auto list = [](const uint32_t* pids, int count) { return std::vector<DWORD>(pids, pids + (pids && count > 0 ? count : 0)); };
        g_engine->SetAudioProcesses(desktopExclude, list(desktopInclude, desktopCount), list(chat, chatCount), list(music, musicCount),
            list(subtract, subtractCount));
    }

    __declspec(dllexport) int64_t qc_test_subtract_offset(uint32_t pid)
    {
        std::shared_lock guard(g_engineLock);
        return g_engine ? g_engine->TestSubtractOffset(pid) : INT64_MIN;
    }

    __declspec(dllexport) void qc_test_play_noise(int milliseconds, float amplitude)
    {
        qc::PlayTestNoise(milliseconds, amplitude);
    }

    __declspec(dllexport) void qc_test_process_loopback(uint32_t pid, int include, int milliseconds, float amplitude,
        qc::ProcessLoopbackProbe* probe)
    {
        if (probe) *probe = qc::TestProcessLoopback(pid, include != 0, milliseconds, amplitude);
    }

    __declspec(dllexport) void qc_test_downmix71(const float* surround, int frames, float* stereo)
    {
        if (surround && stereo && frames > 0) qc::DownmixSurround71ToStereo(surround, static_cast<uint32_t>(frames), stereo);
    }

    __declspec(dllexport) void qc_restart_video()
    {
        std::shared_lock guard(g_engineLock);
        if (g_engine) g_engine->RequestRebuild();
    }

    /// Records this window (a game's) instead of the monitor, at this size and bitrate; 0 goes back to the monitor.
    __declspec(dllexport) void qc_set_capture_window(uint64_t window, int width, int height, int videoKbps)
    {
        std::shared_lock guard(g_engineLock);
        if (g_engine) g_engine->SetCaptureWindow(reinterpret_cast<HWND>(static_cast<uintptr_t>(window)), width, height, videoKbps);
    }

    __declspec(dllexport) void qc_test_freeze_video(int milliseconds)
    {
        std::shared_lock guard(g_engineLock);
        if (g_engine) g_engine->TestFreezeVideo(milliseconds);
    }

    __declspec(dllexport) void qc_test_flat_below(int bytes)
    {
        std::shared_lock guard(g_engineLock);
        if (g_engine) g_engine->TestFlatBelow(bytes);
    }

    __declspec(dllexport) int qc_save(const wchar_t* path, int seconds, const wchar_t* title, wchar_t* error, int errorLength)
    {
        std::shared_lock guard(g_engineLock);
        if (!g_engine)
        {
            CopyError("Recording is off.", error, errorLength);
            return 0;
        }
        std::string message;
        if (!g_engine->Save(path, seconds, title ? title : L"", message))
        {
            CopyError(message, error, errorLength);
            return 0;
        }
        return 1;
    }

    __declspec(dllexport) int qc_get_stats(QcStats* stats)
    {
        std::shared_lock guard(g_engineLock);
        *stats = {};
        if (!g_engine) return 0;
        g_engine->GetStats(*stats);
        return 1;
    }

    __declspec(dllexport) int qc_try_get_replay_memory_stats(QcReplayMemoryStats* stats)
    {
        std::shared_lock guard(g_engineLock, std::try_to_lock);
        return guard && g_engine && stats && g_engine->TryReplayMemoryStats(*stats);
    }

    __declspec(dllexport) int qc_video_source_lost()
    {
        std::shared_lock guard(g_engineLock);
        return g_engine ? g_engine->VideoSourceLoss() : 0;
    }

    __declspec(dllexport) int qc_has_video_output()
    {
        std::shared_lock guard(g_engineLock);
        return g_engine && g_engine->HasVideoOutput();
    }

    __declspec(dllexport) int qc_test_authorized_video_invalidation(int stall)
    {
        return qc::Engine::TestAuthorizedVideoInvalidation(3, stall != 0);
    }

    __declspec(dllexport) int qc_test_window_item_refusal(int32_t hr)
    {
        return qc::WindowItemRefusal(static_cast<HRESULT>(hr));
    }

    __declspec(dllexport) int qc_test_game_video_invalidation(int backend, int stall)
    {
        return (backend == GameWindowGraphicsBackend || backend == GameDisplayFallbackBackend) &&
            qc::Engine::TestAuthorizedVideoInvalidation(backend, stall != 0);
    }

    __declspec(dllexport) int qc_get_replay_position(QcReplayPosition* position)
    {
        std::shared_lock guard(g_engineLock);
        if (!g_engine || !position || g_engine->VideoSourceLost()) return 0;
        g_engine->GetReplayPosition(*position);
        return 1;
    }

    __declspec(dllexport) int qc_get_replay_epoch_position(QcReplayPosition* position, int64_t* sourceStartUs)
    {
        std::shared_lock guard(g_engineLock);
        if (!g_engine || !position || !sourceStartUs || g_engine->VideoSourceLost()) return 0;
        g_engine->GetReplayPosition(*position, sourceStartUs);
        return *sourceStartUs >= 0;
    }

    __declspec(dllexport) int qc_save_replay_with_video(const wchar_t* path, int seconds, const wchar_t* title, int64_t session,
        int64_t requestUs, QcReplaySpan* span, QcReplayAnchor* anchors, int count, QcReplayVideo* savedVideo,
        wchar_t* error, int errorLength)
    {
        if (savedVideo) *savedVideo = {};
        if (!path || !span || seconds <= 0 || count < 0 || count > 128 || (count && !anchors))
        {
            CopyError("Invalid replay request.", error, errorLength);
            return 0;
        }
        std::shared_lock guard(g_engineLock);
        QcReplayPosition position{};
        if (g_engine) g_engine->GetReplayPosition(position);
        if (!g_engine || position.session != session || g_engine->VideoSourceLost())
        {
            CopyError("The recording session ended before the replay could be saved.", error, errorLength);
            return 0;
        }
        std::string message;
        if (g_engine->Save(path, seconds, title ? title : L"", message, span, anchors, count, requestUs, savedVideo)) return 1;
        CopyError(message, error, errorLength);
        return 0;
    }

    // Captures the smallest decodable source containing [fromUs,toUs].
    // The preceding keyframe may live earlier than fromUs. Callers must use
    // reported firstUs, never assume packet-accurate trim or source permissions.
    // Standalone saves can round the start forward and resolve replay anchors.
    // Status 2 is success with a late start proven by the initial video packet.
    __declspec(dllexport) int qc_save_replay_epoch_range_with_video(
        const wchar_t* path, int64_t fromUs, int64_t toUs, const wchar_t* title, int64_t session, int64_t source,
        QcReplaySpan* span, QcReplayVideo* savedVideo, QcReplayAnchor* anchors, int count, int roundStartForward,
        wchar_t* error, int errorLength, const wchar_t* packetProof)
    {
        if (savedVideo) *savedVideo = {};
        if (!path || !span || source <= 0 || fromUs < 0 || toUs <= fromUs || toUs - fromUs > 3'600'000'000LL ||
            count < 0 || count > 128 || (count && !anchors))
        {
            CopyError("Invalid source segment range.", error, errorLength);
            return 0;
        }
        std::shared_lock guard(g_engineLock);
        QcReplayPosition position{};
        int64_t sourceStartUs = -1;
        if (g_engine) g_engine->GetReplayPosition(position, &sourceStartUs);
        if (!g_engine || position.session != session || position.source != source || sourceStartUs < 0 ||
            g_engine->VideoSourceLost() || toUs > position.eventUs)
        {
            CopyError("The source segment is no longer authorized or available.", error, errorLength);
            return 0;
        }
        std::string message;
        int seconds = static_cast<int>((toUs - fromUs + 999'999) / 1'000'000);
        bool shortenedAtSessionStart = false;
        if (g_engine->Save(path, seconds, title ? title : L"", message, span, anchors, count, toUs,
                           savedVideo, fromUs, &shortenedAtSessionStart, source, roundStartForward != 0, packetProof))
            return shortenedAtSessionStart ? 2 : 1;
        CopyError(message, error, errorLength);
        return 0;
    }

    __declspec(dllexport) int qc_save_replay(const wchar_t* path, int seconds, const wchar_t* title, int64_t session,
        int64_t requestUs, QcReplaySpan* span, QcReplayAnchor* anchors, int count, wchar_t* error, int errorLength)
    {
        return qc_save_replay_with_video(path, seconds, title, session, requestUs, span, anchors, count, nullptr, error, errorLength);
    }

    // Deterministic packet fixture for the managed tests. No encoder, audio endpoints or desktop are opened.
    struct QcTestReplayFrame { int64_t timeUs, source; int key, clearBefore, audioOffsetUs; };

    __declspec(dllexport) int qc_test_replay_ring(const QcTestReplayFrame* frames, int frameCount, int bufferSeconds,
        int requestedSeconds, int64_t requestUs, QcReplayPosition* position, QcReplaySpan* span,
        QcReplayAnchor* anchors, int anchorCount, int* streamCounts, QcReplayMemoryStats* memory)
    {
        if (!frames || frameCount < 1 || frameCount > 1024 || bufferSeconds < 1 || requestedSeconds < 1 ||
            !position || !span || !streamCounts || !memory || anchorCount < 0 || anchorCount > 128 || (anchorCount && !anchors)) return 0;
        qc::PacketRing ring(static_cast<int64_t>(bufferSeconds) * 1'000'000);
        for (int i = 0; i < frameCount; ++i)
        {
            const auto& frame = frames[i];
            if (frame.clearBefore) ring.Clear();
            for (int stream = 0; stream < 4; ++stream)
            {
                auto* packet = av_packet_alloc();
                if (!packet) return 0;
                if (av_new_packet(packet, stream == 0 ? 100 : stream) < 0 ||
                    (stream == 0 && !av_packet_new_side_data(packet, AV_PKT_DATA_NEW_EXTRADATA, 4)))
                {
                    av_packet_free(&packet);
                    return 0;
                }
                const int64_t timeUs = stream == 0 ? frame.timeUs : frame.timeUs + frame.audioOffsetUs;
                ring.Push(packet, stream, timeUs, stream == 0 && frame.key != 0, frame.source);
            }
        }
        if (!ring.TryMemoryStats(*memory)) return 0;
        *position = {};
        position->eventUs = requestUs;
        ring.Position(*position);
        std::fill_n(streamCounts, 4, 0);
        int64_t first = 0;
        auto packets = ring.Snapshot(requestUs - static_cast<int64_t>(requestedSeconds) * 1'000'000,
            requestUs, first, span, anchors, anchorCount, 1'000'000 / 60);
        for (auto& entry : packets)
        {
            ++streamCounts[entry.stream];
            av_packet_free(&entry.packet);
        }
        return !packets.empty();
    }

    __declspec(dllexport) int qc_test_replay_packet_ownership()
    {
        qc::PacketRing ring(1'000'000);
        auto packet = std::unique_ptr<AVPacket, void(*)(AVPacket*)>(av_packet_alloc(), [](AVPacket* p) { av_packet_free(&p); });
        if (!packet || av_new_packet(packet.get(), 1) < 0) return 0;
        auto* sideData = av_packet_new_side_data(packet.get(), AV_PKT_DATA_NEW_EXTRADATA, 1);
        if (!sideData) return 0;
        *sideData = 42;
        *packet->data = 17;
        packet->pts = 50;
        auto* originalBuffer = packet->buf;
        auto* cloned = av_packet_clone(packet.get());
        const bool cloneCopiesSideData = cloned && cloned->buf != originalBuffer && cloned->data == packet->data &&
            cloned->side_data_elems == 1 && cloned->side_data[0].data != sideData;
        av_packet_free(&cloned);
        if (!cloneCopiesSideData) return 0;

        auto* owned = qc::MoveEncodedPacket(packet.get());
        if (!owned) return 0;
        ring.Push(owned, 0, 0, true, 1);
        if (packet->buf || packet->size || packet->side_data_elems || owned->buf != originalBuffer ||
            owned->side_data_elems != 1 || owned->side_data[0].data != sideData ||
            owned->pts != 50 || av_buffer_get_ref_count(owned->buf) != 1) return 0;

        auto snapshot = [&] {
            int64_t startUs = -1;
            return ring.Snapshot(0, 1'000'000, startUs);
        };
        auto pending = std::async(std::launch::async, snapshot);
        auto first = snapshot();
        auto second = pending.get();
        AVPacket* a = first.size() == 1 ? first.front().packet : nullptr;
        AVPacket* b = second.size() == 1 ? second.front().packet : nullptr;
        bool ok = a && b && a->data == owned->data && b->data == owned->data &&
            a->side_data_elems == 1 && b->side_data_elems == 1 &&
            a->side_data[0].data != sideData && b->side_data[0].data != sideData &&
            a->side_data[0].data != b->side_data[0].data && av_buffer_get_ref_count(a->buf) == 3;
        if (ok)
        {
            // Reuse the receive packet and advance far enough to evict the saved packet.
            ok = av_new_packet(packet.get(), 2) == 0;
            auto* next = ok ? qc::MoveEncodedPacket(packet.get()) : nullptr;
            if (next) ring.Push(next, 0, 4'000'000, true, 2);
            ok = next && av_buffer_get_ref_count(b->buf) == 2;
            ring.Clear();
            a->pts = 100;
            *a->side_data[0].data = 0;
            av_packet_free(&first.front().packet);
            ok = ok && av_buffer_get_ref_count(b->buf) == 1 && b->pts == 50 &&
                *b->data == 17 && *b->side_data[0].data == 42;
        }
        for (auto& e : first) av_packet_free(&e.packet);
        for (auto& e : second) av_packet_free(&e.packet);
        return ok;
    }

    // Audio with no video reference must still be evicted: 1 s window, 100 s of 10 ms packets.
    __declspec(dllexport) int qc_test_audio_only_ring_bound()
    {
        qc::PacketRing ring(1'000'000);
        for (int64_t i = 0; i < 10'000; ++i)
        {
            auto* packet = av_packet_alloc();
            if (!packet) return 0;
            if (av_new_packet(packet, 1) < 0) { av_packet_free(&packet); return 0; }
            ring.Push(packet, 1, i * 10'000, true);
        }
        QcReplayMemoryStats memory{};
        // Window plus the 2 s keyframe slack is at most ~301 packets.
        return ring.TryMemoryStats(memory) && memory.audioPackets > 0 && memory.audioPackets <= 305;
    }

    // Video stalls after its first keyframes while audio continues: audio must stay bounded, video and
    // its keyframe must be kept intact, and a snapshot must still start at that keyframe.
    __declspec(dllexport) int qc_test_stalled_video_audio_bound()
    {
        qc::PacketRing ring(1'000'000);
        auto push = [&](int stream, int64_t timeUs, bool key) {
            auto* packet = av_packet_alloc();
            if (!packet) return false;
            if (av_new_packet(packet, 1) < 0) { av_packet_free(&packet); return false; }
            ring.Push(packet, stream, timeUs, key);
            return true;
        };
        if (!push(0, 0, true) || !push(0, 33'000, false)) return 0;
        for (int64_t i = 0; i < 10'000; ++i)
            if (!push(1, i * 10'000, true)) return 0;
        QcReplayMemoryStats memory{};
        if (!ring.TryMemoryStats(memory) || memory.videoPackets != 2 || memory.audioPackets == 0 ||
            memory.audioPackets > 305) return 0;
        int64_t startUs = -1;
        auto entries = ring.Snapshot(0, 100'000'000, startUs);
        bool ok = startUs == 0;
        int video = 0;
        for (auto& e : entries) { if (e.stream == 0) ++video; av_packet_free(&e.packet); }
        return ok && video == 2;
    }

    __declspec(dllexport) int qc_test_stopped_replay_ownership()
    {
        return qc::Engine::TestStoppedReplayOwnership();
    }

    __declspec(dllexport) int qc_test_discord_replay_layout(const wchar_t* input, const wchar_t* output)
    {
        try { return input && output && qc::Engine::TestDiscordReplayLayout(input, output) ? 1 : 0; }
        catch (...) { return 0; }
    }

    __declspec(dllexport) int qc_test_discord_placeholder(const wchar_t* path, int* width, int* height)
    {
        if (!path || !width || !height) return 0;
        const auto com = CoInitializeEx(nullptr, COINIT_APARTMENTTHREADED);
        const auto pixels = qc::ReadDiscordPlaceholder(path);
        if (SUCCEEDED(com)) CoUninitialize();
        *width = pixels.width;
        *height = pixels.height;
        return !pixels.bgra.empty();
    }

    // Hardware-free test of the exact range snapshot path used by shared MKV
    // source writes. Captures only synthetic video/audio packet headers.
    __declspec(dllexport) int qc_test_replay_ring_range(
        const QcTestReplayFrame* frames, int frameCount, int bufferSeconds,
        int64_t fromUs, int64_t toUs, QcReplaySpan* span, int* streamCounts,
        int64_t source, int roundStartForward, int64_t* sourceStartUs)
    {
        if (!frames || frameCount < 1 || frameCount > 1024 || bufferSeconds < 1 ||
            fromUs < 0 || toUs <= fromUs || !span || !streamCounts) return 0;
        qc::PacketRing ring(static_cast<int64_t>(bufferSeconds) * 1'000'000);
        for (int i = 0; i < frameCount; ++i)
        {
            const auto& frame = frames[i];
            if (frame.clearBefore) ring.Clear();
            for (int stream = 0; stream < 4; ++stream)
            {
                AVPacket* packet = av_packet_alloc();
                if (!packet) return 0;
                const int64_t timeUs = stream == 0 ? frame.timeUs : frame.timeUs + frame.audioOffsetUs;
                ring.Push(packet, stream, timeUs,
                          stream == 0 && frame.key != 0, frame.source);
            }
        }
        std::fill_n(streamCounts, 4, 0);
        int64_t first = 0;
        bool shortenedAtSessionStart = false;
        QcReplayPosition position{};
        position.eventUs = toUs;
        ring.Position(position, sourceStartUs);
        auto packets = ring.Snapshot(fromUs, toUs, first, span, nullptr, 0,
            roundStartForward ? 1'000'000 / 60 : 0, &shortenedAtSessionStart, source);
        for (auto& entry : packets)
        {
            ++streamCounts[entry.stream];
            av_packet_free(&entry.packet);
        }
        return packets.empty() ? 0 : shortenedAtSessionStart ? 2 : 1;
    }
}
