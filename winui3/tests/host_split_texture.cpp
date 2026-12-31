// Isolated D3D11 transport check. No FreeRDP, desktop capture, network or input.
#include <windows.h>
#include <d3d11_1.h>
#include <dxgi1_2.h>
#include <wrl/client.h>
#include <cstdint>
#include <cstring>

using Microsoft::WRL::ComPtr;
#define REQUIRE_OK(expr) do { HRESULT hr_ = (expr); if (hr_ != S_OK) return hr_; } while (0)

namespace {
// One producer per media process. Each viewer process opens just one resource.
ComPtr<ID3D11Device1> device;
ComPtr<ID3D11DeviceContext> context;
ComPtr<ID3D11Texture2D> texture;
ComPtr<IDXGIKeyedMutex> mutex;
HANDLE shared = nullptr;
constexpr UINT width = 64, height = 32;

HRESULT open_device(bool software, uint64_t* luid) {
    ComPtr<ID3D11Device> base;
    REQUIRE_OK(D3D11CreateDevice(nullptr, software ? D3D_DRIVER_TYPE_WARP : D3D_DRIVER_TYPE_HARDWARE,
        nullptr, D3D11_CREATE_DEVICE_BGRA_SUPPORT, nullptr, 0, D3D11_SDK_VERSION, &base, nullptr, &context));
    REQUIRE_OK(base.As(&device));
    ComPtr<IDXGIDevice> dxgi;
    ComPtr<IDXGIAdapter> adapter;
    ComPtr<IDXGIAdapter1> adapter1;
    DXGI_ADAPTER_DESC1 desc{};
    REQUIRE_OK(device.As(&dxgi));
    REQUIRE_OK(dxgi->GetAdapter(&adapter));
    REQUIRE_OK(adapter.As(&adapter1));
    REQUIRE_OK(adapter1->GetDesc1(&desc));
    if (!software && (desc.Flags & DXGI_ADAPTER_FLAG_SOFTWARE)) {
        context.Reset();
        device.Reset();
        return DXGI_ERROR_UNSUPPORTED;
    }
    *luid = (uint64_t(DWORD(desc.AdapterLuid.HighPart)) << 32) | desc.AdapterLuid.LowPart;
    return S_OK;
}
}

extern "C" __declspec(dllexport) HRESULT start_device(int software, uint64_t* luid) {
    return open_device(software != 0, luid);
}

extern "C" __declspec(dllexport) HRESULT publish_frame(const wchar_t* name, unsigned frame) {
    if (!device || texture || shared || frame < 1 || frame > 4) return E_UNEXPECTED;
    D3D11_TEXTURE2D_DESC desc{};
    desc.Width = width;
    desc.Height = height;
    desc.MipLevels = desc.ArraySize = desc.SampleDesc.Count = 1;
    desc.Format = DXGI_FORMAT_B8G8R8A8_UNORM;
    desc.BindFlags = D3D11_BIND_RENDER_TARGET | D3D11_BIND_SHADER_RESOURCE;
    desc.MiscFlags = D3D11_RESOURCE_MISC_SHARED_NTHANDLE | D3D11_RESOURCE_MISC_SHARED_KEYEDMUTEX;
    REQUIRE_OK(device->CreateTexture2D(&desc, nullptr, &texture));
    REQUIRE_OK(texture.As(&mutex));
    ComPtr<IDXGIResource1> resource;
    REQUIRE_OK(texture.As(&resource));
    REQUIRE_OK(resource->CreateSharedHandle(nullptr, DXGI_SHARED_RESOURCE_READ, name, &shared));
    ComPtr<ID3D11RenderTargetView> target;
    REQUIRE_OK(device->CreateRenderTargetView(texture.Get(), nullptr, &target));
    const float rgba[] = { float(frame & 1), float((frame >> 1) & 1), float((frame >> 2) & 1), 1.f };
    REQUIRE_OK(mutex->AcquireSync(0, 2000));
    context->ClearRenderTargetView(target.Get(), rgba);
    context->Flush();
    REQUIRE_OK(mutex->ReleaseSync(1));
    return device->GetDeviceRemovedReason();
}

extern "C" __declspec(dllexport) HRESULT inspect_frame(const wchar_t* name, int software,
    uint64_t expectedLuid, unsigned frame, int drop, unsigned* pixel) {
    uint64_t luid = 0;
    REQUIRE_OK(open_device(software != 0, &luid));
    if (luid != expectedLuid || frame < 1 || frame > 4) return E_INVALIDARG;
    REQUIRE_OK(device->OpenSharedResourceByName(name, DXGI_SHARED_RESOURCE_READ, IID_PPV_ARGS(&texture)));
    D3D11_TEXTURE2D_DESC desc{};
    texture->GetDesc(&desc);
    if (desc.Width != width || desc.Height != height || desc.Format != DXGI_FORMAT_B8G8R8A8_UNORM ||
        desc.CPUAccessFlags || desc.SampleDesc.Count != 1 || desc.ArraySize != 1 || desc.MipLevels != 1) return E_FAIL;
    REQUIRE_OK(texture.As(&mutex));
    // Only one pixel is read back as test evidence. There is no CPU frame transport.
    desc.Width = desc.Height = 1;
    desc.BindFlags = desc.MiscFlags = 0;
    desc.Usage = D3D11_USAGE_STAGING;
    desc.CPUAccessFlags = D3D11_CPU_ACCESS_READ;
    ComPtr<ID3D11Texture2D> sample;
    REQUIRE_OK(device->CreateTexture2D(&desc, nullptr, &sample));
    if (mutex->AcquireSync(2, 0) != WAIT_TIMEOUT) return E_UNEXPECTED;
    REQUIRE_OK(mutex->AcquireSync(1, 2000));
    D3D11_BOX box{31, 15, 0, 32, 16, 1};
    context->CopySubresourceRegion(sample.Get(), 0, 0, 0, 0, texture.Get(), 0, &box);
    D3D11_MAPPED_SUBRESOURCE mapped{};
    REQUIRE_OK(context->Map(sample.Get(), 0, D3D11_MAP_READ, 0, &mapped));
    std::memcpy(pixel, mapped.pData, sizeof(*pixel));
    context->Unmap(sample.Get(), 0);
    const unsigned expected = 0xff000000u | ((frame & 1) ? 0xff0000u : 0) |
        ((frame & 2) ? 0xff00u : 0) | ((frame & 4) ? 0xffu : 0);
    if (*pixel != expected) return E_FAIL;
    // The abnormal client exits without explicitly returning the keyed mutex.
    if (!drop) {
        REQUIRE_OK(mutex->ReleaseSync(0));
        mutex.Reset();
        texture.Reset();
        context->Flush();
    }
    return device->GetDeviceRemovedReason();
}

extern "C" __declspec(dllexport) HRESULT retire_frame(int dropped) {
    if (!shared || !texture || !mutex) return E_UNEXPECTED;
    if (!dropped) {
        REQUIRE_OK(mutex->AcquireSync(0, 2000));
        REQUIRE_OK(mutex->ReleaseSync(0));
    }
    if (!CloseHandle(shared)) return HRESULT_FROM_WIN32(GetLastError());
    shared = nullptr;
    mutex.Reset();
    texture.Reset();
    context->Flush();
    return device->GetDeviceRemovedReason();
}
