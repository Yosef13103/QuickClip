// SPDX-License-Identifier: GPL-3.0-only
// Research executable only. Compile the real encoder setup without exposing a product entry point.
#include "../../src/QuickClip.Capture/Engine.cpp"

#include <d3d11_1.h>
#include <wrl/client.h>
#include <bit>
#include <chrono>
#include <filesystem>
#include <iostream>
#include <stdexcept>
#include <obs.h>

namespace
{
    using Microsoft::WRL::ComPtr;
    using Clock = std::chrono::steady_clock;
    namespace fs = std::filesystem;
    constexpr int Width = 320, Height = 180, FrameCount = 60;

    void Check(bool ok, const char* operation)
    {
        if (!ok) throw std::runtime_error(operation);
    }

    void Av(int result, const char* operation)
    {
        if (result < 0) throw std::runtime_error(std::string(operation) + ": " + qc::AvError(result));
    }

    template<class Function> Function Symbol(HMODULE module, const char* name)
    {
        const auto address = GetProcAddress(module, name);
        Check(address != nullptr, name);
        return std::bit_cast<Function>(address);
    }

    std::string Utf8(const fs::path& path)
    {
        auto value = path.u8string();
        return {value.begin(), value.end()};
    }

    struct Obs
    {
        HMODULE module;
#define OBS_API(name) decltype(&::name) name = Symbol<decltype(&::name)>(module, #name)
        OBS_API(obs_startup);
        OBS_API(obs_shutdown);
        OBS_API(obs_add_data_path);
        OBS_API(obs_reset_video);
        OBS_API(obs_enter_graphics);
        OBS_API(obs_leave_graphics);
        OBS_API(gs_get_device_obj);
        OBS_API(gs_texture_create);
        OBS_API(gs_texture_destroy);
        OBS_API(gs_texture_get_obj);
        OBS_API(gs_texture_get_shared_handle);
        OBS_API(gs_texture_acquire_sync);
        OBS_API(gs_texture_release_sync);
#undef OBS_API
    };

    struct ObsSession
    {
        Obs& obs;
        ~ObsSession() { obs.obs_shutdown(); }
    };

    struct Graphics
    {
        Obs& obs;
        explicit Graphics(Obs& api) : obs(api) { obs.obs_enter_graphics(); }
        ~Graphics() { obs.obs_leave_graphics(); }
    };

    struct Texture
    {
        Obs& obs;
        gs_texture_t* value = nullptr;
        ~Texture()
        {
            if (!value) return;
            Graphics guard(obs);
            obs.gs_texture_destroy(value);
        }
    };

    struct Buffer { AVBufferRef* value; ~Buffer() { av_buffer_unref(&value); } };
    struct Frame { AVFrame* value = av_frame_alloc(); ~Frame() { av_frame_free(&value); } };

    struct Output
    {
        AVFormatContext* file = nullptr;
        AVPacket* packet = av_packet_alloc();
        AVStream* stream = nullptr;
        int packets = 0;

        ~Output()
        {
            av_packet_free(&packet);
            if (file) { avio_closep(&file->pb); avformat_free_context(file); }
        }

        void Open(const fs::path& path, const AVCodecContext* encoder)
        {
            Check(packet != nullptr, "allocate packet");
            auto name = Utf8(path);
            Av(avformat_alloc_output_context2(&file, nullptr, "mp4", name.c_str()), "allocate MP4");
            stream = avformat_new_stream(file, nullptr);
            Check(stream != nullptr, "allocate stream");
            stream->time_base = encoder->time_base;
            stream->avg_frame_rate = encoder->framerate;
            Av(avcodec_parameters_from_context(stream->codecpar, encoder), "copy encoder parameters");
            Av(avio_open(&file->pb, name.c_str(), AVIO_FLAG_WRITE), "open generated output");
            Av(avformat_write_header(file, nullptr), "write MP4 header");
        }

        void Submit(AVCodecContext* encoder, AVFrame* frame)
        {
            Av(avcodec_send_frame(encoder, frame), "send hardware frame");
            for (;;)
            {
                int result = avcodec_receive_packet(encoder, packet);
                if (result == AVERROR(EAGAIN) || result == AVERROR_EOF) return;
                Av(result, "receive NVENC packet");
                packet->stream_index = stream->index;
                av_packet_rescale_ts(packet, encoder->time_base, stream->time_base);
                Av(av_interleaved_write_frame(file, packet), "mux packet");
                ++packets;
            }
        }
    };

