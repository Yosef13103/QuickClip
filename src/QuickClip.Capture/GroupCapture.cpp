#include "GroupCapture.h"
#include "DiscordDwmHost.h"
#include "DiscordPlaceholder.h"

#include <d3d11_4.h>
#include <d3dcompiler.h>
#include <dxgi1_4.h>
#include <wrl/client.h>
#include <windows.graphics.capture.interop.h>
#include <windows.graphics.directx.direct3d11.interop.h>
#include <winrt/Windows.Foundation.h>
#include <winrt/Windows.Graphics.Capture.h>
#include <winrt/Windows.Graphics.DirectX.Direct3D11.h>
extern "C" {
#include <libavutil/hwcontext.h>
#include <libavutil/hwcontext_d3d11va.h>
#include <libavutil/mem.h>
}
#include <algorithm>
#include <array>
#include <atomic>
#include <cmath>
#include <memory>
#include <stdexcept>
#include <string>

using Microsoft::WRL::ComPtr;
namespace wg = winrt::Windows::Graphics;
namespace wc = winrt::Windows::Graphics::Capture;
namespace wd = winrt::Windows::Graphics::DirectX::Direct3D11;
using winrt::check_hresult;

namespace qc {
namespace {
constexpr int MaxOutputSurfaces = 16;
constexpr int SourcePoolBuffers = 2;
constexpr int64_t CaptureRetryDelay = 10000000; // 1 second.
using Flags = std::shared_ptr<std::atomic_bool>;

struct Pool {
    ComPtr<ID3D11Device> device;
    int width = 0, height = 0, allocated = 0;
};
AVBufferRef* Surface(void* opaque, size_t)
{
    auto& p = *static_cast<Pool*>(opaque);
    if (p.allocated >= MaxOutputSurfaces) return nullptr;
    auto* descriptor = static_cast<AVD3D11FrameDescriptor*>(av_mallocz(sizeof(AVD3D11FrameDescriptor)));
    if (!descriptor) return nullptr;
    D3D11_TEXTURE2D_DESC d{};
    d.Width = p.width; d.Height = p.height;
    d.MipLevels = d.ArraySize = d.SampleDesc.Count = 1;
    d.Format = DXGI_FORMAT_NV12;
    d.Usage = D3D11_USAGE_DEFAULT;
    d.BindFlags = D3D11_BIND_RENDER_TARGET;
    if (FAILED(p.device->CreateTexture2D(&d, nullptr, &descriptor->texture))) {
        av_free(descriptor); return nullptr;
    }
    auto* ref = av_buffer_create(reinterpret_cast<uint8_t*>(descriptor), sizeof(*descriptor),
        [](void*, uint8_t* bytes) {
            auto* ptr = reinterpret_cast<AVD3D11FrameDescriptor*>(bytes);
            ptr->texture->Release();
            av_free(ptr);
        }, nullptr, 0);
    if (!ref) { descriptor->texture->Release(); av_free(descriptor); return nullptr; }
    ++p.allocated;
    return ref;
}

struct Source {
    QcGameWindow identity{};
    uint64_t slotId = 0;
    HANDLE process = nullptr;
    std::unique_ptr<DiscordDwmHost> mirror;
    wc::GraphicsCaptureItem item{nullptr};
    wc::Direct3D11CaptureFramePool pool{nullptr};
    wc::GraphicsCaptureSession session{nullptr};
    wg::SizeInt32 size{};
    wg::SizeInt32 renderedSize{};
    ComPtr<ID3D11Texture2D> owned;
    ComPtr<ID3D11ShaderResourceView> view;
    Flags closed;
    winrt::event_token closedToken{};
    bool subscribed = false, wasDrawable = false;
    int64_t retryAt = 0;
    DiscordFrameState frame;
    void CloseCapture() noexcept
    {
        if (subscribed && item) item.Closed(closedToken);
        try { if (session) session.Close(); } catch (const winrt::hresult_error&) {}
        try { if (pool) pool.Close(); } catch (const winrt::hresult_error&) {}
        subscribed = false;
        session = nullptr;
        pool = nullptr;
        item = nullptr;
        closed.reset();
        size = {};
        renderedSize = {};
        view.Reset();
        owned.Reset();
        mirror.reset(); // WGC must close before the cloaked HWND is destroyed.
    }
    ~Source()
    {
        CloseCapture();
        if (process) CloseHandle(process);
    }
    void Hide(int64_t now)
    {
        if (wasDrawable) {
            frame.Invalidate(now);
            CloseCapture();
            retryAt = 0;
        }
        wasDrawable = false;
    }
    // Sources exist only for identities validated at the API boundary; a known
    // window entering HTML fullscreen (frameless) stays the same source.
    bool Valid() const { return DiscordOwnerCurrent(identity, process) && DiscordWindowRetainable(identity.handle); }
    bool DisplayCurrent() const { return DiscordDisplayCurrent(identity); }
    int64_t Pixels() const
    {
        const auto poolPixels = static_cast<int64_t>(size.Width) * size.Height;
        return mirror ? std::max(poolPixels, mirror->Pixels()) : poolPixels;
    }
};

int64_t Qpc100ns()
{
    static const auto ticks = [] {
        LARGE_INTEGER frequency{};
        QueryPerformanceFrequency(&frequency);
        return frequency.QuadPart;
    }();
    LARGE_INTEGER q{};
    QueryPerformanceCounter(&q);
    return q.QuadPart / ticks * 10000000 + q.QuadPart % ticks * 10000000 / ticks;
}

void Verify(bool condition, const char* message)
{
    if (!condition) throw std::runtime_error(message);
}
} // namespace

struct GroupCapture::Impl {
    ComPtr<ID3D11Device> device;
    ComPtr<ID3D11DeviceContext> context;
    ComPtr<ID3D11Multithread> multithread;
    ComPtr<ID3D11VideoDevice> videoDevice;
    ComPtr<ID3D11VideoContext1> videoContext;
    ComPtr<ID3D11VideoProcessorEnumerator> videoEnumerator;
    ComPtr<ID3D11VideoProcessor> processor;
    ComPtr<ID3D11VideoProcessorInputView> canvasInput;
    ComPtr<ID3D11Texture2D> canvas;
    ComPtr<ID3D11RenderTargetView> canvasView;
    ComPtr<ID3D11VertexShader> vertex;
    ComPtr<ID3D11PixelShader> pixel;
    ComPtr<ID3D11SamplerState> sampler;
    wd::IDirect3DDevice winrtDevice{nullptr};
    winrt::com_ptr<IGraphicsCaptureItemInterop> interop;
    AVBufferRef* frames = nullptr;
    int width = 0, height = 0;
    bool cloakedSources = false, allowWide = false;
    int mainWidth = DiscordMainWidthDefault, mainSlot = -1;
    uint64_t lastSlotId = 0;
    int placeholderWidth = 0, placeholderHeight = 0;
    ComPtr<ID3D11ShaderResourceView> placeholder;
    std::array<std::pair<ID3D11Texture2D*, ComPtr<ID3D11VideoProcessorOutputView>>, MaxOutputSurfaces> outputs{};
    std::vector<std::unique_ptr<Source>> sources;

