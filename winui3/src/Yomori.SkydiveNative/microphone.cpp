// Capture runs on a dedicated MTA thread in the controller. The AppContainer never opens a device.
#include <windows.h>
#include <initguid.h>
#include <mmdeviceapi.h>
#include <audioclient.h>
#include <functiondiscoverykeys_devpkey.h>
#include <wrl/client.h>
#include <algorithm>
#include <array>
#include <cstring>
#include <memory>

namespace {
using Microsoft::WRL::ComPtr;
using ListItem = BOOL (WINAPI*)(LPCWSTR, LPCWSTR, UINT);
using Consume = BOOL (WINAPI*)(const short*, UINT32);
struct Apartment {
    HRESULT result = CoInitializeEx(nullptr, COINIT_MULTITHREADED);
    ~Apartment() { if (SUCCEEDED(result)) CoUninitialize(); }
};
struct Property {
    PROPVARIANT value{};
    ~Property() { PropVariantClear(&value); }
};
void check(HRESULT hr) { if (FAILED(hr)) throw hr; }
ComPtr<IMMDeviceEnumerator> devices() {
    ComPtr<IMMDeviceEnumerator> result;
    check(CoCreateInstance(__uuidof(MMDeviceEnumerator), nullptr, CLSCTX_INPROC_SERVER, IID_PPV_ARGS(&result)));
    return result;
}
// A physical audio interface can expose its microphone preamp as LineLevel.
// Use the endpoint's hardware enumerator, never a friendly-name substring.
constexpr PROPERTYKEY busKey{{0xa45c254e,0xdf1c,0x4efd,{0x80,0x20,0x67,0xd1,0x46,0xa8,0x50,0xe0}},24};
bool microphone(IMMDevice* device, ComPtr<IPropertyStore>& properties, bool& line) {
    ComPtr<IMMEndpoint> endpoint;
    EDataFlow flow = eAll;
    DWORD state = 0;
    Property form;
    if (!(SUCCEEDED(device->QueryInterface(IID_PPV_ARGS(&endpoint))) &&
        SUCCEEDED(endpoint->GetDataFlow(&flow)) && flow == eCapture &&
        SUCCEEDED(device->GetState(&state)) && state == DEVICE_STATE_ACTIVE &&
        SUCCEEDED(device->OpenPropertyStore(STGM_READ, &properties)) &&
        SUCCEEDED(properties->GetValue(PKEY_AudioEndpoint_FormFactor, &form.value)) &&
        form.value.vt == VT_UI4)) return false;
    line = form.value.ulVal == LineLevel;
    if (!line && form.value.ulVal != Microphone && form.value.ulVal != Headset) return false;
    Property bus;
    const auto enumerator = SUCCEEDED(properties->GetValue(busKey, &bus.value)) && bus.value.vt == VT_LPWSTR
        ? bus.value.pwszVal : nullptr;
    if (!enumerator || !*enumerator) return !line;
    if (!line) return _wcsnicmp(enumerator, L"RDP", 3) != 0;
    return !_wcsicmp(enumerator, L"USB") || !_wcsicmp(enumerator, L"HDAUDIO") ||
           !_wcsicmp(enumerator, L"INTELAUDIO") || !_wcsicmp(enumerator, L"PCI");
}
using DeviceId = std::unique_ptr<wchar_t, decltype(&CoTaskMemFree)>;
DeviceId defaultInput(IMMDeviceEnumerator* enumerator, ERole role) {
    ComPtr<IMMDevice> device;
    LPWSTR id = nullptr;
    if (SUCCEEDED(enumerator->GetDefaultAudioEndpoint(eCapture, role, &device))) device->GetId(&id);
    return DeviceId(id, CoTaskMemFree);
}
struct Samples {
    std::array<short, 960> data{};
    ~Samples() { SecureZeroMemory(data.data(), sizeof(data)); }
};
}

