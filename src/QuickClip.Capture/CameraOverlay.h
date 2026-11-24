#pragma once

#include "CameraCapture.h"
#include <d3d11_1.h>
#include <wrl/client.h>

namespace qc
{
    struct CameraArea { float x, y, width, height; };

    // Reuse the latest camera upload. All base pixels stay on the GPU, and
    // encoder input surfaces keep their existing format.
    class CameraOverlay
    {
    public:
        ~CameraOverlay();
        void Close();
        bool Apply(AVFrame* frame, const CameraCapture::Frame& camera);
        bool Draw(ID3D11Device* device, ID3D11DeviceContext* context, ID3D11RenderTargetView* target,
            CameraArea area, const CameraCapture::Frame& camera);
        static bool TestGeometry();
        static int TestGpu();

    private:
        bool Open(ID3D11Device* device);
        bool Upload(const CameraPixels& pixels, ID3D11DeviceContext* context);
        bool Composite(ID3D11Device* device, ID3D11DeviceContext* context,
            ID3D11Texture2D* source, UINT inputSlice, ID3D11Texture2D* output, UINT outputSlice,
            const CameraCapture::Frame& camera);
        void ClearSample();

        Microsoft::WRL::ComPtr<ID3D11Device> device_;
        Microsoft::WRL::ComPtr<ID3DDeviceContextState> drawState_;
        Microsoft::WRL::ComPtr<ID3D11VertexShader> vertex_;
        Microsoft::WRL::ComPtr<ID3D11PixelShader> pixel_;
        Microsoft::WRL::ComPtr<ID3D11SamplerState> sampler_;
        Microsoft::WRL::ComPtr<ID3D11Buffer> coordinates_;
        Microsoft::WRL::ComPtr<ID3D11Texture2D> texture_;
        Microsoft::WRL::ComPtr<ID3D11ShaderResourceView> view_;
        Microsoft::WRL::ComPtr<ID3D11Texture2D> scratch_;
        Microsoft::WRL::ComPtr<ID3D11RenderTargetView> scratchTarget_;
        int width_ = 0, height_ = 0;
        int64_t uploadedUs_ = -1;
        bool available_ = false;
    };
}