    ~Impl() { sources.clear(); av_buffer_unref(&frames); }

    void Open(AVBufferRef* hwDevice, int w, int h, const DiscordOptions& options)
    {
        Verify(hwDevice && w >= 64 && h >= 64 && w <= DiscordMaxDimension && h <= DiscordMaxDimension &&
            w * h <= DiscordCanvasPixelBudget && !(w & 7) && !(h & 1), "Invalid fixed companion canvas");
        Verify(wc::GraphicsCaptureSession::IsSupported(), "Windows Graphics Capture unsupported");
        auto* data = reinterpret_cast<AVHWDeviceContext*>(hwDevice->data);
        auto* d3d = reinterpret_cast<AVD3D11VADeviceContext*>(data->hwctx);
        device = d3d->device; context = d3d->device_context;
        Verify(device && context, "Companion GPU device unavailable");
        if (SUCCEEDED(context->QueryInterface(IID_PPV_ARGS(&multithread))))
            multithread->SetMultithreadProtected(TRUE);
        ComPtr<IDXGIDevice> dxgi;
        check_hresult(device.As(&dxgi));
        winrt::com_ptr<IInspectable> inspect;
        check_hresult(CreateDirect3D11DeviceFromDXGIDevice(dxgi.Get(), inspect.put()));
        winrtDevice = inspect.as<wd::IDirect3DDevice>();
        interop = winrt::get_activation_factory<wc::GraphicsCaptureItem, IGraphicsCaptureItemInterop>();
        width=w; height=h;
        allowWide = options.allowWide;
        mainWidth = options.mainWidth;
        if (auto image = ReadDiscordPlaceholder(options.imagePath); !image.bgra.empty()) {
            try { UploadPlaceholder(image.bgra.data(), image.width, image.height); }
            catch (const winrt::hresult_error&) {}
        }
        if (!placeholder)
            MakePlaceholderGraphic();
        static const char shader[] = R"(
Texture2D<float4> img : register(t0);
SamplerState linearSampler : register(s0);
struct V { float4 pos:SV_Position; float2 uv:TEXCOORD0; };
V VS(uint id:SV_VertexID) {
 V v; v.uv=float2((id<<1)&2,id&2); v.pos=float4(v.uv*float2(2,-2)+float2(-1,1),0,1); return v;
}
float4 PS(V v):SV_Target { return float4(img.Sample(linearSampler,v.uv).rgb,1); }
)";
        ComPtr<ID3DBlob> vs,ps;
        check_hresult(D3DCompile(shader,sizeof shader-1,nullptr,nullptr,nullptr,"VS","vs_4_0",0,0,&vs,nullptr));
        check_hresult(D3DCompile(shader,sizeof shader-1,nullptr,nullptr,nullptr,"PS","ps_4_0",0,0,&ps,nullptr));
        check_hresult(device->CreateVertexShader(vs->GetBufferPointer(),vs->GetBufferSize(),nullptr,&vertex));
        check_hresult(device->CreatePixelShader(ps->GetBufferPointer(),ps->GetBufferSize(),nullptr,&pixel));
        D3D11_SAMPLER_DESC samplerDesc{};
        samplerDesc.Filter=D3D11_FILTER_MIN_MAG_MIP_LINEAR;
        samplerDesc.AddressU=samplerDesc.AddressV=samplerDesc.AddressW=D3D11_TEXTURE_ADDRESS_CLAMP;
        samplerDesc.MaxLOD=D3D11_FLOAT32_MAX;
        check_hresult(device->CreateSamplerState(&samplerDesc,&sampler));
        D3D11_TEXTURE2D_DESC tex{};
        tex.Width=w; tex.Height=h; tex.MipLevels=tex.ArraySize=tex.SampleDesc.Count=1;
        tex.Format=DXGI_FORMAT_B8G8R8A8_UNORM; tex.BindFlags=D3D11_BIND_RENDER_TARGET;
        check_hresult(device->CreateTexture2D(&tex,nullptr,&canvas));
        check_hresult(device->CreateRenderTargetView(canvas.Get(),nullptr,&canvasView));
        check_hresult(device.As(&videoDevice));
        check_hresult(context.As(&videoContext));
        D3D11_VIDEO_PROCESSOR_CONTENT_DESC desc{};
        desc.InputFrameFormat=D3D11_VIDEO_FRAME_FORMAT_PROGRESSIVE;
        desc.InputWidth=w; desc.InputHeight=h; desc.OutputWidth=w; desc.OutputHeight=h;
        desc.InputFrameRate=desc.OutputFrameRate={60,1};desc.Usage=D3D11_VIDEO_USAGE_PLAYBACK_NORMAL;
        check_hresult(videoDevice->CreateVideoProcessorEnumerator(&desc,&videoEnumerator));
        check_hresult(videoDevice->CreateVideoProcessor(videoEnumerator.Get(),0,&processor));
        videoContext->VideoProcessorSetStreamColorSpace1(processor.Get(),0,DXGI_COLOR_SPACE_RGB_FULL_G22_NONE_P709);
        videoContext->VideoProcessorSetOutputColorSpace1(processor.Get(),DXGI_COLOR_SPACE_YCBCR_STUDIO_G22_LEFT_P709);
        videoContext->VideoProcessorSetStreamAutoProcessingMode(processor.Get(),0,FALSE);
        RECT rect{0,0,w,h};
        videoContext->VideoProcessorSetOutputTargetRect(processor.Get(),TRUE,&rect);
        videoContext->VideoProcessorSetStreamSourceRect(processor.Get(),0,TRUE,&rect);
        videoContext->VideoProcessorSetStreamDestRect(processor.Get(),0,TRUE,&rect);
        D3D11_VIDEO_PROCESSOR_INPUT_VIEW_DESC iv{};
        iv.ViewDimension=D3D11_VPIV_DIMENSION_TEXTURE2D;
        check_hresult(videoDevice->CreateVideoProcessorInputView(canvas.Get(),videoEnumerator.Get(),&iv,&canvasInput));
        frames = av_hwframe_ctx_alloc(hwDevice);
        Verify(frames!=nullptr,"Companion hardware frame pool allocation failed");
        auto* f=reinterpret_cast<AVHWFramesContext*>(frames->data);
        f->format=AV_PIX_FMT_D3D11;f->sw_format=AV_PIX_FMT_NV12;f->width=w;f->height=h;
        auto pool=std::make_unique<Pool>();pool->device=device;pool->width=w;pool->height=h;
        f->pool=av_buffer_pool_init2(sizeof(AVD3D11FrameDescriptor),pool.get(),Surface,
            [](void* ptr){ delete static_cast<Pool*>(ptr); });
        Verify(f->pool!=nullptr,"Companion hardware frame buffer pool allocation failed");
        pool.release();
        static_cast<AVD3D11VAFramesContext*>(f->hwctx)->BindFlags=D3D11_BIND_RENDER_TARGET;
        Verify(av_hwframe_ctx_init(frames)>=0,"Companion hardware frames unavailable");
    }

