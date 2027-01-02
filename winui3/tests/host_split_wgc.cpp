// Each capture targets a window created here. No user-supplied window or desktop capture.
#define NOMINMAX
#include <windows.h>
#include <d3d11.h>
#include <dwmapi.h>
#include <winrt/Windows.Foundation.h>
#include <winrt/Windows.Graphics.Capture.h>
#include <winrt/Windows.Graphics.DirectX.Direct3D11.h>
#include <windows.graphics.capture.interop.h>
#include <windows.graphics.directx.direct3d11.interop.h>
#include <cstdio>
#include <cstring>
#include <stdexcept>

using winrt::Windows::Graphics::SizeInt32;
using winrt::Windows::Graphics::DirectX::DirectXPixelFormat;
using winrt::Windows::Graphics::DirectX::Direct3D11::IDirect3DDevice;
using namespace winrt::Windows::Graphics::Capture;
using winrt::check_hresult;
using winrt::com_ptr;
using Access = ::Windows::Graphics::DirectX::Direct3D11::IDirect3DDxgiInterfaceAccess;
constexpr auto format = DirectXPixelFormat::B8G8R8A8UIntNormalized;
static const char* stage = "initialize";
static COLORREF color = RGB(255, 0, 0);

static LRESULT CALLBACK paint(HWND hwnd, UINT message, WPARAM w, LPARAM l) {
    if (message != WM_PAINT) return DefWindowProcW(hwnd, message, w, l);
    PAINTSTRUCT ps{};
    HDC dc = BeginPaint(hwnd, &ps);
    SetDCBrushColor(dc, color);
    FillRect(dc, &ps.rcPaint, static_cast<HBRUSH>(GetStockObject(DC_BRUSH)));
    EndPaint(hwnd, &ps);
    return 0;
}

struct Fixture {
    HWND hwnd{};
    HWND child{};
    const bool cloaked;
    explicit Fixture(bool hidden) : cloaked(hidden) {
        WNDCLASSW wc{};
        wc.lpfnWndProc = paint;
        wc.hInstance = GetModuleHandleW(nullptr);
        wc.lpszClassName = hidden ? L"YomoriCloakedWgc" : L"YomoriIsolatedWgc";
        winrt::check_bool(RegisterClassW(&wc));
        // Some WGC versions reject tool/no-activate styles. Use SW_SHOWNOACTIVATE at show time.
        hwnd = CreateWindowExW(0, hidden ? L"STATIC" : wc.lpszClassName, L"WGC test",
            WS_POPUP | WS_CLIPCHILDREN, 32, 32, 320, 180, nullptr, nullptr, wc.hInstance, nullptr);
        winrt::check_bool(hwnd != nullptr);
    }
    void show() {
        if (cloaked) {
            stage = "create-child";
            child = CreateWindowExW(0, L"YomoriCloakedWgc", L"", WS_CHILD | WS_VISIBLE,
                0, 0, 320, 180, hwnd, nullptr, GetModuleHandleW(nullptr), nullptr);
            winrt::check_bool(child != nullptr);
            stage = "cloak-before-show";
            const BOOL cloak = TRUE;
            check_hresult(DwmSetWindowAttribute(hwnd, DWMWA_CLOAK, &cloak, sizeof(cloak)));
        }
        ShowWindow(hwnd, SW_SHOWNOACTIVATE);
        verify();
    }
    ~Fixture() { if (hwnd) DestroyWindow(hwnd); }
    void verify() const {
        DWORD pid = 0;
        if (GetWindowThreadProcessId(hwnd, &pid) != GetCurrentThreadId() || pid != GetCurrentProcessId() ||
            !IsWindowVisible(hwnd)) throw std::runtime_error("not the original fixture window");
        if (cloaked) {
            DWORD state = 0;
            check_hresult(DwmGetWindowAttribute(hwnd, DWMWA_CLOAKED, &state, sizeof(state)));
            if (!(state & DWM_CLOAKED_APP) || GetParent(child) != hwnd ||
                GetWindowThreadProcessId(child, &pid) != GetCurrentThreadId() || pid != GetCurrentProcessId())
                throw std::runtime_error("lost DWM cloak or original child");
        }
    }
    GraphicsCaptureItem target() const {
        auto interop = winrt::get_activation_factory<GraphicsCaptureItem, IGraphicsCaptureItemInterop>();
        GraphicsCaptureItem item{nullptr};
        verify();
        check_hresult(interop->CreateForWindow(hwnd, winrt::guid_of<GraphicsCaptureItem>(), winrt::put_abi(item)));
        return item;
    }
    void draw(COLORREF next) const {
        verify();
        color = next;
        winrt::check_bool(RedrawWindow(cloaked ? child : hwnd, nullptr, nullptr, RDW_INVALIDATE | RDW_UPDATENOW));
    }
};

