#include <windows.h>
#include <d3d11_4.h>
#include <mfapi.h>
#include <mfidl.h>
#include <mferror.h>
#include <mftransform.h>
#include <icodecapi.h>
#include <codecapi.h>
#include <wrl/client.h>
#include <algorithm>
#include <memory>
#include <vector>

namespace {
using Microsoft::WRL::ComPtr;
void check(HRESULT hr) { if (FAILED(hr)) throw hr; }
void require(bool valid) { if (!valid) throw E_FAIL; }
// Stable numeric stages returned by sky_encode_v3. Keep in sync with SkydiveEncoding.
enum EncodeStage : UINT {
    Arguments = 1, Device = 2, Processor = 3, PrivateTexture = 4, InputView = 5,
    EncoderDiscovery = 6, EncoderSetup = 7, Visibility = 8, Conversion = 9,
    EncoderInput = 10, EncoderOutput = 11, Bitstream = 12
};

// A keyed, shader-readable source is a copy source, not the video processor's input view.
// Deliberately omit its SRV binding, sharing flags and CPU access from this private texture.
constexpr D3D11_TEXTURE2D_DESC private_input(const D3D11_TEXTURE2D_DESC& src) noexcept {
    return {src.Width, src.Height, 1, 1, src.Format, {1, 0}, D3D11_USAGE_DEFAULT, 0, 0, 0};
}
constexpr auto checked_input = private_input({1920, 1080, 1, 1, DXGI_FORMAT_B8G8R8A8_UNORM, {1, 0},
    D3D11_USAGE_DEFAULT, D3D11_BIND_SHADER_RESOURCE, 0,
    D3D11_RESOURCE_MISC_SHARED_NTHANDLE | D3D11_RESOURCE_MISC_SHARED_KEYEDMUTEX});
static_assert(checked_input.BindFlags == 0 && checked_input.MiscFlags == 0 && checked_input.CPUAccessFlags == 0 &&
    checked_input.Usage == D3D11_USAGE_DEFAULT && checked_input.Width == 1920 && checked_input.Height == 1080 &&
    checked_input.Format == DXGI_FORMAT_B8G8R8A8_UNORM && checked_input.SampleDesc.Count == 1);

struct Activations {
    IMFActivate** items = nullptr;
    UINT32 count = 0;
    ~Activations() {
        for (UINT32 i = 0; i < count; ++i) items[i]->Release();
        CoTaskMemFree(items);
    }
};
struct Encoder {
    ComPtr<ID3D11Device> device;
    ComPtr<ID3D11DeviceContext> context;
    ComPtr<ID3D11VideoDevice> video;
    ComPtr<ID3D11VideoContext> blit;
    ComPtr<ID3D11VideoProcessorEnumerator> formats;
    ComPtr<ID3D11VideoProcessor> processor;
    ComPtr<ID3D11Texture2D> input, probe;
    ComPtr<ID3D11VideoProcessorInputView> source;
    ComPtr<IMFDXGIDeviceManager> manager;
    ComPtr<IMFActivate> activation;
    ComPtr<IMFTransform> mft;
    ComPtr<IMFMediaEventGenerator> events;
    UINT width{}, height{}, credits{};
    LONGLONG origin{}, previous{};
    const bool window;
    explicit Encoder(bool dedicatedWindow) : window(dedicatedWindow) { check(MFStartup(MF_VERSION)); }
    ~Encoder() {
        if (mft) mft->ProcessMessage(MFT_MESSAGE_COMMAND_FLUSH, 0);
        if (activation) activation->ShutdownObject();
        events.Reset(); mft.Reset(); activation.Reset(); manager.Reset();
        MFShutdown();
    }
    ComPtr<IMFMediaType> type(bool compressed) {
        ComPtr<IMFMediaType> t;
        check(MFCreateMediaType(&t));
        check(t->SetGUID(MF_MT_MAJOR_TYPE, MFMediaType_Video));
        check(t->SetGUID(MF_MT_SUBTYPE, compressed ? MFVideoFormat_H264 : MFVideoFormat_NV12));
        check(MFSetAttributeSize(t.Get(), MF_MT_FRAME_SIZE, width, height));
        check(MFSetAttributeRatio(t.Get(), MF_MT_FRAME_RATE, 8, 1));
        check(MFSetAttributeRatio(t.Get(), MF_MT_PIXEL_ASPECT_RATIO, 1, 1));
        check(t->SetUINT32(MF_MT_INTERLACE_MODE, MFVideoInterlace_Progressive));
        if (compressed) {
            check(t->SetUINT32(MF_MT_AVG_BITRATE, 2500000));
            check(t->SetUINT32(MF_MT_MPEG2_PROFILE, eAVEncH264VProfile_Base));
        }
        return t;
    }
    void init(ID3D11Texture2D* texture, UINT& stage) {
        texture->GetDevice(&device);
        device->GetImmediateContext(&context);
        ComPtr<ID3D11Multithread> sync;
        check(context.As(&sync));
        sync->SetMultithreadProtected(TRUE);
        check(device.As(&video)); check(context.As(&blit));
        D3D11_TEXTURE2D_DESC d{};
        texture->GetDesc(&d);
        stage = Arguments;
        if (d.Format != DXGI_FORMAT_B8G8R8A8_UNORM || d.Width < 64 || d.Height < 64 || d.ArraySize != 1 ||
            d.MipLevels != 1 || d.SampleDesc.Count != 1 || d.SampleDesc.Quality != 0) throw E_INVALIDARG;
        const double scale = window ? 1. : std::min(1., 1280. / std::max(d.Width, d.Height));
        width = UINT(d.Width * scale + 1) & ~1u;
        height = UINT(d.Height * scale + 1) & ~1u;
        require(width >= 64 && height >= 64);
        stage = Processor;
        D3D11_VIDEO_PROCESSOR_CONTENT_DESC config{};
        config.InputFrameFormat = D3D11_VIDEO_FRAME_FORMAT_PROGRESSIVE;
        config.InputWidth = d.Width; config.InputHeight = d.Height;
        config.OutputWidth = width; config.OutputHeight = height;
        config.InputFrameRate = config.OutputFrameRate = {8, 1};
        config.Usage = D3D11_VIDEO_USAGE_PLAYBACK_NORMAL;
        check(video->CreateVideoProcessorEnumerator(&config, &formats));
        check(video->CreateVideoProcessor(formats.Get(), 0, &processor));
        blit->VideoProcessorSetStreamFrameFormat(processor.Get(), 0, D3D11_VIDEO_FRAME_FORMAT_PROGRESSIVE);
        blit->VideoProcessorSetStreamAutoProcessingMode(processor.Get(), 0, FALSE);
        stage = PrivateTexture;
        auto local = private_input(d);
        check(device->CreateTexture2D(&local, nullptr, &input));
        stage = InputView;
        D3D11_VIDEO_PROCESSOR_INPUT_VIEW_DESC view{};
        view.ViewDimension = D3D11_VPIV_DIMENSION_TEXTURE2D;
        check(video->CreateVideoProcessorInputView(input.Get(), formats.Get(), &view, &source));
        stage = PrivateTexture;
        local.Width = local.Height = 16;
        local.Usage = D3D11_USAGE_STAGING;
        local.CPUAccessFlags = D3D11_CPU_ACCESS_READ;
        check(device->CreateTexture2D(&local, nullptr, &probe));
        stage = EncoderDiscovery;
        ComPtr<IDXGIDevice> dxgi;
        ComPtr<IDXGIAdapter> adapter;
        DXGI_ADAPTER_DESC desc{};
        check(device.As(&dxgi)); check(dxgi->GetAdapter(&adapter)); check(adapter->GetDesc(&desc));
        ComPtr<IMFAttributes> filter;
        check(MFCreateAttributes(&filter, 1));
        check(filter->SetBlob(MFT_ENUM_ADAPTER_LUID, reinterpret_cast<BYTE*>(&desc.AdapterLuid), sizeof(LUID)));
        MFT_REGISTER_TYPE_INFO in{MFMediaType_Video, MFVideoFormat_NV12}, out{MFMediaType_Video, MFVideoFormat_H264};
        Activations list;
        check(MFTEnum2(MFT_CATEGORY_VIDEO_ENCODER, MFT_ENUM_FLAG_HARDWARE | MFT_ENUM_FLAG_SORTANDFILTER,
            &in, &out, filter.Get(), &list.items, &list.count));
        if (!list.count) throw MF_E_TOPO_CODEC_NOT_FOUND;
        stage = EncoderSetup;
        activation = list.items[0];
        check(activation->ActivateObject(IID_PPV_ARGS(&mft)));
        ComPtr<IMFAttributes> attrs;
        check(mft->GetAttributes(&attrs));
        require(MFGetAttributeUINT32(attrs.Get(), MF_SA_D3D11_AWARE, 0) && MFGetAttributeUINT32(attrs.Get(), MF_TRANSFORM_ASYNC, 0));
        check(attrs->SetUINT32(MF_TRANSFORM_ASYNC_UNLOCK, TRUE));
        check(attrs->SetUINT32(MF_LOW_LATENCY, TRUE));
        UINT reset{};
        check(MFCreateDXGIDeviceManager(&reset, &manager));
        check(manager->ResetDevice(device.Get(), reset));
        check(mft->ProcessMessage(MFT_MESSAGE_SET_D3D_MANAGER, reinterpret_cast<ULONG_PTR>(manager.Get())));
        check(mft->SetOutputType(0, type(true).Get(), 0));
        check(mft->SetInputType(0, type(false).Get(), 0));
        check(mft.As(&events));
        check(mft->ProcessMessage(MFT_MESSAGE_NOTIFY_BEGIN_STREAMING, 0));
        check(mft->ProcessMessage(MFT_MESSAGE_NOTIFY_START_OF_STREAM, 0));
    }
    void verify_visible(BYTE* luma) {
        // Only 16x16 sparse pixels for black-frame rejection. No CPU-side image feeds the encoder.
        D3D11_TEXTURE2D_DESC d{}; input->GetDesc(&d);
        for (UINT y = 0; y < 16; ++y) for (UINT x = 0; x < 16; ++x) {
            UINT i = (x * 2 + 1) * d.Width / 32, j = (y * 2 + 1) * d.Height / 32;
            D3D11_BOX b{i, j, 0, i + 1, j + 1, 1};
            context->CopySubresourceRegion(probe.Get(), 0, x, y, 0, input.Get(), 0, &b);
        }
        D3D11_MAPPED_SUBRESOURCE m{};
        check(context->Map(probe.Get(), 0, D3D11_MAP_READ, 0, &m));
        bool visible = false;
        for (UINT y = 0; y < 16; ++y) for (UINT x = 0; x < 16; ++x) {
            auto pixel = static_cast<BYTE*>(m.pData) + y * m.RowPitch + 4 * x;
            visible |= pixel[0] > 12 || pixel[1] > 12 || pixel[2] > 12;
            luma[16*y+x] = BYTE((pixel[0] + 2*pixel[1] + pixel[2])/4);
        }
        context->Unmap(probe.Get(), 0);
        require(visible);
    }
    // Draw only into the encoder-owned copy, never the shared slot or the target application.
    void challenge(UINT code) {
        if (!code) return;
        require(code >= 100000 && code <= 999999 && width >= 160);
        static const BYTE digits[10][7] = {
            {14,17,17,17,17,17,14}, {4,12,4,4,4,4,14}, {14,17,1,2,4,8,31}, {30,1,1,14,1,1,30},
            {2,6,10,18,31,2,2}, {31,16,16,30,1,1,30}, {14,16,16,30,17,17,14}, {31,1,2,4,8,8,8},
            {14,17,17,14,17,17,14}, {14,17,17,15,1,1,14}
        };
        D3D11_TEXTURE2D_DESC d{};
        input->GetDesc(&d);
        const UINT unit = (4 * d.Width) / width;
        const UINT w = 38 * unit, h = 9 * unit;
        require(unit >= 3 && unit <= 64 && w <= d.Width && h <= d.Height);
        std::vector<UINT> ink(w*h, 0xff101010u);
        for (UINT i=0; i<6; ++i, code/=10) {
            for (UINT y=0; y<7*unit; ++y) for (UINT x=0; x<5*unit; ++x)
                if (digits[code%10][y/unit] & (16u >> (x/unit)))
                    ink[(y+unit)*w + (31-6*i)*unit+x] = 0xffffffffu;
        }
        D3D11_BOX region{0,0,0,w,h,1};
        context->UpdateSubresource(input.Get(), 0, &region, ink.data(), w*4, 0);
    }
    void wait(bool forOutput) {
        auto until = GetTickCount64() + 750;
        while (GetTickCount64() < until) {
            if (!forOutput && credits) { --credits; return; }
            ComPtr<IMFMediaEvent> event;
            auto hr = events->GetEvent(MF_EVENT_FLAG_NO_WAIT, &event);
            if (hr == MF_E_NO_EVENTS_AVAILABLE) { Sleep(1); continue; }
            check(hr);
            MediaEventType kind{};
            check(event->GetStatus(&hr)); check(hr); check(event->GetType(&kind));
            if (kind == METransformNeedInput) ++credits;
            if (kind == METransformHaveOutput) { require(forOutput); return; }
            require(kind != MEError && credits <= 64);
        }
        throw E_ABORT;
    }
    DWORD encode(ID3D11Texture2D* texture, LONGLONG stamp, BYTE* dst, DWORD capacity, UINT code, BYTE* luma, UINT& stage) {
        stage = Arguments;
        if (stamp <= previous) throw E_INVALIDARG;
        if (!origin) origin = stamp;
        stage = Visibility;
        context->CopyResource(input.Get(), texture);
        if (luma) verify_visible(luma); // probe/legacy only; black is valid video
        challenge(code);
        stage = Conversion;
        D3D11_TEXTURE2D_DESC d{};
        d.Width = width; d.Height = height; d.Format = DXGI_FORMAT_NV12;
        d.MipLevels = d.ArraySize = d.SampleDesc.Count = 1;
        d.BindFlags = D3D11_BIND_RENDER_TARGET;
        ComPtr<ID3D11Texture2D> nv12;
        check(device->CreateTexture2D(&d, nullptr, &nv12));
        D3D11_VIDEO_PROCESSOR_OUTPUT_VIEW_DESC view{};
        view.ViewDimension = D3D11_VPOV_DIMENSION_TEXTURE2D;
        ComPtr<ID3D11VideoProcessorOutputView> target;
        check(video->CreateVideoProcessorOutputView(nv12.Get(), formats.Get(), &view, &target));
        D3D11_VIDEO_PROCESSOR_STREAM stream{};
        stream.Enable = TRUE; stream.pInputSurface = source.Get();
        check(blit->VideoProcessorBlt(processor.Get(), target.Get(), 0, 1, &stream));
        context->Flush();
        check(device->GetDeviceRemovedReason());
        stage = EncoderInput;
        ComPtr<IMFMediaBuffer> surface;
        check(MFCreateDXGISurfaceBuffer(__uuidof(ID3D11Texture2D), nv12.Get(), 0, FALSE, &surface));
        check(surface->SetCurrentLength(width * height * 3 / 2));
        ComPtr<IMFSample> sample;
        check(MFCreateSample(&sample)); check(sample->AddBuffer(surface.Get()));
        const LONGLONG units = window ? 10 : 10000; // MF uses 100 ns. Window input is us, legacy input is ms.
        auto time = (stamp - origin) * units;
        check(sample->SetSampleTime(time));
        check(sample->SetSampleDuration(previous ? (stamp - previous) * units : 1250000));
        previous = stamp;
        wait(false);
        check(mft->ProcessInput(0, sample.Get(), 0));
        stage = EncoderOutput;
        wait(true);
        MFT_OUTPUT_STREAM_INFO info{};
        check(mft->GetOutputStreamInfo(0, &info));
        ComPtr<IMFSample> supplied;
        if (!(info.dwFlags & MFT_OUTPUT_STREAM_PROVIDES_SAMPLES)) {
            require(info.cbSize <= capacity);
            ComPtr<IMFMediaBuffer> buffer;
            check(MFCreateMemoryBuffer(capacity, &buffer));
            check(MFCreateSample(&supplied)); check(supplied->AddBuffer(buffer.Get()));
        }
        MFT_OUTPUT_DATA_BUFFER output{};
        output.pSample = supplied.Get();
        DWORD status{};
        auto hr = mft->ProcessOutput(0, 1, &output, &status);
        if (output.pEvents) output.pEvents->Release();
        ComPtr<IMFSample> result;
        if (!supplied) result.Attach(output.pSample); else result = supplied;
        check(hr); require(result && !output.dwStatus && !status);
        stage = Bitstream;
        LONGLONG actual{};
        check(result->GetSampleTime(&actual)); require(actual == time);
        ComPtr<IMFMediaBuffer> buffer;
        check(result->ConvertToContiguousBuffer(&buffer));
        BYTE* data{}; DWORD size{};
        check(buffer->Lock(&data, nullptr, &size));
        const bool valid = size >= 5 && size <= capacity && !data[0] && !data[1] && (data[2] == 1 || (!data[2] && data[3] == 1));
        if (valid) memcpy(dst, data, size);
        check(buffer->Unlock()); require(valid);
        return size;
    }
};
}