    void UploadPlaceholder(const void* pixels, int w, int h)
    {
        D3D11_TEXTURE2D_DESC desc{};
        desc.Width = w; desc.Height = h;
        desc.MipLevels = desc.ArraySize = desc.SampleDesc.Count = 1;
        desc.Format = DXGI_FORMAT_B8G8R8A8_UNORM;
        desc.Usage = D3D11_USAGE_IMMUTABLE;
        desc.BindFlags = D3D11_BIND_SHADER_RESOURCE;
        D3D11_SUBRESOURCE_DATA input{pixels, static_cast<UINT>(w * 4), 0};
        ComPtr<ID3D11Texture2D> texture;
        check_hresult(device->CreateTexture2D(&desc, &input, &texture));
        check_hresult(device->CreateShaderResourceView(texture.Get(), nullptr, &placeholder));
        placeholderWidth = w;
        placeholderHeight = h;
    }

    void MakePlaceholderGraphic()
    {
        constexpr int w = 768, h = 256;
        struct TextSurface {
            HDC dc = CreateCompatibleDC(nullptr);
            HBITMAP bitmap = nullptr;
            HFONT font = nullptr;
            ~TextSurface()
            {
                if (dc) DeleteDC(dc);
                if (bitmap) DeleteObject(bitmap);
                if (font) DeleteObject(font);
            }
        } text;
        Verify(text.dc != nullptr, "Discord placeholder text surface unavailable");
        BITMAPINFO info{};
        info.bmiHeader.biSize = sizeof(info.bmiHeader);
        info.bmiHeader.biWidth = w;
        info.bmiHeader.biHeight = -h;
        info.bmiHeader.biPlanes = 1;
        info.bmiHeader.biBitCount = 32;
        info.bmiHeader.biCompression = BI_RGB;
        void* pixels = nullptr;
        text.bitmap = CreateDIBSection(text.dc, &info, DIB_RGB_COLORS, &pixels, nullptr, 0);
        text.font = CreateFontW(-30, 0, 0, 0, FW_SEMIBOLD, FALSE, FALSE, FALSE, DEFAULT_CHARSET,
            OUT_DEFAULT_PRECIS, CLIP_DEFAULT_PRECIS, ANTIALIASED_QUALITY, DEFAULT_PITCH, L"Segoe UI");
        Verify(text.bitmap && pixels && text.font, "Discord placeholder text could not be created");
        SelectObject(text.dc, text.bitmap);
        SelectObject(text.dc, text.font);
        PatBlt(text.dc, 0, 0, w, h, BLACKNESS);
        SetDCPenColor(text.dc, RGB(70, 73, 112));
        SetDCBrushColor(text.dc, RGB(27, 29, 47));
        SelectObject(text.dc, GetStockObject(DC_PEN));
        SelectObject(text.dc, GetStockObject(DC_BRUSH));
        RoundRect(text.dc, 148, 65, 620, 191, 32, 32);
        SetDCPenColor(text.dc, RGB(144, 150, 255));
        SetDCBrushColor(text.dc, RGB(144, 150, 255));
        RoundRect(text.dc, 346, 96, 422, 102, 6, 6);
        SetBkMode(text.dc, TRANSPARENT);
        SetTextColor(text.dc, RGB(242, 243, 255));
        RECT bounds{148, 106, 620, 169};
        Verify(DrawTextW(text.dc, L"Discord is Minimized", -1, &bounds, DT_CENTER | DT_VCENTER | DT_SINGLELINE) > 0 &&
            GdiFlush(), "Discord placeholder text could not be rendered");
        UploadPlaceholder(pixels, w, h);
    }