// Verify the z-order at the sample positions without reading desktop pixels.
struct Cover {
    HWND hwnd{};
    ~Cover() { if (hwnd) DestroyWindow(hwnd); }

    void show(const Fixture& window) {
        stage = "cover";
        window.verify();
        RECT rect{};
        winrt::check_bool(GetWindowRect(window.hwnd, &rect));
        // STATIC controls can be transparent to WindowFromPoint. Use an opaque popup instead.
        WNDCLASSW wc{};
        wc.lpfnWndProc = DefWindowProcW;
        wc.hInstance = GetModuleHandleW(nullptr);
        wc.hbrBackground = static_cast<HBRUSH>(GetStockObject(BLACK_BRUSH));
        wc.lpszClassName = L"YomoriWgcCover";
        winrt::check_bool(RegisterClassW(&wc));
        hwnd = CreateWindowExW(WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE, wc.lpszClassName, L"",
            WS_POPUP, rect.left, rect.top, rect.right - rect.left, rect.bottom - rect.top,
            nullptr, nullptr, wc.hInstance, nullptr);
        winrt::check_bool(hwnd != nullptr);
        winrt::check_bool(SetWindowPos(hwnd, HWND_TOP, 0, 0, 0, 0,
            SWP_SHOWWINDOW | SWP_NOACTIVATE | SWP_NOMOVE | SWP_NOSIZE));
        winrt::check_bool(RedrawWindow(hwnd, nullptr, nullptr, RDW_INVALIDATE | RDW_ERASE | RDW_UPDATENOW));
        check_hresult(DwmFlush());
        verify(window);
    }

    void verify(const Fixture& window) const {
        DWORD pid = 0, state = 0;
        RECT target{}, mask{};
        winrt::check_bool(GetWindowRect(window.hwnd, &target));
        winrt::check_bool(GetWindowRect(hwnd, &mask));
        check_hresult(DwmGetWindowAttribute(hwnd, DWMWA_CLOAKED, &state, sizeof(state)));
        if (GetWindowThreadProcessId(hwnd, &pid) != GetCurrentThreadId() || pid != GetCurrentProcessId() ||
            hwnd == window.hwnd || !IsWindowVisible(hwnd) || state || !EqualRect(&target, &mask))
            throw std::runtime_error("cover is not the visible test window");
        checkPoints(target, hwnd);
    }

    static void checkPoints(const RECT& rect, HWND expected) {
        for (LONG i = 1; i <= 3; ++i) {
            POINT point{rect.left + (rect.right - rect.left) * i / 4, rect.top + (rect.bottom - rect.top) / 2};
            if (WindowFromPoint(point) != expected) throw std::runtime_error("unexpected window at sample point");
        }
    }

    void remove(const Fixture& window) {
        stage = "remove-cover";
        verify(window);
        winrt::check_bool(DestroyWindow(hwnd));
        hwnd = nullptr;
        check_hresult(DwmFlush());
        window.verify();
        RECT rect{};
        winrt::check_bool(GetWindowRect(window.hwnd, &rect));
        checkPoints(rect, window.hwnd);
    }
};