    int64_t CreationTime(HANDLE process)
    {
        FILETIME created{}, exited{}, kernel{}, user{};
        if (!GetProcessTimes(process, &created, &exited, &kernel, &user)) return 0;
        return static_cast<int64_t>((uint64_t{created.dwHighDateTime} << 32) | created.dwLowDateTime);
    }

    struct Window
    {
        HWND handle = CreateWindowExW(0, L"STATIC", L"", 0, 0, 0, 0, 0, HWND_MESSAGE, nullptr, nullptr, nullptr);
        ~Window() { if (handle) DestroyWindow(handle); }
    };

    struct Lease
    {
        QcGameWindow target;
        unsigned generation;
        int sequence;
        Clock::time_point produced;
    };

    // The generator issues these leases itself. This cannot attest OBS hook frames.
    struct Authorization
    {
        QcGameWindow target;
        HANDLE process;
        unsigned generation = 1;
        int next = 0;
        bool active = true;

        bool Allows(const Lease& lease, Clock::time_point now) const
        {
            const auto& other = lease.target;
            if (!active || generation != lease.generation || lease.sequence != next ||
                lease.produced > now || now - lease.produced > std::chrono::milliseconds(500) ||
                other.handle != target.handle || other.thread != target.thread ||
                other.process != target.process || other.started != target.started) return false;
            DWORD pid = 0;
            return GetWindowThreadProcessId(target.handle, &pid) == target.thread && pid == target.process &&
                GetProcessId(process) == pid && WaitForSingleObject(process, 0) == WAIT_TIMEOUT &&
                target.started != 0 && CreationTime(process) == target.started;
        }

        void Revoke() { active = false; ++generation; }
    };

    ComPtr<IDXGIAdapter> Adapter(ID3D11Device* device)
    {
        ComPtr<IDXGIDevice> dxgi;
        ComPtr<IDXGIAdapter> adapter;
        Check(device && SUCCEEDED(device->QueryInterface(IID_PPV_ARGS(&dxgi))) &&
            SUCCEEDED(dxgi->GetAdapter(&adapter)), "get D3D11 adapter");
        return adapter;
    }

    void TestDenials(Authorization& gate, Window& window)
    {
        Window other;
        Check(other.handle != nullptr, "create second fixture HWND");
        const auto now = Clock::now();
        const Lease lease{gate.target, gate.generation, gate.next, now};
        Check(gate.Allows(lease, now), "valid generated lease");
        const Lease wrong[] = {
            {{other.handle, gate.target.thread, gate.target.process, gate.target.started}, gate.generation, gate.next, now},
            {{window.handle, gate.target.thread + 1, gate.target.process, gate.target.started}, gate.generation, gate.next, now},
            {{window.handle, gate.target.thread, gate.target.process + 1, gate.target.started}, gate.generation, gate.next, now},
            {{window.handle, gate.target.thread, gate.target.process, gate.target.started + 1}, gate.generation, gate.next, now},
            {gate.target, gate.generation + 1, gate.next, now},
            {gate.target, gate.generation, gate.next - 1, now},
            {gate.target, gate.generation, gate.next + 1, now},
            {gate.target, gate.generation, gate.next, now - std::chrono::seconds(1)},
            {gate.target, gate.generation, gate.next, now + std::chrono::seconds(1)},
        };
        for (const auto& denied : wrong) Check(!gate.Allows(denied, now), "admitted invalid lease");
        auto reusedProcess = gate;
        ++reusedProcess.target.started;
        auto reusedLease = lease;
        reusedLease.target = reusedProcess.target;
        Check(!reusedProcess.Allows(reusedLease, now), "admitted lease with the wrong live process creation time");
        auto revoked = gate;
        revoked.Revoke();
        Check(!revoked.Allows(lease, now), "admitted revoked lease");
        Check(DestroyWindow(window.handle), "destroy fixture HWND");
        window.handle = nullptr;
        Check(!gate.Allows(lease, Clock::now()), "admitted destroyed HWND");
        std::cout << "authorization_denials=12\n";
    }