    static bool FitsBudget(wg::SizeInt32 size, int64_t budget)
    {
        return DiscordSourceFitsBudget(size.Width, size.Height, budget);
    }

    void OpenSource(Source& s, int64_t budget, int64_t startupGrant)
    {
        HWND captureWindow = s.identity.handle;
        if (cloakedSources) {
            RECT rect{};
            Verify(GetWindowRect(captureWindow, &rect) &&
                FitsBudget({rect.right - rect.left, rect.bottom - rect.top}, budget),
                "Discord mirror source exceeds capture budget");
            s.mirror = std::make_unique<DiscordDwmHost>();
            std::string error;
            Verify(s.mirror->Open(s.identity, rect.right - rect.left, rect.bottom - rect.top, error, budget),
                "Discord mirror source could not be opened");
            captureWindow = s.mirror->CaptureTarget().handle;
        }
        check_hresult(interop->CreateForWindow(captureWindow, winrt::guid_of<wc::GraphicsCaptureItem>(), winrt::put_abi(s.item)));
        s.size = s.item.Size();
        Verify(FitsBudget(s.size, budget), "Discord WGC source exceeds capture budget");
        s.closed = std::make_shared<std::atomic_bool>(false);
        s.closedToken = s.item.Closed([closed = s.closed](auto const&, auto const&) { closed->store(true); });
        s.subscribed = true;
        s.pool = wc::Direct3D11CaptureFramePool::CreateFreeThreaded(winrtDevice,
            wg::DirectX::DirectXPixelFormat::B8G8R8A8UIntNormalized, SourcePoolBuffers, s.size);
        s.session = s.pool.CreateCaptureSession(s.item);
        s.session.IsCursorCaptureEnabled(false);
        Verify(s.Valid() && DiscordWindowDrawable(s.identity.handle), "Discord source changed before WGC startup");
        Verify(!startupGrant || DiscordGrantCurrent(startupGrant), "Discord startup authorization expired");
        s.frame.Invalidate(Qpc100ns());
        s.session.StartCapture();
    }