struct Probe {
    com_ptr<ID3D11Device> device;
    com_ptr<ID3D11DeviceContext> context;
    com_ptr<ID3D11Texture2D> pixel;
    IDirect3DDevice bridge{nullptr};
    int64_t lastTime = -1;
    Probe() {
        stage = "device";
        check_hresult(D3D11CreateDevice(nullptr, D3D_DRIVER_TYPE_HARDWARE, nullptr,
            D3D11_CREATE_DEVICE_BGRA_SUPPORT, nullptr, 0, D3D11_SDK_VERSION, device.put(), nullptr, context.put()));
        auto dxgi = device.as<IDXGIDevice>();
        com_ptr<::IInspectable> inspectable;
        check_hresult(CreateDirect3D11DeviceFromDXGIDevice(dxgi.get(), inspectable.put()));
        bridge = inspectable.as<IDirect3DDevice>();
        D3D11_TEXTURE2D_DESC d{};
        d.Width = d.Height = d.MipLevels = d.ArraySize = d.SampleDesc.Count = 1;
        d.Format = DXGI_FORMAT_B8G8R8A8_UNORM;
        d.Usage = D3D11_USAGE_STAGING;
        d.CPUAccessFlags = D3D11_CPU_ACCESS_READ;
        check_hresult(device->CreateTexture2D(&d, nullptr, pixel.put()));
    }
    unsigned sample(ID3D11Texture2D* source, UINT x, UINT y) {
        D3D11_BOX box{x, y, 0, x + 1, y + 1, 1};
        context->CopySubresourceRegion(pixel.get(), 0, 0, 0, 0, source, 0, &box);
        D3D11_MAPPED_SUBRESOURCE mapped{};
        check_hresult(context->Map(pixel.get(), 0, D3D11_MAP_READ, 0, &mapped));
        unsigned value = 0;
        std::memcpy(&value, mapped.pData, sizeof(value));
        context->Unmap(pixel.get(), 0);
        return value & 0x00ffffff;
    }

    void expect(const Fixture& window, const Direct3D11CaptureFramePool& pool, SizeInt32& size,
                int width, int height, COLORREF fill, unsigned expected, const char* phase,
                const Cover* cover = nullptr) {
        stage = phase;
        ULONGLONG start = GetTickCount64(), repaint = 0;
        unsigned rejected = 0;
        while (GetTickCount64() - start < 10000) {
            MSG msg{};
            while (PeekMessageW(&msg, nullptr, 0, 0, PM_REMOVE)) DispatchMessageW(&msg);
            window.verify();
            if (cover) cover->verify(window);
            if (GetTickCount64() >= repaint) {
                window.draw(fill);
                repaint = GetTickCount64() + 80;
            }
            auto frame = pool.TryGetNextFrame();
            if (!frame) {
                MsgWaitForMultipleObjectsEx(0, nullptr, 10, QS_ALLINPUT, MWMO_INPUTAVAILABLE);
                continue;
            }
            auto content = frame.ContentSize();
            if (content.Width != width || content.Height != height) {
                frame.Close();
                ++rejected;
                continue;
            }
            if (size.Width != width || size.Height != height) {
                // Do not sample the old surface or hold it over Recreate.
                frame.Close();
                pool.Recreate(bridge, format, 2, content);
                size = content;
                repaint = 0;
                std::printf("WGC pool recreated %dx%d\n", width, height);
                continue;
            }
            auto stamp = frame.SystemRelativeTime().count();
            com_ptr<ID3D11Texture2D> source;
            check_hresult(frame.Surface().as<Access>()->GetInterface(IID_PPV_ARGS(source.put())));
            D3D11_TEXTURE2D_DESC d{};
            source->GetDesc(&d);
            unsigned matches = 0;
            if (d.Width == UINT(width) && d.Height == UINT(height) && d.Format == DXGI_FORMAT_B8G8R8A8_UNORM && stamp > lastTime) {
                // Allow the cursor to cover one position. Only sample the fixture's known colors.
                for (UINT i = 1; i <= 3; ++i)
                    if (sample(source.get(), d.Width * i / 4, d.Height / 2) == expected) ++matches;
            }
            source = nullptr;
            frame.Close();
            if (matches >= 2) {
                if (cover) cover->verify(window);
                lastTime = stamp;
                std::printf("WGC %s %dx%d rgb=%06X stamp=%lld matches=%u rejected=%u elapsed_ms=%llu\n",
                    phase, width, height, expected, static_cast<long long>(stamp), matches, rejected, GetTickCount64() - start);
                return;
            }
            ++rejected;
        }
        throw std::runtime_error("no matching fresh pixels within 10s");
    }