static HRESULT encode_frame(bool live, Encoder** state, ID3D11Texture2D* texture, LONGLONG stamp,
    BYTE* dst, DWORD capacity, DWORD* size, UINT* width, UINT* height, UINT code, BYTE* luma, UINT* stage,
    bool window = false, UINT expectedWidth = 0, UINT expectedHeight = 0) noexcept try {
    if (!stage) return E_POINTER;
    *stage = Arguments;
    if (!size || !width || !height) return E_POINTER;
    *size = *width = *height = 0;
    if (!state || !texture || !dst || (!live && !luma) || capacity < 5 || stamp <= 0) return E_INVALIDARG;
    if (*state && (*state)->window != window) return E_INVALIDARG;
    if (window) {
        // CopyResource is void. Reject incompatible or foreign surfaces before a stale copy can be encoded.
        D3D11_TEXTURE2D_DESC d{};
        texture->GetDesc(&d);
        if (d.Width != expectedWidth || d.Height != expectedHeight || d.Width < 64 || d.Width > 8192 ||
            d.Height < 64 || d.Height > 8192 || ((d.Width | d.Height) & 1) || d.Format != DXGI_FORMAT_B8G8R8A8_UNORM ||
            d.ArraySize != 1 || d.MipLevels != 1 || d.SampleDesc.Count != 1 || d.SampleDesc.Quality != 0 ||
            d.Usage != D3D11_USAGE_DEFAULT || d.CPUAccessFlags || d.MiscFlags) return E_INVALIDARG;
        ComPtr<ID3D11Device> owner;
        texture->GetDevice(&owner);
        if (!owner || (owner->GetCreationFlags() & D3D11_CREATE_DEVICE_SINGLETHREADED) ||
            (*state && ((*state)->device.Get() != owner.Get() || (*state)->width != d.Width || (*state)->height != d.Height)))
            return E_INVALIDARG;
    }
    if (!*state) {
        *stage = Device;
        auto encoder = std::make_unique<Encoder>(window);
        encoder->init(texture, *stage);
        *state = encoder.release();
    }
    *size = (*state)->encode(texture, stamp, dst, capacity, code, live ? nullptr : luma, *stage);
    *width = (*state)->width; *height = (*state)->height;
    *stage = 0;
    return S_OK;
} catch (HRESULT hr) { return hr; } catch (...) { return E_FAIL; }