    void Run(Obs& obs, const fs::path& output)
    {
        ComPtr<ID3D11Device> producer;
        ComPtr<ID3D11DeviceContext1> draw;
        ComPtr<ID3D11RenderTargetView> view;
        Texture texture{obs};
        uint32_t sharedHandle = GS_INVALID_HANDLE;
        {
            Graphics guard(obs);
            producer = static_cast<ID3D11Device*>(obs.gs_get_device_obj());
            Check(producer != nullptr, "get OBS graphics device");
            ComPtr<ID3D11DeviceContext> context;
            producer->GetImmediateContext(&context);
            Check(SUCCEEDED(context.As(&draw)), "get OBS D3D11.1 context");
            texture.value = obs.gs_texture_create(Width, Height, GS_BGRA, 1, nullptr, GS_RENDER_TARGET | GS_SHARED_KM_TEX);
            Check(texture.value != nullptr, "create OBS keyed texture");
            auto* native = static_cast<ID3D11Texture2D*>(obs.gs_texture_get_obj(texture.value));
            D3D11_RENDER_TARGET_VIEW_DESC target{};
            target.Format = DXGI_FORMAT_B8G8R8A8_UNORM;
            target.ViewDimension = D3D11_RTV_DIMENSION_TEXTURE2D;
            Check(native && SUCCEEDED(producer->CreateRenderTargetView(native, &target, &view)), "create OBS texture view");
            sharedHandle = obs.gs_texture_get_shared_handle(texture.value);
            Check(sharedHandle != GS_INVALID_HANDLE, "export OBS shared texture");
        }

        Buffer device{av_hwdevice_ctx_alloc(AV_HWDEVICE_TYPE_D3D11VA)};
        Check(device.value != nullptr, "allocate FFmpeg device");
        auto* hw = static_cast<AVD3D11VADeviceContext*>(reinterpret_cast<AVHWDeviceContext*>(device.value->data)->hwctx);
        const auto adapter = Adapter(producer.Get());
        Check(SUCCEEDED(D3D11CreateDevice(adapter.Get(), D3D_DRIVER_TYPE_UNKNOWN, nullptr, D3D11_CREATE_DEVICE_BGRA_SUPPORT,
            nullptr, 0, D3D11_SDK_VERSION, &hw->device, nullptr, nullptr)), "create separate encoder D3D11 device");
        DXGI_ADAPTER_DESC sourceAdapter{}, encoderAdapter{};
        Check(SUCCEEDED(adapter->GetDesc(&sourceAdapter)) && SUCCEEDED(Adapter(hw->device)->GetDesc(&encoderAdapter)) &&
            producer.Get() != hw->device && sourceAdapter.AdapterLuid.LowPart == encoderAdapter.AdapterLuid.LowPart &&
            sourceAdapter.AdapterLuid.HighPart == encoderAdapter.AdapterLuid.HighPart, "encoder adapter mismatch");
        Av(av_hwdevice_ctx_init(device.value), "initialize FFmpeg device");

        ComPtr<ID3D11Texture2D> shared;
        ComPtr<IDXGIKeyedMutex> mutex;
        Check(SUCCEEDED(hw->device->OpenSharedResource(reinterpret_cast<HANDLE>(static_cast<uintptr_t>(sharedHandle)),
            IID_PPV_ARGS(&shared))) && SUCCEEDED(shared.As(&mutex)), "open keyed OBS texture on encoder device");
        D3D11_TEXTURE2D_DESC input{};
        shared->GetDesc(&input);
        Check(input.Width == Width && input.Height == Height && input.ArraySize == 1 && input.MipLevels == 1 &&
            input.SampleDesc.Count == 1 && input.Format == DXGI_FORMAT_B8G8R8A8_TYPELESS &&
            input.Usage == D3D11_USAGE_DEFAULT && input.CPUAccessFlags == 0, "unexpected shared texture layout");
        Check(mutex->AcquireSync(1, 1) == WAIT_TIMEOUT, "unpublished texture should time out");

        Buffer frames{av_hwframe_ctx_alloc(device.value)};
        Check(frames.value != nullptr, "allocate hardware frames");
        auto* fc = reinterpret_cast<AVHWFramesContext*>(frames.value->data);
        fc->format = AV_PIX_FMT_D3D11;
        fc->sw_format = AV_PIX_FMT_BGRA;
        fc->width = Width;
        fc->height = Height;
        Av(av_hwframe_ctx_init(frames.value), "initialize BGRA hardware frames");

        qc::Engine::Shared state(1'000'000);
        state.encoder = "h264_nvenc";
        state.outWidth = Width;
        state.outHeight = Height;
        state.videoOptions.nvencPreset = 2;
        qc::VideoPipe pipe;
        std::string error;
        if (!pipe.OpenEncoder(state, 4000, error, frames.value)) throw std::runtime_error(error);
        Output file;
        file.Open(output, pipe.encoder);

        Window window;
        Check(window.handle != nullptr, "create generated target HWND");
        const HANDLE process = GetCurrentProcess();
        const QcGameWindow target{window.handle, GetCurrentThreadId(), GetCurrentProcessId(), CreationTime(process)};
        Authorization gate{target, process};
        Frame frame;
        Check(frame.value != nullptr, "allocate frame");
        for (int i = 0; i < FrameCount; ++i)
        {
            Lease lease{target, gate.generation, i, {}};
            {
                Graphics guard(obs);
                // The exact OBS pin takes key 0 on creation of a keyed texture.
                if (i) Check(obs.gs_texture_acquire_sync(texture.value, 0, 5) == 0, "acquire OBS producer key");
                lease.produced = Clock::now();
                const float black[] = {0, 0, 0, 1}, white[] = {1, 1, 1, 1};
                draw->ClearRenderTargetView(view.Get(), black);
                for (int bit = 0; bit < 6; ++bit)
                {
                    const D3D11_RECT rect{bit * 50 + 10, 20, bit * 50 + 40, 160};
                    draw->ClearView(view.Get(), i & (1 << bit) ? white : black, &rect, 1);
                }
                draw->Flush();
                Check(obs.gs_texture_release_sync(texture.value, 1) == 0, "release OBS producer key");
            }
            Check(gate.Allows(lease, Clock::now()), "reject stale or unauthorized producer lease");
            Av(av_hwframe_get_buffer(frames.value, frame.value, 0), "get encoder-owned frame");
            auto* dst = reinterpret_cast<ID3D11Texture2D*>(frame.value->data[0]);
            D3D11_TEXTURE2D_DESC desc{};
            dst->GetDesc(&desc);
            Check(!frame.value->data[1] && desc.Format == DXGI_FORMAT_B8G8R8A8_UNORM &&
                desc.Width == Width && desc.Height == Height && desc.ArraySize == 1 && desc.MipLevels == 1 &&
                desc.SampleDesc.Count == 1 && desc.Usage == D3D11_USAGE_DEFAULT && desc.CPUAccessFlags == 0,
                "unexpected encoder surface layout");
            Check(mutex->AcquireSync(1, 5) == S_OK, "acquire encoder key");
            hw->lock(hw->lock_ctx);
            hw->device_context->CopyResource(dst, shared.Get());
            hw->device_context->Flush();
            hw->unlock(hw->lock_ctx);
            Check(mutex->ReleaseSync(0) == S_OK && hw->device->GetDeviceRemovedReason() == S_OK &&
                producer->GetDeviceRemovedReason() == S_OK, "release encoder key or device lost");
            Check(gate.Allows(lease, Clock::now()), "reject lease at encoder submission");
            frame.value->pts = i;
            file.Submit(pipe.encoder, frame.value);
            ++gate.next;
            av_frame_unref(frame.value);
        }
        file.Submit(pipe.encoder, nullptr);
        Check(file.packets == FrameCount, "encoded packet count mismatch");
        Av(av_write_trailer(file.file), "finish MP4");
        Av(avio_closep(&file.file->pb), "close MP4");
        TestDenials(gate, window);
        std::cout << "frames=60 gpu_copies=60 bridge_readbacks=0 encoders=1 keyed_timeouts=1\n";
    }
}