    void attach(const Fixture& window, bool reopen) {
        stage = "create-item";
        auto item = window.target();
        auto size = item.Size();
        stage = "frame-pool";
        auto pool = Direct3D11CaptureFramePool::CreateFreeThreaded(bridge, format, 2, size);
        auto session = pool.CreateCaptureSession(item);
        stage = "start";
        session.StartCapture();
        try {
            if (!reopen) {
                expect(window, pool, size, 320, 180, RGB(255, 0, 0), 0xff0000, "first");
                window.verify();
                winrt::check_bool(SetWindowPos(window.hwnd, nullptr, 0, 0, 480, 270,
                    SWP_NOACTIVATE | SWP_NOMOVE | SWP_NOZORDER));
                if (window.cloaked)
                    winrt::check_bool(SetWindowPos(window.child, nullptr, 0, 0, 480, 270,
                        SWP_NOACTIVATE | SWP_NOMOVE | SWP_NOZORDER));
                expect(window, pool, size, 480, 270, RGB(0, 255, 0), 0x00ff00, "resized");
                if (!window.cloaked) {
                    Cover cover;
                    cover.show(window);
                    expect(window, pool, size, 480, 270, RGB(0, 255, 255), 0x00ffff, "covered", &cover);
                    cover.remove(window);
                    expect(window, pool, size, 480, 270, RGB(255, 0, 255), 0xff00ff, "uncovered");
                }
            } else {
                expect(window, pool, size, 480, 270, RGB(0, 0, 255), 0x0000ff, "reattached");
            }
        } catch (...) {
            session.Close();
            pool.Close();
            throw;
        }
        stage = "stop";
        session.Close();
        pool.Close();
        check_hresult(device->GetDeviceRemovedReason());
        std::printf("WGC session and pool closed generation=%d\n", reopen ? 2 : 1);
    }
};

static void exercise(bool cloaked) {
    stage = "window";
    Fixture window(cloaked);
    window.show();
    window.draw(RGB(255, 0, 0));
    std::printf("WGC fixture pid=%lu hwnd=%p child=%p cloaked=%d\n", GetCurrentProcessId(),
        static_cast<void*>(window.hwnd), static_cast<void*>(window.child), int(cloaked));
    Probe probe;
    probe.attach(window, false);
    window.draw(RGB(255, 255, 0));
    probe.attach(window, true);
    probe.bridge.Close();
    window.verify();
    winrt::check_bool(DestroyWindow(window.hwnd));
    window.hwnd = nullptr;
    if (window.child && IsWindow(window.child)) throw std::runtime_error("child window survived teardown");
    std::printf("WGC released cloaked=%d\n", int(cloaked));
}

int main(int argc, char**) {
    if (argc != 1) return 1;
    try {
        winrt::init_apartment(winrt::apartment_type::multi_threaded);
        if (!GraphicsCaptureSession::IsSupported()) {
            std::puts("LIMITED WGC unsupported on this runner");
            return 2;
        }
        SetThreadDpiAwarenessContext(DPI_AWARENESS_CONTEXT_PER_MONITOR_AWARE_V2);
        exercise(false);
        exercise(true);
        std::puts("PASS WGC fixture: visible and cloaked, first, resize, cover, uncover, stop, reattach, release");
        return 0;
    } catch (winrt::hresult_error const& error) {
        const auto code = error.code();
        std::printf("WGC stage=%s HRESULT=0x%08X\n", stage, static_cast<unsigned>(code));
        if ((!std::strcmp(stage, "create-item") || !std::strcmp(stage, "start")) && code == E_ACCESSDENIED) {
            std::puts("LIMITED WGC access denied by runner");
            return 2;
        }
    } catch (std::exception const& error) {
        std::printf("WGC stage=%s failure=%s\n", stage, error.what());
    }
    return 1;
}