    void Update(const std::vector<QcGameWindow>& targets, HWND main)
    {
        // Authorization was verified at the API boundary. Release removed pools
        // before allocating any new ones, including on a full group replacement.
        std::vector<std::unique_ptr<Source>> next;
        next.reserve(targets.size());
        mainSlot = -1;
        for (const auto& target : targets) {
            if (target.handle == main) mainSlot = static_cast<int>(next.size());
            auto existing = std::find_if(sources.begin(), sources.end(), [&](const auto& s) {
                return s && SameDiscordOwner(s->identity, target);
            });
            if (existing != sources.end()) {
                (*existing)->identity.monitor = target.monitor; // reauthorized display binding
                next.push_back(std::move(*existing));
            } else {
                auto source = std::make_unique<Source>();
                source->identity = target;
                source->slotId = ++lastSlotId;
                source->process = OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION | SYNCHRONIZE, FALSE, target.process);
                next.push_back(std::move(source));
            }
        }
        sources = std::move(next);
    }

    void ReadSource(Source& s, int64_t now, int64_t budget, int64_t startupGrant)
    {
        if (!s.pool) {
            if (now < s.retryAt) return;
            OpenSource(s, budget, startupGrant);
        }
        Verify(!s.closed->load(), "Discord WGC source closed");
        if (s.mirror) {
            std::string error;
            Verify(s.mirror->Refresh(error, budget), "Discord mirror source unavailable");
        }
        for (int drain = 0; drain < SourcePoolBuffers; ++drain) {
            auto incoming = s.pool.TryGetNextFrame();
            if (!incoming) break;
            const auto timestamp = incoming.SystemRelativeTime().count();
            if (!s.frame.CanAccept(timestamp, Qpc100ns())) continue;
            const auto size = incoming.ContentSize();
            Verify(FitsBudget(size, budget), "Discord WGC source exceeds capture budget");
            if (size.Width != s.size.Width || size.Height != s.size.Height) {
                incoming.Close();
                s.frame.BeginResize(Qpc100ns());
                s.pool.Recreate(winrtDevice, wg::DirectX::DirectXPixelFormat::B8G8R8A8UIntNormalized, SourcePoolBuffers, size);
                s.size = size;
                return;
            }
            auto surface = incoming.Surface().as<::Windows::Graphics::DirectX::Direct3D11::IDirect3DDxgiInterfaceAccess>();
            ComPtr<ID3D11Texture2D> texture;
            check_hresult(surface->GetInterface(IID_PPV_ARGS(&texture)));
            D3D11_TEXTURE2D_DESC td{};
            texture->GetDesc(&td);
            if (td.Width < static_cast<UINT>(size.Width) || td.Height < static_cast<UINT>(size.Height)) continue;
            if (!s.owned || s.renderedSize.Width != size.Width || s.renderedSize.Height != size.Height) {
                D3D11_TEXTURE2D_DESC desc{};
                desc.Width = size.Width; desc.Height = size.Height;
                desc.MipLevels = desc.ArraySize = desc.SampleDesc.Count = 1;
                desc.Format = DXGI_FORMAT_B8G8R8A8_UNORM;
                desc.BindFlags = D3D11_BIND_SHADER_RESOURCE;
                ComPtr<ID3D11Texture2D> replacement;
                ComPtr<ID3D11ShaderResourceView> view;
                check_hresult(device->CreateTexture2D(&desc, nullptr, &replacement));
                check_hresult(device->CreateShaderResourceView(replacement.Get(), nullptr, &view));
                s.owned = std::move(replacement);
                s.view = std::move(view);
                s.renderedSize = size;
            }
            D3D11_BOX box{0, 0, 0, static_cast<UINT>(size.Width), static_cast<UINT>(size.Height), 1};
            context->CopySubresourceRegion(s.owned.Get(), 0, 0, 0, 0, texture.Get(), 0, &box);
            s.frame.Accept(timestamp);
        }
    }

    int ReadSources(int64_t now, int64_t startupGrant, bool& anyVisible)
    {
        int mask = 0;
        int64_t used = 0;
        for (const auto& s : sources) used += s->Pixels();
        for (size_t i = 0; i < sources.size(); ++i) {
            auto& s = *sources[i];
            const auto previousPixels = s.Pixels();
            const auto budget = DiscordSourcePixelBudget - used + previousPixels;
            const bool current = s.Valid();
            if (!current || !DiscordWindowDrawable(s.identity.handle)) {
                s.Hide(now);
            } else if (!s.DisplayCurrent()) {
                // Moved off its authorized display. Keep the session and canvas, read
                // nothing new, and keep only the last authorized frame for its normal
                // lifetime. Frames from this interval stay rejected after rebinding.
                s.frame.BeginResize(now);
                if (s.wasDrawable && s.pool && !s.closed->load() && s.frame.Drawable(now))
                    mask |= 1 << i;
            } else {
                s.wasDrawable = true;
                try {
                    ReadSource(s, now, budget, startupGrant);
                } catch (const winrt::hresult_error&) {
                    s.CloseCapture();
                } catch (const std::runtime_error&) {
                    s.CloseCapture();
                }
                // It may have moved while frames were drained; their origin is unknown.
                if (!s.DisplayCurrent()) s.frame.Invalidate(Qpc100ns());
                if (!s.pool && now >= s.retryAt) {
                    s.frame.Invalidate(now);
                    s.retryAt = now + CaptureRetryDelay;
                }
                if (s.pool && !s.closed->load() && s.frame.Drawable(now))
                    mask |= 1 << i;
            }
            used += s.Pixels() - previousPixels;
        }
        // An authorized session may temporarily have no surviving HWNDs. Draw only
        // the placeholder until a fresh group arrives or managed authorization expires;
        // never convert a stale window into a new capture target.
        // Opening or resizing another source can take time. Recheck every
        // candidate just before planning the frame and discard newly hidden sources.
        const auto renderNow = Qpc100ns();
        for (size_t i = 0; i < sources.size(); ++i) {
            auto& source = *sources[i];
            if (!source.Valid() || !DiscordWindowDrawable(source.identity.handle)) source.Hide(renderNow);
            else anyVisible = true;
            if (!source.wasDrawable || !source.frame.Drawable(renderNow) || !source.view || source.closed->load())
                mask &= ~(1 << i);
        }
        return mask;
    }

    void Draw(DiscordViewport fit, ID3D11ShaderResourceView* view)
    {
        const D3D11_VIEWPORT viewport{fit.x, fit.y, fit.width, fit.height, 0, 1};
        context->RSSetViewports(1, &viewport);
        context->PSSetShaderResources(0, 1, &view);
        context->Draw(3, 0);
    }

    ID3D11VideoProcessorOutputView* OutputView(ID3D11Texture2D* surface)
    {
        for (auto& [texture, view] : outputs) {
            if (texture == surface) return view.Get();
            if (texture) continue;
            D3D11_VIDEO_PROCESSOR_OUTPUT_VIEW_DESC desc{};
            desc.ViewDimension = D3D11_VPOV_DIMENSION_TEXTURE2D;
            check_hresult(videoDevice->CreateVideoProcessorOutputView(surface, videoEnumerator.Get(), &desc, &view));
            texture = surface;
            return view.Get();
        }
        throw std::runtime_error("Discord output surface budget exhausted");
    }

    void Render(AVFrame* frame, DiscordFrameLayout& layout, int64_t startupGrant)
    {
        bool anyVisible = false;
        const int mask = ReadSources(Qpc100ns(), startupGrant, anyVisible);
        const auto emptyFrame = PlanDiscordEmptyFrame(startupGrant != 0, anyVisible);
        if (!mask && emptyFrame == DiscordEmptyFrame::Wait) return;
        const auto plan = PlanDiscordLayout(width, height, allowWide, mainWidth, mainSlot, mask);
        layout.status.drawableMask = plan.displayedMask;
        layout.status.drawableCount = plan.count;
        layout.status.mainDrawable = plan.main;
        layout.status.wide = plan.wide;
        layout.status.width = width;
        layout.status.height = height;
        layout.status.placeholder = !mask && emptyFrame == DiscordEmptyFrame::Placeholder;
        layout.type = !mask && emptyFrame == DiscordEmptyFrame::Transition ? DiscordLayoutType::Transition : plan.type;
        layout.crop = {static_cast<float>(plan.area.left), static_cast<float>(plan.area.top),
            static_cast<float>(plan.area.right - plan.area.left), static_cast<float>(plan.area.bottom - plan.area.top)};
        const float black[4] = {0, 0, 0, 1};
        context->ClearRenderTargetView(canvasView.Get(), black);
        context->OMSetRenderTargets(1, canvasView.GetAddressOf(), nullptr);
        context->IASetPrimitiveTopology(D3D11_PRIMITIVE_TOPOLOGY_TRIANGLELIST);
        context->VSSetShader(vertex.Get(), nullptr, 0);
        context->PSSetShader(pixel.Get(), nullptr, 0);
        context->PSSetSamplers(0, 1, sampler.GetAddressOf());
        if (layout.status.placeholder) Draw(FitDiscordSource(plan.area, placeholderWidth, placeholderHeight), placeholder.Get());
        for (size_t i = 0; i < sources.size(); ++i) {
            const auto& source = *sources[i];
            auto& slot = layout.slots[i];
            slot = {source.slotId, source.renderedSize.Width, source.renderedSize.Height, static_cast<int>(i) == mainSlot,
                (mask & (1 << i)) != 0, (plan.displayedMask & (1 << i)) != 0};
            if (slot.displayed) {
                slot.tile = plan.tiles[i];
                slot.fitted = FitDiscordSource(slot.tile, slot.width, slot.height);
                Draw(slot.fitted, source.view.Get());
                if (plan.type == DiscordLayoutType::Main) layout.crop = slot.fitted;
            }
        }
        ID3D11ShaderResourceView* empty = nullptr;
        context->PSSetShaderResources(0, 1, &empty);
        context->OMSetRenderTargets(0, nullptr, nullptr);
        Verify(av_hwframe_get_buffer(frames, frame, 0) >= 0, "Discord frame allocation failed");
        auto* output = OutputView(reinterpret_cast<ID3D11Texture2D*>(frame->data[0]));
        D3D11_VIDEO_PROCESSOR_STREAM stream{};
        stream.Enable = TRUE;
        stream.pInputSurface = canvasInput.Get();
        check_hresult(videoContext->VideoProcessorBlt(processor.Get(), output, 0, 1, &stream));
    }

};