int wmain(int argc, wchar_t** argv)
{
    if (argc != 3) return 2;
    try
    {
        const auto runtime = fs::absolute(argv[1]);
        Check(SetDefaultDllDirectories(LOAD_LIBRARY_SEARCH_SYSTEM32 | LOAD_LIBRARY_SEARCH_APPLICATION_DIR) != 0,
            "restrict DLL search");
        const auto module = LoadLibraryExW((runtime / "obs.dll").c_str(), nullptr,
            LOAD_LIBRARY_SEARCH_DLL_LOAD_DIR | LOAD_LIBRARY_SEARCH_SYSTEM32);
        Check(module != nullptr, "load pinned libobs");
        Obs obs{module};
        const auto config = Utf8(runtime / "config");
        Check(obs.obs_startup("en-US", config.c_str(), nullptr), "start libobs");
        ObsSession shutdown{obs};
        const auto data = Utf8(runtime / "data") + "/";
        obs.obs_add_data_path(data.c_str());
        const auto renderer = Utf8(runtime / "libobs-d3d11.dll");
        obs_video_info video{};
        video.graphics_module = renderer.c_str();
        video.fps_num = 60;
        video.fps_den = 1;
        video.base_width = video.output_width = Width;
        video.base_height = video.output_height = Height;
        video.output_format = VIDEO_FORMAT_BGRA;
        video.colorspace = VIDEO_CS_709;
        video.range = VIDEO_RANGE_FULL;
        Check(obs.obs_reset_video(&video) == OBS_VIDEO_SUCCESS, "start libobs D3D11 renderer");
        Run(obs, fs::absolute(argv[2]));
        return 0;
    }
    catch (const std::exception& e) { std::cerr << e.what() << '\n'; return 1; }
}
