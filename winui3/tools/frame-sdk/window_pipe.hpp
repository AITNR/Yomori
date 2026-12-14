#pragma once
// Window v2: add access="observe" and optionally window_ref inside open.window.
// Re-list after stop/reconnect. Never pass control, tickets or leases to this pipe.
// window_pipe_v1 handshake and the 25-byte borrow/return ticket are unchanged.
// C++17, Windows x64. Link dxgi.lib and d3d11.lib. Single-threaded, one instance per open.
#include <windows.h>
#include <d3d11_1.h>
#include <dxgi1_2.h>
#include <wrl/client.h>
#include <cstdio>
#include <cstdint>
#include <cstring>
#include <stdexcept>
#include <string>
#include <string_view>

namespace yomori {
using Microsoft::WRL::ComPtr;
struct frame_stamp { int64_t version, sequence, captured_ms; };

enum class window_pipe_code { protocol, win32, wait, hresult, exception };

struct window_pipe_diagnostic {
    const char* phase;
    const char* operation;
    window_pipe_code kind;
    uint32_t code;
    DWORD client_pid;
    DWORD peer_pid;

    void format(char (&text)[256]) const noexcept {
        const char* field = "protocol";
        switch (kind) {
            case window_pipe_code::win32: field = "win32"; break;
            case window_pipe_code::wait: field = "wait"; break;
            case window_pipe_code::hresult: field = "hresult"; break;
            case window_pipe_code::exception: field = "exception"; break;
            case window_pipe_code::protocol: break;
        }
        std::snprintf(text, sizeof text,
            "[yomori-window-pipe] pid=%lu peer_pid=%lu phase=%s operation=%s %s=0x%08lX\n",
            static_cast<unsigned long>(client_pid), static_cast<unsigned long>(peer_pid), phase, operation,
            field, static_cast<unsigned long>(code));
    }
};

class window_pipe_error final : public std::runtime_error {
    static std::string message(const window_pipe_diagnostic& diagnostic) {
        char text[256]{};
        diagnostic.format(text);
        return text;
    }
public:
    const window_pipe_diagnostic diagnostic;
    explicit window_pipe_error(window_pipe_diagnostic value) : std::runtime_error(message(value)), diagnostic(value) {}
};

// The optional sink runs synchronously. Its context must outlive the reader.
using window_pipe_log = void (*)(const window_pipe_diagnostic&, void*);

class window_pipe final {
    struct reporter {
        DWORD peer;
        window_pipe_log sink;
        void* context;