extern "C" __declspec(dllexport) HRESULT sky_microphones(ListItem emit) noexcept try {
    if (!emit) return E_INVALIDARG;
    Apartment apartment;
    check(apartment.result);
    auto enumerator = devices();
    auto communications = defaultInput(enumerator.Get(), eCommunications);
    auto standard = defaultInput(enumerator.Get(), eConsole);
    ComPtr<IMMDeviceCollection> all;
    check(enumerator->EnumAudioEndpoints(eCapture, DEVICE_STATE_ACTIVE, &all));
    UINT count = 0;
    check(all->GetCount(&count));
    for (UINT i = 0; i < count; ++i) {
        ComPtr<IMMDevice> device;
        ComPtr<IPropertyStore> properties;
        Property name;
        bool line = false;
        if (FAILED(all->Item(i, &device)) || !microphone(device.Get(), properties, line) ||
            FAILED(properties->GetValue(PKEY_Device_FriendlyName, &name.value)) ||
            name.value.vt != VT_LPWSTR || !name.value.pwszVal) continue;
        LPWSTR value = nullptr;
        if (FAILED(device->GetId(&value)) || !value) continue;
        std::unique_ptr<wchar_t, decltype(&CoTaskMemFree)> id(value, CoTaskMemFree);
        const UINT flags = (communications && !wcscmp(value, communications.get()) ? 1u : 0u) |
            (standard && !wcscmp(value, standard.get()) ? 2u : 0u) | (line ? 4u : 0u);
        if (!emit(value, name.value.pwszVal, flags)) return E_ABORT;
    }
    return S_OK;
} catch (HRESULT hr) { return hr; } catch (...) { return E_FAIL; }

extern "C" __declspec(dllexport) HRESULT sky_capture_mic_v2(LPCWSTR id, Consume consume, BOOL allowLine) noexcept try {
    if (!id || !*id || !consume) return E_INVALIDARG;
    if (!consume(nullptr, 0)) return S_FALSE;
    Apartment apartment;
    check(apartment.result);
    auto enumerator = devices();
    ComPtr<IMMDevice> device;
    ComPtr<IPropertyStore> properties;
    check(enumerator->GetDevice(id, &device));
    bool line = false;
    if (!microphone(device.Get(), properties, line) || line != (allowLine != FALSE)) return E_ACCESSDENIED;
    if (!consume(nullptr, 0)) return S_FALSE;
    ComPtr<IAudioClient> client;
    check(device->Activate(__uuidof(IAudioClient), CLSCTX_INPROC_SERVER, nullptr, reinterpret_cast<void**>(client.GetAddressOf())));
    WAVEFORMATEX fmt{WAVE_FORMAT_PCM, 1, 48000, 96000, 2, 16, 0};
    check(client->Initialize(AUDCLNT_SHAREMODE_SHARED, AUDCLNT_STREAMFLAGS_AUTOCONVERTPCM |
        AUDCLNT_STREAMFLAGS_SRC_DEFAULT_QUALITY, 800000, 0, &fmt, nullptr));
    ComPtr<IAudioCaptureClient> capture;
    check(client->GetService(IID_PPV_ARGS(&capture)));
    Samples block;
    UINT32 used = 0;
    if (!consume(nullptr, 0)) return S_FALSE;
    check(client->Start());
    ULONGLONG last = GetTickCount64();
    while (consume(nullptr, 0)) {
        UINT32 pending = 0;
        check(capture->GetNextPacketSize(&pending));
        if (!pending) {
            if (GetTickCount64() - last > 2000) return HRESULT_FROM_WIN32(ERROR_TIMEOUT);
            Sleep(4);
            continue;
        }
        BYTE* bytes = nullptr;
        UINT32 frames = 0;
        DWORD flags = 0;
        check(capture->GetBuffer(&bytes, &frames, &flags, nullptr, nullptr));
        last = GetTickCount64();
        if (flags & AUDCLNT_BUFFERFLAGS_DATA_DISCONTINUITY) used = 0;
        bool active = true;
        for (UINT32 at = 0; at < frames && active;) {
            UINT32 take = std::min<UINT32>(960 - used, frames - at);
            auto target = block.data.data() + used;
            if (flags & AUDCLNT_BUFFERFLAGS_SILENT) std::fill_n(target, take, short{});
            else if (bytes) std::memcpy(target, bytes + at * 2, take * 2);
            else { active = false; break; }
            at += take;
            used += take;
            if (used == 960) {
                active = consume(block.data.data(), used) != FALSE;
                used = 0;
            }
        }
        check(capture->ReleaseBuffer(frames));
        if (!active) break;
    }
    check(client->Stop());
    return S_OK;
} catch (HRESULT hr) { return hr; } catch (...) { return E_FAIL; }
