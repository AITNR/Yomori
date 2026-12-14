#include "../tools/frame-sdk/window_pipe.hpp"

#include <cstdlib>
#include <thread>
#include <vector>

#define CHECK(condition) do { \
    if (!(condition)) { \
        std::fprintf(stderr, "window_pipe_checks:%d: %s\n", __LINE__, #condition); \
        std::abort(); \
    } \
} while (false)

using yomori::window_pipe;
using yomori::window_pipe_code;
using yomori::window_pipe_diagnostic;
using yomori::window_pipe_error;

static void save_log(const window_pipe_diagnostic& row, void* context) {
    static_cast<std::vector<window_pipe_diagnostic>*>(context)->push_back(row);
}

// Instantiate read() in the build even on a runner without an eligible GPU source.
[[maybe_unused]] static void read_one(window_pipe& reader) {
    reader.read([](ID3D11Device1*, ID3D11DeviceContext*, ID3D11Texture2D*) {});
}

static void expect_failure(const std::string& name, DWORD pid, uint64_t started, const std::string& proof,
                           const char* phase, const char* operation, window_pipe_code kind, uint32_t code) {
    std::vector<window_pipe_diagnostic> rows;
    bool rejected = false;
    try {
        window_pipe reader(name, pid, started, proof, 1, 1, 1, save_log, &rows);
    } catch (const window_pipe_error& error) {
        rejected = true;
        const auto& event = error.diagnostic;
        CHECK(std::strcmp(event.phase, phase) == 0);
        if (operation) CHECK(std::strcmp(event.operation, operation) == 0);
        CHECK(event.kind == kind && event.code == code && event.peer_pid == pid);
        CHECK(std::strstr(error.what(), proof.c_str()) == nullptr);
        CHECK(std::strstr(error.what(), name.c_str()) == nullptr);
    }
    CHECK(rejected && rows.size() == 1);
    CHECK(std::strcmp(rows[0].phase, phase) == 0 && rows[0].kind == kind && rows[0].code == code);
    if (operation) CHECK(std::strcmp(rows[0].operation, operation) == 0);
}

static void expect_read_timeout(const std::string& name, DWORD pid, uint64_t started, const std::string& proof) {
    const std::string path = "\\\\.\\pipe\\" + name;
    HANDLE server = CreateNamedPipeA(path.c_str(), PIPE_ACCESS_DUPLEX | FILE_FLAG_OVERLAPPED,
        PIPE_TYPE_BYTE | PIPE_READMODE_BYTE | PIPE_WAIT, 1, 4096, 4096, 0, nullptr);
    HANDLE io_event = CreateEventW(nullptr, TRUE, FALSE, nullptr);
    HANDLE finish = CreateEventW(nullptr, TRUE, FALSE, nullptr);
    CHECK(server != INVALID_HANDLE_VALUE && io_event && finish);
    std::thread peer([&] {
        OVERLAPPED io{};
        io.hEvent = io_event;
        if (!ConnectNamedPipe(server, &io)) {
            DWORD error = GetLastError();
            CHECK(error == ERROR_PIPE_CONNECTED || error == ERROR_IO_PENDING);
            if (error == ERROR_IO_PENDING) {
                CHECK(WaitForSingleObject(io_event, 4000) == WAIT_OBJECT_0);
                DWORD unused{};
                CHECK(GetOverlappedResult(server, &io, &unused, FALSE));
            }
        }
        CHECK(ResetEvent(io_event));
        io = {};
        io.hEvent = io_event;
        BYTE handshake[32]{};
        DWORD got = 0;
        if (!ReadFile(server, handshake, sizeof handshake, &got, &io)) {
            CHECK(GetLastError() == ERROR_IO_PENDING);
            CHECK(WaitForSingleObject(io_event, 4000) == WAIT_OBJECT_0);
            CHECK(GetOverlappedResult(server, &io, &got, FALSE));
        }
        CHECK(got == sizeof handshake);
        SecureZeroMemory(handshake, sizeof handshake);
        // Hold the pipe open without returning texture names.
        CHECK(WaitForSingleObject(finish, 12000) == WAIT_OBJECT_0);
    });
    expect_failure(name, pid, started, proof, "read_texture_names", nullptr, window_pipe_code::wait, WAIT_TIMEOUT);
    CHECK(SetEvent(finish));
    peer.join();
    CHECK(CloseHandle(finish));
    CHECK(CloseHandle(io_event));
    CHECK(CloseHandle(server));
}

int main() {
    DWORD pid = GetCurrentProcessId();
    FILETIME now{};
    GetSystemTimePreciseAsFileTime(&now);
    char suffix[33]{};
    std::snprintf(suffix, sizeof suffix, "%08lx%08lx%08lx%08lx", pid, now.dwHighDateTime,
                  now.dwLowDateTime, static_cast<unsigned long>(GetTickCount64()));
    const std::string name = "YomoriFrames_" + std::string(suffix);
    const std::string proof(64, 'A');

    FILETIME birth{}, end{}, kernel{}, user{};
    CHECK(GetProcessTimes(GetCurrentProcess(), &birth, &end, &kernel, &user));
    const uint64_t started = (uint64_t(birth.dwHighDateTime) << 32) | birth.dwLowDateTime;
    expect_failure("invalid-name", pid, started, proof, "open", "invalid_pipe_name", window_pipe_code::protocol, 0);
    expect_failure(name, pid, started, proof, "open", "CreateFileA", window_pipe_code::win32, ERROR_FILE_NOT_FOUND);

    const std::string path = "\\\\.\\pipe\\" + name;
    HANDLE server = CreateNamedPipeA(path.c_str(), PIPE_ACCESS_DUPLEX,
        PIPE_TYPE_BYTE | PIPE_READMODE_BYTE | PIPE_WAIT, 1, 4096, 4096, 0, nullptr);
    CHECK(server != INVALID_HANDLE_VALUE);
    expect_failure(name, pid + 1, started, proof, "verify_peer", "pid_mismatch", window_pipe_code::protocol, 0);
    if (!CloseHandle(server)) return 1;
    expect_read_timeout(name, pid, started, proof);
    std::puts("Window pipe diagnostics checks passed.");
}
