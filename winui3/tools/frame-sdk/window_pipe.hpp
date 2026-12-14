#pragma once
// Window v2: add access="observe" and optionally window_ref inside open.window.
// Re-list after stop/reconnect. Never pass control, tickets or leases to this pipe.
// window_pipe_v1 handshake and the 25-byte borrow/return ticket are unchanged.
// C++17, Windows x64. Link dxgi.lib and d3d11.lib. Single-threaded, one instance per open.
#include <windows.h>
#include <d3d11_1.h>
#include <dxgi1_2.h>
#include <wrl/client.h>
#include <cstdint>
#include <cstring>
#include <stdexcept>
#include <string>
#include <string_view>

namespace yomori {
using Microsoft::WRL::ComPtr;
struct frame_stamp { int64_t version, sequence, captured_ms; };

class window_pipe final {
    struct handle {
        HANDLE h = nullptr;
        handle() = default;
        handle(const handle&) = delete;
        handle& operator=(const handle&) = delete;
        void reset() { if (h && h != INVALID_HANDLE_VALUE) CloseHandle(h); h = nullptr; }
        ~handle() { reset(); }
    } pipe_, event_;
    ComPtr<ID3D11Device1> device_;
    ComPtr<ID3D11DeviceContext> context_;
    ComPtr<ID3D11Texture2D> textures_[2];
    ComPtr<IDXGIKeyedMutex> mutexes_[2];
    frame_stamp previous_{};
    bool busy_ = false;
    static void check(bool ok) { if (!ok) throw std::runtime_error("Yomori window pipe rejected or closed"); }
    static uint64_t ticks(FILETIME t) { return (uint64_t(t.dwHighDateTime) << 32) | t.dwLowDateTime; }
    static bool fresh(int64_t ms) {
        FILETIME ft{}; GetSystemTimePreciseAsFileTime(&ft);
        auto now = int64_t(ticks(ft) / 10000) - 11644473600000LL;
        return ms > 0 && ms <= now && now - ms < 5000;
    }
    void transfer(bool writing, void* bytes, DWORD size) {
        auto cursor = static_cast<BYTE*>(bytes);
        const auto deadline = GetTickCount64() + 6000;
        while (size) {
            OVERLAPPED ov{}; ov.hEvent = event_.h;
            check(ResetEvent(event_.h) != 0);
            DWORD count = 0;
            BOOL done = writing ? WriteFile(pipe_.h, cursor, size, &count, &ov) : ReadFile(pipe_.h, cursor, size, &count, &ov);
            if (!done) {
                check(GetLastError() == ERROR_IO_PENDING);
                auto now = GetTickCount64();
                if (now >= deadline || WaitForSingleObject(event_.h, DWORD(deadline - now)) != WAIT_OBJECT_0) {
                    CancelIoEx(pipe_.h, &ov); GetOverlappedResult(pipe_.h, &ov, &count, TRUE); check(false);
                }
                check(GetOverlappedResult(pipe_.h, &ov, &count, FALSE) != 0);
            }
            check(count && count <= size); cursor += count; size -= count;
        }
    }
public:
    // Validate MCP protocol, channel, generation, format and expected LUID before calling.
    window_pipe(const std::string& name, DWORD pid, uint64_t started, const std::string& hex,
                int64_t luid, UINT width, UINT height) {
        check(name.size() == 45 && name.compare(0, 13, "YomoriFrames_") == 0 &&
              name.find_first_not_of("0123456789abcdef", 13) == std::string::npos && hex.size() == 64);
        check(pid && started && luid && width && height && width <= 8192 && height <= 8192 && uint64_t(width)*height <= 16777216);
        event_.h = CreateEventW(nullptr, TRUE, FALSE, nullptr); check(event_.h != nullptr);
        pipe_.h = CreateFileA(("\\\\.\\pipe\\" + name).c_str(), GENERIC_READ | GENERIC_WRITE, 0, nullptr,
                              OPEN_EXISTING, FILE_FLAG_OVERLAPPED | SECURITY_SQOS_PRESENT | SECURITY_IDENTIFICATION, nullptr);
        DWORD actual{}, session{}, local{};
        check(pipe_.h != INVALID_HANDLE_VALUE && GetNamedPipeServerProcessId(pipe_.h, &actual) && actual == pid &&
              GetNamedPipeServerSessionId(pipe_.h, &session) && ProcessIdToSessionId(GetCurrentProcessId(), &local) && session == local);
        handle process; process.h = OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, FALSE, pid);
        FILETIME birth{}, end{}, k{}, u{};
        check(process.h && GetProcessTimes(process.h, &birth, &end, &k, &u) && ticks(birth) == started && !ticks(end));
        BYTE proof[32]{};
        for (size_t i=0; i<64; ++i) {
            auto n = std::string_view("0123456789ABCDEF").find(hex[i]); check(n < 16);
            proof[i/2] = BYTE(proof[i/2]*16 + n);
        }
        transfer(true, proof, 32); SecureZeroMemory(proof, sizeof proof);
        char raw[64]; transfer(false, raw, 64);
        std::string slots(raw, 64);
        check(slots.find_first_not_of("0123456789abcdef") == std::string::npos && slots.substr(0,32) != slots.substr(32));
        ComPtr<IDXGIFactory1> factory; check(SUCCEEDED(CreateDXGIFactory1(IID_PPV_ARGS(&factory))));
        for (UINT i=0;;++i) {
            ComPtr<IDXGIAdapter1> adapter; check(factory->EnumAdapters1(i, &adapter) == S_OK);
            DXGI_ADAPTER_DESC1 d{}; check(SUCCEEDED(adapter->GetDesc1(&d)));
            if ((uint64_t(DWORD(d.AdapterLuid.HighPart)) << 32 | d.AdapterLuid.LowPart) != uint64_t(luid)) continue;
            check(!(d.Flags & DXGI_ADAPTER_FLAG_SOFTWARE));
            ComPtr<ID3D11Device> base;
            check(SUCCEEDED(D3D11CreateDevice(adapter.Get(), D3D_DRIVER_TYPE_UNKNOWN, nullptr, D3D11_CREATE_DEVICE_BGRA_SUPPORT,
                  nullptr, 0, D3D11_SDK_VERSION, &base, nullptr, &context_)) && SUCCEEDED(base.As(&device_)));
            break;
        }
        for (int i=0;i<2;++i) {
            auto suffix = slots.substr(i*32,32);
            auto resource = L"Local\\YomoriRead_" + std::wstring(suffix.begin(),suffix.end());
            check(SUCCEEDED(device_->OpenSharedResourceByName(resource.c_str(), DXGI_SHARED_RESOURCE_READ, IID_PPV_ARGS(&textures_[i]))));
            D3D11_TEXTURE2D_DESC d{}; textures_[i]->GetDesc(&d);
            check(d.Width == width && d.Height == height && d.MipLevels == 1 && d.ArraySize == 1 && d.SampleDesc.Count == 1 &&
                  d.Format == DXGI_FORMAT_B8G8R8A8_UNORM && d.Usage == D3D11_USAGE_DEFAULT && !d.CPUAccessFlags && SUCCEEDED(textures_[i].As(&mutexes_[i])));
        }
    }
    // Callback must be synchronous. Copy into a private texture for subsequent work.
    // Only commit results after read() returns successfully. Never retain borrowed pointers.
    template<class Consumer> frame_stamp read(Consumer consume) {
        check(!busy_ && pipe_.h); busy_ = true;
        try {
            BYTE cmd=1, packet[25]; transfer(true,&cmd,1); transfer(false,packet,25);
            frame_stamp stamp{}; static_assert(sizeof stamp == 24); std::memcpy(&stamp,packet+1,24);
            auto i=packet[0]; check(i<2 && stamp.version>previous_.version && stamp.sequence>previous_.sequence && fresh(stamp.captured_ms));
            auto m=mutexes_[i].Get(); check(m->AcquireSync(1,1000)==S_OK);
            try { consume(device_.Get(),context_.Get(),textures_[i].Get()); }
            catch (...) { context_->Flush(); m->ReleaseSync(0); throw; }
            context_->Flush(); check(m->ReleaseSync(0)==S_OK && device_->GetDeviceRemovedReason()==S_OK);
            transfer(true,packet,25); transfer(false,&cmd,1); check(cmd==1 && fresh(stamp.captured_ms));
            busy_=false; return previous_=stamp;
        } catch (...) { pipe_.reset(); throw; }
    }
};
} // namespace yomori
