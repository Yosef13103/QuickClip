#include "CameraOverlay.h"

#include <d3dcompiler.h>
#include <algorithm>
#include <array>
#include <cmath>
#include <limits>
extern "C" {
#include <libavutil/hwcontext_d3d11va.h>
}

using Microsoft::WRL::ComPtr;

namespace qc
{
    namespace
    {
        struct DeviceLock
        {
            AVD3D11VADeviceContext* device;
            explicit DeviceLock(AVD3D11VADeviceContext* d) : device(d) { d->lock(d->lock_ctx); }
            ~DeviceLock() { device->unlock(device->lock_ctx); }
        };

        struct CameraPlacement
        {
            D3D11_VIEWPORT view;
            float scaleX, scaleY, offsetX, offsetY;
        };

        CameraPlacement Place(CameraArea area, const QcCameraLayout& layout, int cameraWidth, int cameraHeight)
        {
            const float left = area.x + area.width * layout.x;
            const float top = area.y + area.height * layout.y;
            const float width = std::min(area.width * layout.width, area.x + area.width - left);
            const float height = std::min(area.height * layout.height, area.y + area.height - top);
            const float aspect = static_cast<float>(cameraWidth) / cameraHeight;
            CameraPlacement placement{{left, top, width, height, 0, 1}, 1, 1, 0, 0};
            auto& view = placement.view;
            if (layout.crop)
            {
                placement.scaleX = std::min(1.f, width / (height * aspect));
                placement.scaleY = std::min(1.f, height * aspect / width);
                placement.offsetX = (1 - placement.scaleX) / 2;
                placement.offsetY = (1 - placement.scaleY) / 2;
            }
            else
            {
                view.Width = std::min(width, height * aspect);
                view.Height = std::min(height, width / aspect);
                view.TopLeftX += (width - view.Width) / 2;
                view.TopLeftY += (height - view.Height) / 2;
            }
            if (layout.mirror)
            {
                placement.offsetX += placement.scaleX;
                placement.scaleX *= -1;
            }
            return placement;
        }