void ClearWinrtFactoryCache() noexcept { winrt::clear_factory_cache(); }

bool ProbeWindowItemRefusal(HWND window) noexcept
{
    try {
        auto interop = winrt::get_activation_factory<wc::GraphicsCaptureItem, IGraphicsCaptureItemInterop>();
        wc::GraphicsCaptureItem item{nullptr};
        const HRESULT hr = interop->CreateForWindow(window, winrt::guid_of<wc::GraphicsCaptureItem>(), winrt::put_abi(item));
        return WindowItemRefusal(hr);
    } catch (...) {
        // Activation, allocation or apartment failures are not a window refusal.
        return false;
    }
}

GroupCapture::GroupCapture(): impl_(std::make_unique<Impl>()) {}
GroupCapture::~GroupCapture() = default;
void GroupCapture::Close() { impl_.reset(); }
bool GroupCapture::Open(AVBufferRef* device,int w,int h,const DiscordOptions& options,std::string& error,bool cloakedSources)
{
    try { impl_->Open(device,w,h,options);impl_->cloakedSources=cloakedSources;return true; }
    catch(const winrt::hresult_error&) { error="Companion GPU or Windows capture initialization failed"; }
    catch(const std::exception& ex) { error=ex.what(); }
    return false;
}
bool GroupCapture::Update(const std::vector<QcGameWindow>& targets,HWND main,std::string& error)
{
    try { impl_->Update(targets,main);return true; }
    catch(const winrt::hresult_error&) { error="Companion window capture was denied or closed"; }
    catch(const std::exception& ex) { error=ex.what(); }
    return false;
}
bool GroupCapture::Render(AVFrame* frame,DiscordFrameLayout& layout,std::string& error,int64_t startupGrant)
{
    try { impl_->Render(frame,layout,startupGrant);return true; }
    catch(const winrt::hresult_error&) { error="Companion GPU frame processing failed"; }
    catch(const std::exception& ex) { error=ex.what(); }
    return false;
}
AVBufferRef* GroupCapture::Frames() const { return impl_->frames; }
}
