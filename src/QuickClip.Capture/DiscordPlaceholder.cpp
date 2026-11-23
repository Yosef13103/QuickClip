#include "DiscordPlaceholder.h"
#include "DiscordLayout.h"

#include <windows.h>
#include <wincodec.h>
#include <wrl/client.h>
#include <iterator>
#include <new>
#include <utility>

#pragma comment(lib, "windowscodecs.lib")

namespace qc {
using Microsoft::WRL::ComPtr;

DiscordPlaceholderPixels ReadDiscordPlaceholder(const std::wstring& path) try
{
    // Only a user-supplied local file, and only one bounded decoded frame.
    if (path.size() < 4 || path.size() >= 32768 || path.find(L':', 2) != std::wstring::npos || path[1] != L':' || path[2] != L'\\') return {};
    const auto drive = GetDriveTypeW(path.substr(0, 3).c_str());
    if (drive != DRIVE_FIXED && drive != DRIVE_REMOVABLE) return {};
    // Walk from the drive root so known redirected or offline parents are rejected
    // before opening a descendant. Recheck the opened file's local volume.
    for (size_t end = path.find(L'\\', 3); end != std::wstring::npos; end = path.find(L'\\', end + 1)) {
        const auto attributes = GetFileAttributesW(path.substr(0, end).c_str());
        if (attributes == INVALID_FILE_ATTRIBUTES || !(attributes & FILE_ATTRIBUTE_DIRECTORY) ||
            (attributes & (FILE_ATTRIBUTE_REPARSE_POINT | FILE_ATTRIBUTE_OFFLINE))) return {};
    }
    struct ImageFile {
        HANDLE handle;
        ~ImageFile() { if (handle != INVALID_HANDLE_VALUE) CloseHandle(handle); }
    } file{CreateFileW(path.c_str(), GENERIC_READ, FILE_SHARE_READ, nullptr, OPEN_EXISTING,
        FILE_FLAG_OPEN_REPARSE_POINT | FILE_FLAG_OPEN_NO_RECALL | FILE_FLAG_SEQUENTIAL_SCAN, nullptr)};
    BY_HANDLE_FILE_INFORMATION info{};
    wchar_t localVolumePath[32768];
    if (file.handle == INVALID_HANDLE_VALUE || GetFileType(file.handle) != FILE_TYPE_DISK ||
        !GetFinalPathNameByHandleW(file.handle, localVolumePath, ARRAYSIZE(localVolumePath), VOLUME_NAME_GUID) ||
        !GetFileInformationByHandle(file.handle, &info) ||
        (info.dwFileAttributes & (FILE_ATTRIBUTE_DIRECTORY | FILE_ATTRIBUTE_REPARSE_POINT | FILE_ATTRIBUTE_OFFLINE)) ||
        info.nFileSizeHigh || !info.nFileSizeLow || info.nFileSizeLow > 8 * 1024 * 1024) return {};
    std::vector<BYTE> encoded(info.nFileSizeLow);
    DWORD read = 0;
    if (!ReadFile(file.handle, encoded.data(), info.nFileSizeLow, &read, nullptr) || read != info.nFileSizeLow)
        return {};
    const auto extension = path.find_last_of(L'.');
    if (extension == std::wstring::npos) return {};
    const auto* suffix = path.c_str() + extension;
    const BYTE pngSignature[] = {137, 80, 78, 71, 13, 10, 26, 10};
    const bool png = _wcsicmp(suffix, L".png") == 0 && read >= sizeof(pngSignature) &&
        std::equal(std::begin(pngSignature), std::end(pngSignature), encoded.begin());
    const bool jpeg = (_wcsicmp(suffix, L".jpg") == 0 || _wcsicmp(suffix, L".jpeg") == 0) &&
        read >= 3 && encoded[0] == 0xff && encoded[1] == 0xd8 && encoded[2] == 0xff;
    const bool webp = _wcsicmp(suffix, L".webp") == 0 && read >= 12 &&
        std::equal(encoded.begin(), encoded.begin() + 4, "RIFF") &&
        std::equal(encoded.begin() + 8, encoded.begin() + 12, "WEBP");
    if (!png && !jpeg && !webp) return {};

    ComPtr<IWICImagingFactory> factory;
    ComPtr<IWICStream> stream;
    ComPtr<IWICBitmapDecoder> decoder;
    ComPtr<IWICBitmapFrameDecode> image;
    ComPtr<IWICFormatConverter> bgra;
    UINT w = 0, h = 0, frameCount = 0;
    if (FAILED(CoCreateInstance(CLSID_WICImagingFactory, nullptr, CLSCTX_INPROC_SERVER, IID_PPV_ARGS(&factory))) ||
        FAILED(factory->CreateStream(&stream)) ||
        FAILED(stream->InitializeFromMemory(encoded.data(), read)) ||
        FAILED(factory->CreateDecoderFromStream(stream.Get(), nullptr, WICDecodeMetadataCacheOnDemand, &decoder)) ||
        FAILED(decoder->GetFrameCount(&frameCount)) || frameCount != 1 ||
        FAILED(decoder->GetFrame(0, &image)) || FAILED(image->GetSize(&w, &h)) ||
        !w || !h || w > DiscordMaxDimension || h > DiscordMaxDimension ||
        FAILED(factory->CreateFormatConverter(&bgra)) ||
        FAILED(bgra->Initialize(image.Get(), GUID_WICPixelFormat32bppPBGRA, WICBitmapDitherTypeNone, nullptr, 0, WICBitmapPaletteTypeCustom)))
        return {};
    std::vector<BYTE> pixels(w * h * 4);
    if (FAILED(bgra->CopyPixels(nullptr, w * 4, static_cast<UINT>(pixels.size()), pixels.data()))) return {};
    return {std::move(pixels), static_cast<int>(w), static_cast<int>(h)};
}
catch (const std::bad_alloc&) { return {}; }
}