        constexpr char Shader[] = R"(
Texture2D<float4> Camera : register(t0);
SamplerState LinearClamp : register(s0);
cbuffer Coordinates : register(b0) { float2 scale; float2 offset; };
struct Vertex { float4 position : SV_Position; float2 uv : TEXCOORD0; };
Vertex VS(uint id : SV_VertexID)
{
    Vertex v;
    v.uv = float2((id << 1) & 2, id & 2);
    v.position = float4(v.uv * float2(2, -2) + float2(-1, 1), 0, 1);
    return v;
}
float4 PS(Vertex v) : SV_Target { return float4(Camera.Sample(LinearClamp, v.uv * scale + offset).rgb, 1); }
)";
    }

    CameraOverlay::~CameraOverlay() { Close(); }

    void CameraOverlay::ClearSample()
    {
        view_.Reset();
        texture_.Reset();
        scratchTarget_.Reset();
        scratch_.Reset();
        width_ = height_ = 0;
        uploadedUs_ = -1;
    }

    void CameraOverlay::Close()
    {
        ClearSample();
        coordinates_.Reset();
        sampler_.Reset();
        pixel_.Reset();
        vertex_.Reset();
        drawState_.Reset();
        device_.Reset();
        available_ = false;
    }

    bool CameraOverlay::Open(ID3D11Device* device)
    {
        if (device_.Get() == device) return available_;
        Close();
        device_ = device;
        ComPtr<ID3DBlob> vertex, pixel;
        ComPtr<ID3D11Device1> device1;
        const auto featureLevel = device->GetFeatureLevel();
        D3D11_SAMPLER_DESC sampler{};
        sampler.Filter = D3D11_FILTER_MIN_MAG_MIP_LINEAR;
        sampler.AddressU = sampler.AddressV = sampler.AddressW = D3D11_TEXTURE_ADDRESS_CLAMP;
        sampler.ComparisonFunc = D3D11_COMPARISON_NEVER;
        sampler.MaxLOD = D3D11_FLOAT32_MAX;
        D3D11_BUFFER_DESC coordinates{};
        coordinates.ByteWidth = 4 * sizeof(float);
        coordinates.Usage = D3D11_USAGE_DEFAULT;
        coordinates.BindFlags = D3D11_BIND_CONSTANT_BUFFER;
        available_ =
            SUCCEEDED(device_.As(&device1)) &&
            SUCCEEDED(device1->CreateDeviceContextState(0, &featureLevel, 1, D3D11_SDK_VERSION,
                __uuidof(ID3D11Device), nullptr, &drawState_)) &&
            SUCCEEDED(D3DCompile(Shader, sizeof Shader - 1, nullptr, nullptr, nullptr, "VS", "vs_4_0", 0, 0, &vertex, nullptr)) &&
            SUCCEEDED(D3DCompile(Shader, sizeof Shader - 1, nullptr, nullptr, nullptr, "PS", "ps_4_0", 0, 0, &pixel, nullptr)) &&
            SUCCEEDED(device->CreateVertexShader(vertex->GetBufferPointer(), vertex->GetBufferSize(), nullptr, &vertex_)) &&
            SUCCEEDED(device->CreatePixelShader(pixel->GetBufferPointer(), pixel->GetBufferSize(), nullptr, &pixel_)) &&
            SUCCEEDED(device->CreateSamplerState(&sampler, &sampler_)) &&
            SUCCEEDED(device->CreateBuffer(&coordinates, nullptr, &coordinates_));
        return available_;
    }

    bool CameraOverlay::Upload(const CameraPixels& pixels, ID3D11DeviceContext* context)
    {
        if (pixels.width != width_ || pixels.height != height_)
        {
            ClearSample();
            D3D11_TEXTURE2D_DESC desc{};
            desc.Width = pixels.width;
            desc.Height = pixels.height;
            desc.MipLevels = desc.ArraySize = desc.SampleDesc.Count = 1;
            desc.Format = DXGI_FORMAT_B8G8R8A8_UNORM;
            desc.BindFlags = D3D11_BIND_SHADER_RESOURCE;
            if (FAILED(device_->CreateTexture2D(&desc, nullptr, &texture_)) ||
                FAILED(device_->CreateShaderResourceView(texture_.Get(), nullptr, &view_))) return false;
            width_ = pixels.width;
            height_ = pixels.height;
        }
        if (uploadedUs_ != pixels.timeUs)
        {
            context->UpdateSubresource(texture_.Get(), 0, nullptr, pixels.bgra.data(), width_ * 4, 0);
            uploadedUs_ = pixels.timeUs;
        }
        return true;
    }

    bool CameraOverlay::Draw(ID3D11Device* device, ID3D11DeviceContext* context, ID3D11RenderTargetView* target,
        CameraArea area, const CameraCapture::Frame& camera)
    {
        if (!camera.pixels)
        {
            ClearSample();
            return false;
        }
        if (!Open(device) || !Upload(*camera.pixels, context)) return false;
        const auto placement = Place(area, camera.layout, width_, height_);
        if (placement.view.Width < 1 || placement.view.Height < 1) return false;
        ComPtr<ID3D11DeviceContext1> context1;
        if (FAILED(context->QueryInterface(IID_PPV_ARGS(&context1)))) return false;
        // DDA's cursor can leave XOR blending, vertex input and other state bound.
        ComPtr<ID3DDeviceContextState> previous;
        context1->SwapDeviceContextState(drawState_.Get(), &previous);
        const float uv[]{placement.scaleX, placement.scaleY, placement.offsetX, placement.offsetY};
        context->UpdateSubresource(coordinates_.Get(), 0, nullptr, uv, 0, 0);
        context->OMSetRenderTargets(1, &target, nullptr);
        context->IASetPrimitiveTopology(D3D11_PRIMITIVE_TOPOLOGY_TRIANGLELIST);
        context->VSSetShader(vertex_.Get(), nullptr, 0);
        context->PSSetShader(pixel_.Get(), nullptr, 0);
        context->PSSetSamplers(0, 1, sampler_.GetAddressOf());
        context->PSSetConstantBuffers(0, 1, coordinates_.GetAddressOf());
        context->RSSetViewports(1, &placement.view);
        context->PSSetShaderResources(0, 1, view_.GetAddressOf());
        context->Draw(3, 0);
        ID3D11ShaderResourceView* empty = nullptr;
        context->PSSetShaderResources(0, 1, &empty);
        context->OMSetRenderTargets(0, nullptr, nullptr);
        context1->SwapDeviceContextState(previous.Get(), nullptr);
        return true;
    }

    bool CameraOverlay::Composite(ID3D11Device* device, ID3D11DeviceContext* context,
        ID3D11Texture2D* source, UINT inputSlice, ID3D11Texture2D* output, UINT outputSlice,
        const CameraCapture::Frame& camera)
    {
        if (!camera.pixels)
        {
            ClearSample();
            return false;
        }
        if (!Open(device) || !Upload(*camera.pixels, context)) return false;
        D3D11_TEXTURE2D_DESC desc{};
        output->GetDesc(&desc);
        ComPtr<ID3D11RenderTargetView> target;
        const bool useScratch = !(desc.BindFlags & D3D11_BIND_RENDER_TARGET);
        if (!useScratch && desc.ArraySize > 1)
        {
            D3D11_RENDER_TARGET_VIEW_DESC view{};
            view.Format = desc.Format;
            view.ViewDimension = D3D11_RTV_DIMENSION_TEXTURE2DARRAY;
            view.Texture2DArray = {0, outputSlice, 1};
            device->CreateRenderTargetView(output, &view, &target);
        }
        else if (!useScratch)
            device->CreateRenderTargetView(output, nullptr, &target);
        else
        {
            // DDA without its cursor can allocate encoder surfaces without a render-target bind.
            if (!scratchTarget_)
            {
                auto copy = desc;
                copy.ArraySize = copy.MipLevels = 1;
                copy.BindFlags = D3D11_BIND_RENDER_TARGET;
                copy.MiscFlags = 0;
                if (SUCCEEDED(device->CreateTexture2D(&copy, nullptr, scratch_.ReleaseAndGetAddressOf())))
                    device->CreateRenderTargetView(scratch_.Get(), nullptr, &scratchTarget_);
            }
            target = scratchTarget_;
        }
        if (!target) return false;
        const D3D11_BOX box{0, 0, 0, desc.Width, desc.Height, 1};
        auto* canvas = useScratch ? scratch_.Get() : output;
        const auto subresource = D3D11CalcSubresource(0, outputSlice, desc.MipLevels);
        D3D11_TEXTURE2D_DESC sourceDesc{};
        source->GetDesc(&sourceDesc);
        context->CopySubresourceRegion(canvas, useScratch ? 0 : subresource, 0, 0, 0, source,
            D3D11CalcSubresource(0, inputSlice, sourceDesc.MipLevels), &box);
        if (!Draw(device, context, target.Get(), {0, 0, static_cast<float>(desc.Width), static_cast<float>(desc.Height)}, camera))
            return false;
        if (useScratch) context->CopySubresourceRegion(output, subresource, 0, 0, 0, canvas, 0, &box);
        return true;
    }

    bool CameraOverlay::Apply(AVFrame* frame, const CameraCapture::Frame& camera)
    {
        if (!camera.pixels)
        {
            ClearSample();
            return false;
        }
        if (frame->format != AV_PIX_FMT_D3D11 || !frame->hw_frames_ctx) return false;
        const auto* input = reinterpret_cast<AVHWFramesContext*>(frame->hw_frames_ctx->data);
        if (input->sw_format != AV_PIX_FMT_BGRA || input->width != frame->width || input->height != frame->height) return false;
        auto* gpu = static_cast<AVD3D11VADeviceContext*>(input->device_ctx->hwctx);
        DeviceLock lock(gpu);
        auto* output = av_frame_alloc();
        if (!output) return false;
        bool composed = false;
        // AMF requires the incoming hardware frames context to match the encoder's.
        if (av_hwframe_get_buffer(frame->hw_frames_ctx, output, 0) >= 0 && av_frame_copy_props(output, frame) >= 0)
        {
            auto* texture = reinterpret_cast<ID3D11Texture2D*>(output->data[0]);
            auto* source = reinterpret_cast<ID3D11Texture2D*>(frame->data[0]);
            const auto inputSlice = static_cast<UINT>(reinterpret_cast<uintptr_t>(frame->data[1]));
            const auto outputSlice = static_cast<UINT>(reinterpret_cast<uintptr_t>(output->data[1]));
            if (Composite(gpu->device, gpu->device_context, source, inputSlice, texture, outputSlice, camera))
            {
                av_frame_unref(frame);
                av_frame_move_ref(frame, output);
                composed = true;
            }
        }
        av_frame_free(&output);
        return composed;
    }

    bool CameraOverlay::TestGeometry()
    {
        const CameraArea area{10, 20, 160, 120};
        QcCameraLayout layout{0.5f, 0.5f, 0.5f, 0.5f, 0, 0};
        if (!CameraCapture::ValidLayout(layout)) return false;
        const auto fit = Place(area, layout, 160, 90);
        if (fit.view.TopLeftX != 90 || fit.view.TopLeftY != 87.5f ||
            fit.view.Width != 80 || fit.view.Height != 45 || fit.scaleX != 1 || fit.scaleY != 1) return false;
        layout.crop = layout.mirror = 1;
        const auto crop = Place(area, layout, 160, 90);
        const auto close = [](float a, float b) { return std::abs(a - b) < 0.00001f; };
        if (crop.view.TopLeftX != 90 || crop.view.TopLeftY != 80 ||
            crop.view.Width != 80 || crop.view.Height != 60 || !close(crop.scaleX, -0.75f) ||
            !close(crop.offsetX, 0.875f) || crop.scaleY != 1 || crop.offsetY != 0) return false;
        layout.x = std::numeric_limits<float>::quiet_NaN();
        if (CameraCapture::ValidLayout(layout)) return false;
        layout.x = 0.75f;
        if (CameraCapture::ValidLayout(layout)) return false;
        layout.x = 0;
        layout.width = 0;
        return !CameraCapture::ValidLayout(layout);
    }

    int CameraOverlay::TestGpu()
    {
        constexpr UINT width = 8, height = 8;
        constexpr uint32_t blue = 0xff0000ff, red = 0xffff0000;
        ComPtr<ID3D11Device> device;
        ComPtr<ID3D11DeviceContext> context;
        if (FAILED(D3D11CreateDevice(nullptr, D3D_DRIVER_TYPE_WARP, nullptr, D3D11_CREATE_DEVICE_BGRA_SUPPORT,
            nullptr, 0, D3D11_SDK_VERSION, &device, nullptr, &context))) return -__LINE__;
        D3D11_TEXTURE2D_DESC desc{};
        desc.Width = width;
        desc.Height = height;
        desc.MipLevels = desc.ArraySize = desc.SampleDesc.Count = 1;
        desc.Format = DXGI_FORMAT_B8G8R8A8_UNORM;
        ComPtr<ID3D11Texture2D> base, output, renderTarget;
        if (FAILED(device->CreateTexture2D(&desc, nullptr, &base)) ||
            FAILED(device->CreateTexture2D(&desc, nullptr, &output))) return -__LINE__;
        desc.BindFlags = D3D11_BIND_RENDER_TARGET;
        if (FAILED(device->CreateTexture2D(&desc, nullptr, &renderTarget))) return -__LINE__;
        std::array<uint32_t, width * height> background;
        background.fill(blue);
        context->UpdateSubresource(base.Get(), 0, nullptr, background.data(), width * sizeof(uint32_t), 0);

        auto stagingDesc = desc;
        stagingDesc.BindFlags = 0;
        stagingDesc.Usage = D3D11_USAGE_STAGING;
        stagingDesc.CPUAccessFlags = D3D11_CPU_ACCESS_READ;
        ComPtr<ID3D11Texture2D> staging;
        if (FAILED(device->CreateTexture2D(&stagingDesc, nullptr, &staging))) return -__LINE__;
        const auto check = [&](ID3D11Texture2D* texture, uint32_t center, UINT x, UINT y) {
            // Only the synthetic WARP fixture is read back.
            context->CopyResource(staging.Get(), texture);
            D3D11_MAPPED_SUBRESOURCE mapped{};
            if (FAILED(context->Map(staging.Get(), 0, D3D11_MAP_READ, 0, &mapped))) return false;
            const auto* row = reinterpret_cast<const uint32_t*>(static_cast<const uint8_t*>(mapped.pData) + mapped.RowPitch * y);
            const bool matches = *static_cast<const uint32_t*>(mapped.pData) == blue && row[x] == center;
            context->Unmap(staging.Get(), 0);
            return matches;
        };
        CameraPixels pixels{2, 2, 123, {0, 0, 255, 0, 0, 0, 255, 0, 0, 0, 255, 0, 0, 0, 255, 0}};
        CameraCapture::Frame camera{{}, &pixels, {0.5f, 0.5f, 0.5f, 0.5f, 0, 0}};
        CameraOverlay overlay;
        // A caller's blend state must neither suppress PiP nor be changed by it.
        D3D11_BLEND_DESC blendDesc{};
        ComPtr<ID3D11BlendState> blend, restored;
        if (FAILED(device->CreateBlendState(&blendDesc, &blend))) return -__LINE__;
        context->OMSetBlendState(blend.Get(), nullptr, ~0u);
        if (!overlay.Composite(device.Get(), context.Get(), base.Get(), 0, output.Get(), 0, camera) ||
            !check(output.Get(), red, 6, 6) || !check(base.Get(), blue, 6, 6)) return -__LINE__;
        if (!overlay.Composite(device.Get(), context.Get(), base.Get(), 0, renderTarget.Get(), 0, camera) ||
            !check(renderTarget.Get(), red, 6, 6)) return -__LINE__;
        context->OMGetBlendState(&restored, nullptr, nullptr);
        if (restored.Get() != blend.Get()) return -__LINE__;

        camera.pixels = nullptr;
        if (overlay.Composite(device.Get(), context.Get(), base.Get(), 0, output.Get(), 0, camera) ||
            !check(base.Get(), blue, 6, 6)) return -__LINE__;

        // Discord draws into its existing BGRA render target before NV12 conversion.
        ComPtr<ID3D11RenderTargetView> canvas;
        if (FAILED(device->CreateRenderTargetView(renderTarget.Get(), nullptr, &canvas))) return -__LINE__;
        context->CopyResource(renderTarget.Get(), base.Get());
        camera.pixels = &pixels;
        overlay.Draw(device.Get(), context.Get(), canvas.Get(), {0, 0, 4, 4}, camera);
        return check(renderTarget.Get(), red, 3, 3) && check(renderTarget.Get(), blue, 6, 6) ? 1 : -__LINE__;
    }
}