        window_pipe_diagnostic evidence(const char* phase, const char* operation, window_pipe_code kind, uint32_t code) const noexcept {
            return {phase, operation, kind, code, GetCurrentProcessId(), peer};
        }
        static void fallback(const window_pipe_diagnostic& diagnostic) noexcept {
            char text[256]{};
            diagnostic.format(text);
            if (std::fputs(text, stderr) == EOF || std::fflush(stderr) == EOF) OutputDebugStringA(text);
        }
        void write(const window_pipe_diagnostic& diagnostic) const noexcept {
            if (sink) {
                try { sink(diagnostic, context); return; }
                catch (...) { fallback(evidence("diagnostics", "log_callback", window_pipe_code::exception, 0)); }
            }
            fallback(diagnostic);
        }
    } log_;
    struct handle {
        HANDLE h = nullptr;
        const reporter& log;
        const char* phase;
        handle(const reporter& diagnostics, const char* name) noexcept : log(diagnostics), phase(name) {}
        handle(const handle&) = delete;
        handle& operator=(const handle&) = delete;
        void reset() noexcept {
            HANDLE current = h;
            h = nullptr;
            if (current && current != INVALID_HANDLE_VALUE && !CloseHandle(current))
                log.write(log.evidence(phase, "CloseHandle", window_pipe_code::win32, GetLastError()));
        }
        ~handle() { reset(); }
    } pipe_, event_;
    ComPtr<ID3D11Device1> device_;
    ComPtr<ID3D11DeviceContext> context_;
    ComPtr<ID3D11Texture2D> textures_[2];
    ComPtr<IDXGIKeyedMutex> mutexes_[2];
    frame_stamp previous_{};
    bool busy_ = false;
    [[noreturn]] void fail(const char* phase, const char* operation, window_pipe_code kind, uint32_t code = 0) const {
        auto diagnostic = log_.evidence(phase, operation, kind, code);
        log_.write(diagnostic);
        throw window_pipe_error(diagnostic);
    }
    void require(bool ok, const char* phase, const char* operation) const {
        if (!ok) fail(phase, operation, window_pipe_code::protocol);
    }
    void check_win32(bool ok, const char* phase, const char* api) const {
        if (!ok) fail(phase, api, window_pipe_code::win32, GetLastError());
    }
    void check_hresult(HRESULT result, const char* phase, const char* api) const {
        if (FAILED(result)) fail(phase, api, window_pipe_code::hresult, static_cast<uint32_t>(result));
    }
    void check_s_ok(HRESULT result, const char* phase, const char* api) const {
        if (result != S_OK) fail(phase, api, window_pipe_code::hresult, static_cast<uint32_t>(result));
    }
    static uint64_t ticks(FILETIME t) { return (uint64_t(t.dwHighDateTime) << 32) | t.dwLowDateTime; }
    static bool fresh(int64_t ms) {
        FILETIME ft{}; GetSystemTimePreciseAsFileTime(&ft);
        auto now = int64_t(ticks(ft) / 10000) - 11644473600000LL;
        return ms > 0 && ms <= now && now - ms < 5000;
    }
    void transfer(const char* phase, bool writing, void* bytes, DWORD size) {
        auto cursor = static_cast<BYTE*>(bytes);
        const auto deadline = GetTickCount64() + 6000;
        while (size) {
            OVERLAPPED ov{}; ov.hEvent = event_.h;
            check_win32(ResetEvent(event_.h) != 0, phase, "ResetEvent");
            DWORD count = 0;
            BOOL done = writing ? WriteFile(pipe_.h, cursor, size, &count, &ov) : ReadFile(pipe_.h, cursor, size, &count, &ov);
            if (!done) {
                auto code = GetLastError();
                if (code != ERROR_IO_PENDING) fail(phase, writing ? "WriteFile" : "ReadFile", window_pipe_code::win32, code);
                auto now = GetTickCount64();
                DWORD wait = now >= deadline ? WAIT_TIMEOUT : WaitForSingleObject(event_.h, DWORD(deadline - now));
                if (wait != WAIT_OBJECT_0) {
                    const auto wait_kind = wait == WAIT_FAILED ? window_pipe_code::win32 : window_pipe_code::wait;
                    const auto wait_code = wait == WAIT_FAILED ? GetLastError() : wait;
                    const char* wait_api = now >= deadline ? "deadline" : "WaitForSingleObject";
                    const DWORD cancel_code = CancelIoEx(pipe_.h, &ov) ? ERROR_SUCCESS : GetLastError();
                    // The kernel must finish with the stack OVERLAPPED before this call exits.
                    const DWORD drain_code = GetOverlappedResult(pipe_.h, &ov, &count, TRUE) ? ERROR_SUCCESS : GetLastError();
                    if (cancel_code != ERROR_SUCCESS && cancel_code != ERROR_NOT_FOUND)
                        log_.write(log_.evidence(phase, "CancelIoEx", window_pipe_code::win32, cancel_code));
                    if (drain_code != ERROR_SUCCESS && drain_code != ERROR_OPERATION_ABORTED)
                        log_.write(log_.evidence(phase, "GetOverlappedResult_drain", window_pipe_code::win32, drain_code));
                    fail(phase, wait_api, wait_kind, wait_code);
                }
                check_win32(GetOverlappedResult(pipe_.h, &ov, &count, FALSE) != 0, phase, "GetOverlappedResult");
            }
            require(count != 0, phase, "empty_transfer");
            require(count <= size, phase, "invalid_byte_count");
            cursor += count;
            size -= count;
        }
    }
public:
    // Validate MCP protocol, channel, generation, format and expected LUID before calling.
    window_pipe(const std::string& name, DWORD pid, uint64_t started, const std::string& hex,
                int64_t luid, UINT width, UINT height, window_pipe_log sink = nullptr, void* log_context = nullptr)
        : log_{pid, sink, log_context}, pipe_(log_, "close_pipe"), event_(log_, "close_io_event") {
        require(name.size() == 45 && name.compare(0, 13, "YomoriFrames_") == 0 &&
                name.find_first_not_of("0123456789abcdef", 13) == std::string::npos, "open", "invalid_pipe_name");
        require(hex.size() == 64, "open", "invalid_proof_length");
        require(pid && started, "open", "invalid_peer_identity");
        require(luid && width && height && width <= 8192 && height <= 8192 && uint64_t(width) * height <= 16777216,
                "open", "invalid_frame_layout");
        event_.h = CreateEventW(nullptr, TRUE, FALSE, nullptr);
        check_win32(event_.h != nullptr, "open", "CreateEventW");
        const std::string path = "\\\\.\\pipe\\" + name;
        pipe_.h = CreateFileA(path.c_str(), GENERIC_READ | GENERIC_WRITE, 0, nullptr,
                              OPEN_EXISTING, FILE_FLAG_OVERLAPPED | SECURITY_SQOS_PRESENT | SECURITY_IDENTIFICATION, nullptr);
        check_win32(pipe_.h != INVALID_HANDLE_VALUE, "open", "CreateFileA");
        DWORD actual{}, session{}, local{};
        check_win32(GetNamedPipeServerProcessId(pipe_.h, &actual) != 0, "verify_peer", "GetNamedPipeServerProcessId");
        require(actual == pid, "verify_peer", "pid_mismatch");
        check_win32(GetNamedPipeServerSessionId(pipe_.h, &session) != 0, "verify_peer", "GetNamedPipeServerSessionId");
        check_win32(ProcessIdToSessionId(GetCurrentProcessId(), &local) != 0, "verify_peer", "ProcessIdToSessionId");
        require(session == local, "verify_peer", "session_mismatch");
        handle process(log_, "close_peer_process");
        process.h = OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, FALSE, pid);
        check_win32(process.h != nullptr, "verify_peer", "OpenProcess");
        FILETIME birth{}, end{}, k{}, u{};
        check_win32(GetProcessTimes(process.h, &birth, &end, &k, &u) != 0, "verify_peer", "GetProcessTimes");
        require(ticks(birth) == started && !ticks(end), "verify_peer", "process_replaced_or_exited");
        {
            struct proof_bytes {
                BYTE bytes[32]{};
                ~proof_bytes() { SecureZeroMemory(bytes, sizeof bytes); }
            } proof;
            for (size_t i = 0; i < hex.size(); ++i) {
                auto n = std::string_view("0123456789ABCDEF").find(hex[i]);
                require(n < 16, "send_proof", "invalid_proof_encoding");
                proof.bytes[i / 2] = BYTE(proof.bytes[i / 2] * 16 + n);
            }
            transfer("send_proof", true, proof.bytes, sizeof proof.bytes);
        }
        char raw[64];
        transfer("read_texture_names", false, raw, sizeof raw);
        std::string slots(raw, 64);
        require(slots.find_first_not_of("0123456789abcdef") == std::string::npos && slots.substr(0, 32) != slots.substr(32),
                "read_texture_names", "invalid_texture_names");
        ComPtr<IDXGIFactory1> factory;
        check_hresult(CreateDXGIFactory1(IID_PPV_ARGS(&factory)), "open_device", "CreateDXGIFactory1");
        for (UINT i = 0; ; ++i) {
            ComPtr<IDXGIAdapter1> adapter;
            check_s_ok(factory->EnumAdapters1(i, &adapter), "open_device", "IDXGIFactory1::EnumAdapters1");
            DXGI_ADAPTER_DESC1 d{};
            check_hresult(adapter->GetDesc1(&d), "open_device", "IDXGIAdapter1::GetDesc1");
            if ((uint64_t(DWORD(d.AdapterLuid.HighPart)) << 32 | d.AdapterLuid.LowPart) != uint64_t(luid)) continue;
            require(!(d.Flags & DXGI_ADAPTER_FLAG_SOFTWARE), "open_device", "software_adapter");
            ComPtr<ID3D11Device> base;
            check_hresult(D3D11CreateDevice(adapter.Get(), D3D_DRIVER_TYPE_UNKNOWN, nullptr, D3D11_CREATE_DEVICE_BGRA_SUPPORT,
                  nullptr, 0, D3D11_SDK_VERSION, &base, nullptr, &context_), "open_device", "D3D11CreateDevice");
            check_hresult(base.As(&device_), "open_device", "QueryInterface_ID3D11Device1");
            break;
        }
        for (int i = 0; i < 2; ++i) {
            const char* phase = i == 0 ? "open_texture_0" : "open_texture_1";
            auto suffix = slots.substr(i * 32, 32);
            auto resource = L"Local\\YomoriRead_" + std::wstring(suffix.begin(),suffix.end());
            check_hresult(device_->OpenSharedResourceByName(resource.c_str(), DXGI_SHARED_RESOURCE_READ, IID_PPV_ARGS(&textures_[i])),
                          phase, "OpenSharedResourceByName");
            D3D11_TEXTURE2D_DESC d{};
            textures_[i]->GetDesc(&d);
            require(d.Width == width && d.Height == height && d.MipLevels == 1 && d.ArraySize == 1 && d.SampleDesc.Count == 1 &&
                    d.Format == DXGI_FORMAT_B8G8R8A8_UNORM && d.Usage == D3D11_USAGE_DEFAULT && !d.CPUAccessFlags,
                    phase, "texture_layout_mismatch");
            check_hresult(textures_[i].As(&mutexes_[i]), phase, "QueryInterface_IDXGIKeyedMutex");
        }
    }
    // Callback must be synchronous. Copy into a private texture for subsequent work.
    // Only commit results after read() returns successfully. Never retain borrowed pointers.
    template<class Consumer> frame_stamp read(Consumer consume) {
        require(pipe_.h != nullptr, "borrow", "pipe_closed");
        require(!busy_, "borrow", "reader_busy");
        busy_ = true;
        try {
            BYTE cmd = 1, packet[25];
            transfer("request_frame", true, &cmd, 1);
            transfer("read_ticket", false, packet, sizeof packet);
            frame_stamp stamp{};
            static_assert(sizeof stamp == 24);
            std::memcpy(&stamp, packet + 1, sizeof stamp);
            auto i = packet[0];
            require(i < 2, "read_ticket", "invalid_slot");
            require(stamp.version > previous_.version && stamp.sequence > previous_.sequence, "read_ticket", "non_monotonic_frame");
            require(fresh(stamp.captured_ms), "read_ticket", "stale_frame");
            auto m = mutexes_[i].Get();
            check_s_ok(m->AcquireSync(1, 1000), "borrow", "IDXGIKeyedMutex::AcquireSync");
            try { consume(device_.Get(),context_.Get(),textures_[i].Get()); }
            catch (...) {
                context_->Flush();
                auto release = m->ReleaseSync(0);
                auto device = device_->GetDeviceRemovedReason();
                log_.write(log_.evidence("borrow", "consumer_callback", window_pipe_code::exception, 0));
                if (release != S_OK)
                    log_.write(log_.evidence("cleanup_frame", "IDXGIKeyedMutex::ReleaseSync", window_pipe_code::hresult, static_cast<uint32_t>(release)));
                if (device != S_OK)
                    log_.write(log_.evidence("cleanup_frame", "GetDeviceRemovedReason", window_pipe_code::hresult, static_cast<uint32_t>(device)));
                throw;
            }
            context_->Flush();
            auto release = m->ReleaseSync(0);
            auto device = device_->GetDeviceRemovedReason();
            if (release != S_OK && device != S_OK)
                log_.write(log_.evidence("return_frame", "GetDeviceRemovedReason", window_pipe_code::hresult, static_cast<uint32_t>(device)));
            check_s_ok(release, "return_frame", "IDXGIKeyedMutex::ReleaseSync");
            check_s_ok(device, "return_frame", "GetDeviceRemovedReason");
            transfer("return_ticket", true, packet, sizeof packet);
            transfer("read_return_ack", false, &cmd, 1);
            require(cmd == 1, "read_return_ack", "invalid_acknowledgement");
            require(fresh(stamp.captured_ms), "read_return_ack", "stale_frame");
            busy_ = false;
            return previous_ = stamp;
        } catch (...) {
            pipe_.reset();
            busy_ = false;
            throw;
        }
    }
};
} // namespace yomori