extern "C" __declspec(dllexport) HRESULT sky_encode_v3(Encoder** state, ID3D11Texture2D* texture, LONGLONG stamp,
    BYTE* dst, DWORD capacity, DWORD* size, UINT* width, UINT* height, UINT code, BYTE* luma, UINT* stage) noexcept {
    return encode_frame(false, state, texture, stamp, dst, capacity, size, width, height, code, luma, stage);
}
// Same calling convention as v3. Live desktop sharing never draws a challenge or reads pixels back.
extern "C" __declspec(dllexport) HRESULT sky_encode_live_v1(Encoder** state, ID3D11Texture2D* texture, LONGLONG stamp,
    BYTE* dst, DWORD capacity, DWORD* size, UINT* width, UINT* height, UINT, BYTE*, UINT* stage) noexcept {
    return encode_frame(true, state, texture, stamp, dst, capacity, size, width, height, 0, nullptr, stage);
}

// Dedicated window input is borrowed only for this call. Never rescale, probe or annotate it.
// Bias zero-based capture microseconds by one for the native encoder's uninitialized sentinel.
extern "C" __declspec(dllexport) HRESULT sky_encode_window_v1(Encoder** state, ID3D11Texture2D* texture,
    LONGLONG captureUs, UINT expectedWidth, UINT expectedHeight, BYTE* dst, DWORD capacity, DWORD* size,
    UINT* width, UINT* height, UINT* stage) noexcept {
    const LONGLONG stamp = captureUs >= 0 && captureUs <= INT64_MAX / 10 ? captureUs + 1 : 0;
    return encode_frame(true, state, texture, stamp, dst, capacity, size, width, height, 0, nullptr, stage,
        true, expectedWidth, expectedHeight);
}

extern "C" __declspec(dllexport) HRESULT sky_encode_v2(Encoder** state, ID3D11Texture2D* texture, LONGLONG stamp,
    BYTE* dst, DWORD capacity, DWORD* size, UINT* width, UINT* height, UINT code, BYTE* luma) noexcept {
    UINT stage{};
    return sky_encode_v3(state, texture, stamp, dst, capacity, size, width, height, code, luma, &stage);
}
// Called serially by the owner immediately before the next real sample. Success
// means the codec accepted the request, not that the resulting access unit is IDR.
extern "C" __declspec(dllexport) HRESULT sky_request_keyframe_v1(Encoder* encoder) noexcept {
    if (!encoder || !encoder->mft) return E_INVALIDARG;
    ComPtr<ICodecAPI> codec;
    HRESULT hr = encoder->mft.As(&codec);
    if (FAILED(hr)) return hr;
    VARIANT value{};
    value.vt = VT_UI4;
    value.ulVal = 1;
    return codec->SetValue(&CODECAPI_AVEncVideoForceKeyFrame, &value);
}
extern "C" __declspec(dllexport) void sky_release(Encoder* encoder) { delete encoder; }
