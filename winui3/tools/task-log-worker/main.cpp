#include <windows.h>

#include <cstdint>
#include <cstring>
#include <exception>
#include <limits>
#include <string>
#include <vector>

namespace {

constexpr int32_t kReady = 0x594f4d47;
constexpr int32_t kMaxTokens = 768;
constexpr int32_t kSequenceWidth = 16;
constexpr int32_t kKeywordWidth = 3;
constexpr int32_t kErrorCapacity = 1024;
constexpr int32_t kDeviceCapacity = 512;
constexpr wchar_t kModelDirectoryVariable[] = L"YOMORI_TASK_LOG_MODEL_DIR";
constexpr wchar_t kCorrelationVariable[] = L"YOMORI_TASK_LOG_WORKER_CORRELATION";
constexpr wchar_t kDllName[] = L"minibicross-tasklog.dll";
constexpr wchar_t kModelName[] = L"model.gguf";
constexpr const char * kDeviceName = "Vulkan0";
constexpr char kStatusPrefix[] = "Yomori GPU log model: ";
constexpr char kBackendName[] = "miniyuanyuan-15f-vulkan";
constexpr int32_t kGpuLayers = 99;

using CreateFn = void * (*)(const char *, const char *, int32_t, char *, int32_t);
using DestroyFn = void (*)(void *);
using EvalFn = int32_t (*)(void *, const int32_t *, int32_t, float *, float *, char *, int32_t);
using DeviceInfoFn = int32_t (*)(void *, char *, int32_t);

enum class Stage {
    Arguments,
    Environment,
    LoadDirectory,
    LoadLibrary,
    ResolveExports,
    Create,
    Smoke,
    Handshake,
    RequestId,
    RequestLength,
    RequestTokens,
    Response,
    EvaluateFailure,
    Exception,
};

const char * stage_name(Stage stage) {
    switch (stage) {
    case Stage::Arguments: return "arguments";
    case Stage::Environment: return "environment";
    case Stage::LoadDirectory: return "load-directory";
    case Stage::LoadLibrary: return "load-library";
    case Stage::ResolveExports: return "resolve-exports";
    case Stage::Create: return "create";
    case Stage::Smoke: return "smoke";
    case Stage::Handshake: return "handshake";
    case Stage::RequestId: return "request-id";
    case Stage::RequestLength: return "request-length";
    case Stage::RequestTokens: return "request-tokens";
    case Stage::Response: return "response";
    case Stage::EvaluateFailure: return "evaluate-failure";
    case Stage::Exception: return "exception";
    }
    return "unknown";
}

// 只写固定阶段文本的状态行，不携带日志正文或路径。
void write_status(const char * tail, size_t length) {
    HANDLE error = GetStdHandle(STD_ERROR_HANDLE);
    if (error == nullptr || error == INVALID_HANDLE_VALUE) return;
    char buffer[1024] = {};
    const size_t prefix_length = sizeof(kStatusPrefix) - 1;
    if (prefix_length >= sizeof(buffer) || length > sizeof(buffer) - prefix_length - 1) return;
    std::memcpy(buffer, kStatusPrefix, prefix_length);
    std::memcpy(buffer + prefix_length, tail, length);
    buffer[prefix_length + length] = '\n';
    const size_t total_length = prefix_length + length + 1;
    size_t written = 0;
    while (written < total_length) {
        DWORD chunk = 0;
        if (!WriteFile(error, buffer + written, static_cast<DWORD>(total_length - written), &chunk, nullptr) ||
                chunk == 0) {
            return;
        }
        written += chunk;
    }
}

void write_unavailable(Stage stage) {
    const char * name = stage_name(stage);
    char tail[96] = {};
    size_t length = 0;
    const char * prefix = "unavailable at ";
    while (*prefix != '\0' && length < sizeof(tail)) tail[length++] = *prefix++;
    while (*name != '\0' && length < sizeof(tail)) tail[length++] = *name++;
    write_status(tail, length);
}

bool parse_positive_handle(const wchar_t * text, HANDLE * out) {
    // 严格十进制、无符号，拒绝零和溢出。
    if (text == nullptr || *text == L'\0') return false;
    uint64_t value = 0;
    for (const wchar_t * cursor = text; *cursor != L'\0'; ++cursor) {
        if (*cursor < L'0' || *cursor > L'9') return false;
        const uint64_t digit = static_cast<uint64_t>(*cursor - L'0');
        if (value > (std::numeric_limits<uint64_t>::max() - digit) / 10) return false;
        value = value * 10 + digit;
    }
    if (value == 0 || value > static_cast<uint64_t>(std::numeric_limits<std::uintptr_t>::max())) return false;
    *out = reinterpret_cast<HANDLE>(static_cast<std::uintptr_t>(value));
    return true;
}

bool write_exact(HANDLE pipe, const void * buffer, size_t length) {
    const auto * source = static_cast<const unsigned char *>(buffer);
    size_t total = 0;
    while (total < length) {
        DWORD chunk = 0;
        if (!WriteFile(pipe, source + total, static_cast<DWORD>(length - total), &chunk, nullptr)) return false;
        if (chunk == 0) return false;
        total += chunk;
    }
    return true;
}

bool write_i32(HANDLE pipe, int32_t value) {
    const uint32_t raw = static_cast<uint32_t>(value);
    unsigned char bytes[4] = {
        static_cast<unsigned char>(raw & 0xff),
        static_cast<unsigned char>((raw >> 8) & 0xff),
        static_cast<unsigned char>((raw >> 16) & 0xff),
        static_cast<unsigned char>((raw >> 24) & 0xff),
    };
    return write_exact(pipe, bytes, sizeof(bytes));
}

enum class ReadResult { Ok, End, Error };

ReadResult read_32(HANDLE pipe, int32_t * value) {
    unsigned char bytes[4] = {};
    size_t total = 0;
    while (total < sizeof(bytes)) {
        DWORD chunk = 0;
        if (ReadFile(pipe, bytes + total, static_cast<DWORD>(sizeof(bytes) - total), &chunk, nullptr)) {
            if (chunk == 0) return total == 0 ? ReadResult::End : ReadResult::Error;
            total += chunk;
            continue;
        }
        const DWORD error = GetLastError();
        if (total == 0 && (error == ERROR_BROKEN_PIPE || error == ERROR_PIPE_NOT_CONNECTED || error == ERROR_NO_DATA)) {
            return ReadResult::End;
        }
        return ReadResult::Error;
    }
    const uint32_t raw = static_cast<uint32_t>(bytes[0]) |
        (static_cast<uint32_t>(bytes[1]) << 8) |
        (static_cast<uint32_t>(bytes[2]) << 16) |
        (static_cast<uint32_t>(bytes[3]) << 24);
    *value = static_cast<int32_t>(raw);
    return ReadResult::Ok;
}

void f32_to_le(float value, unsigned char * bytes) {
    uint32_t bits = 0;
    static_assert(sizeof(bits) == sizeof(value), "float size mismatch");
    std::memcpy(&bits, &value, sizeof(bits));
    bytes[0] = static_cast<unsigned char>(bits & 0xff);
    bytes[1] = static_cast<unsigned char>((bits >> 8) & 0xff);
    bytes[2] = static_cast<unsigned char>((bits >> 16) & 0xff);
    bytes[3] = static_cast<unsigned char>((bits >> 24) & 0xff);
}

bool write_floats(HANDLE pipe, const float * values, size_t count) {
    std::vector<unsigned char> bytes(count * 4);
    for (size_t index = 0; index < count; ++index) {
        f32_to_le(values[index], bytes.data() + index * 4);
    }
    return write_exact(pipe, bytes.data(), bytes.size());
}

bool utf8_from_wide(const std::wstring & text, std::string * out) {
    if (text.empty()) return false;
    const int size = WideCharToMultiByte(CP_UTF8, 0, text.data(), static_cast<int>(text.size()), nullptr, 0, nullptr, nullptr);
    if (size <= 0) return false;
    out->resize(static_cast<size_t>(size));
    return WideCharToMultiByte(CP_UTF8, 0, text.data(), static_cast<int>(text.size()), out->data(), size, nullptr, nullptr) == size;
}

bool read_environment(const wchar_t * name, std::wstring * out) {
    const DWORD size = GetEnvironmentVariableW(name, nullptr, 0);
    if (size == 0) return false;
    std::vector<wchar_t> buffer(size);
    const DWORD copied = GetEnvironmentVariableW(name, buffer.data(), size);
    if (copied == 0 || copied >= size) return false;
    out->assign(buffer.data(), copied);
    return true;
}

bool absolute_path(const std::wstring & path, std::wstring * out) {
    const DWORD size = GetFullPathNameW(path.c_str(), 0, nullptr, nullptr);
    if (size == 0) return false;
    std::vector<wchar_t> buffer(size);
    const DWORD copied = GetFullPathNameW(path.c_str(), size, buffer.data(), nullptr);
    if (copied == 0 || copied >= size) return false;
    out->assign(buffer.data(), copied);
    return true;
}

class ModelState {
public:
    ModelState() = default;
    ModelState(const ModelState &) = delete;
    ModelState & operator=(const ModelState &) = delete;

    ~ModelState() { reset(); }

    void set_destroy(DestroyFn fn) { destroy_ = fn; }
    void set_handle(void * handle) { handle_ = handle; }

    void reset() {
        // 与托管 worker 一致：llama.cpp/Vulkan 后端状态是进程级的，交给进程退出释放，
        // 不在栈上销毁 DLL，避免全局析构或后台线程在 FreeLibrary 时产生竞争。
        if (handle_ != nullptr && destroy_ != nullptr) destroy_(handle_);
        handle_ = nullptr;
        destroy_ = nullptr;
    }

private:
    void * handle_ = nullptr;
    DestroyFn destroy_ = nullptr;
};

}  // namespace

int wmain(int argc, wchar_t * argv[]) {
    HANDLE requests = nullptr;
    HANDLE responses = nullptr;

    // 参数为十进制继承句柄。
    if (argc != 3 || !parse_positive_handle(argv[1], &requests) || !parse_positive_handle(argv[2], &responses) ||
            requests == responses) {
        write_unavailable(Stage::Arguments);
        return 2;
    }

    ModelState state;
    try {
        std::wstring model_dir;
        if (!read_environment(kModelDirectoryVariable, &model_dir)) {
            write_unavailable(Stage::Environment);
            return 2;
        }
        std::wstring absolute_dir;
        if (!absolute_path(model_dir, &absolute_dir)) {
            write_unavailable(Stage::LoadDirectory);
            return 3;
        }
        model_dir = absolute_dir;

        // 关联 ID 可选，仅作为状态上下文读取，不输出内容。
        std::wstring ignored_correlation;
        (void)read_environment(kCorrelationVariable, &ignored_correlation);

        // 按模型目录拼接待加载的 DLL 与权重文件名。
        std::wstring dll_path = model_dir;
        if (model_dir.back() != L'\\' && model_dir.back() != L'/') dll_path.push_back(L'\\');
        dll_path += kDllName;
        std::wstring model_path = model_dir;
        if (model_dir.back() != L'\\' && model_dir.back() != L'/') model_path.push_back(L'\\');
        model_path += kModelName;

        std::string model_utf8;
        if (!utf8_from_wide(model_path, &model_utf8)) {
            write_unavailable(Stage::Environment);
            return 2;
        }

        // 仅允许系统目录和模型目录解析依赖。
        if (!SetDefaultDllDirectories(LOAD_LIBRARY_SEARCH_SYSTEM32 | LOAD_LIBRARY_SEARCH_USER_DIRS)) {
            write_unavailable(Stage::LoadDirectory);
            return 3;
        }
        const DLL_DIRECTORY_COOKIE cookie = AddDllDirectory(model_dir.c_str());
        if (cookie == nullptr) {
            write_unavailable(Stage::LoadDirectory);
            return 3;
        }

        // 绝对路径加载，避免从当前目录搜索。
        HMODULE library = LoadLibraryExW(dll_path.c_str(), nullptr,
            LOAD_LIBRARY_SEARCH_DLL_LOAD_DIR | LOAD_LIBRARY_SEARCH_SYSTEM32);
        if (library == nullptr) {
            write_unavailable(Stage::LoadLibrary);
            return 3;
        }

        const auto create = reinterpret_cast<CreateFn>(reinterpret_cast<void *>(GetProcAddress(library, "minibicross_tasklog_create")));
        const auto destroy = reinterpret_cast<DestroyFn>(reinterpret_cast<void *>(GetProcAddress(library, "minibicross_tasklog_destroy")));
        const auto evaluate = reinterpret_cast<EvalFn>(reinterpret_cast<void *>(GetProcAddress(library, "minibicross_tasklog_eval")));
        const auto device_info = reinterpret_cast<DeviceInfoFn>(reinterpret_cast<void *>(GetProcAddress(library, "minibicross_tasklog_device_info")));
        if (create == nullptr || destroy == nullptr || evaluate == nullptr || device_info == nullptr) {
            write_unavailable(Stage::ResolveExports);
            return 3;
        }
        state.set_destroy(destroy);

        // 初始化 Vulkan 运行时。
        char error[kErrorCapacity] = {};
        void * handle = create(model_utf8.c_str(), kDeviceName, kGpuLayers, error, kErrorCapacity);
        if (handle == nullptr) {
            write_unavailable(Stage::Create);
            return 3;
        }
        state.set_handle(handle);

        // 就绪前先做一次单 token 烟雾推理。
        const int32_t smoke_token = 0;
        float smoke_sequence[kSequenceWidth] = {};
        float smoke_keywords[kKeywordWidth] = {};
        error[0] = '\0';
        if (evaluate(handle, &smoke_token, 1, smoke_sequence, smoke_keywords, error, kErrorCapacity) != 0) {
            write_unavailable(Stage::Smoke);
            return 5;
        }

        char device[kDeviceCapacity] = {};
        std::string device_text = kDeviceName;
        const int32_t device_length = device_info(handle, device, kDeviceCapacity);
        if (device_length > 0) {
            size_t length = 0; while (length < static_cast<size_t>(kDeviceCapacity) && device[length] != 0) length++;
            device_text.assign(device, length);
            for (char & ch : device_text) {
                const unsigned char value = static_cast<unsigned char>(ch);
                if (value < 0x20 || value > 0x7e) ch = '?';
            }
        }

        if (!write_i32(responses, kReady)) {
            write_unavailable(Stage::Handshake);
            return 4;
        }

        std::string ready = "ready ";
        ready += kBackendName;
        ready += " on ";
        ready += device_text;
        write_status(ready.c_str(), ready.size());

        // 循环处理同步一问一答请求。
        std::vector<int32_t> tokens(static_cast<size_t>(kMaxTokens));
        for (;;) {
            int32_t id = 0;
            const ReadResult id_result = read_32(requests, &id);
            if (id_result == ReadResult::End) return 0;
            if (id_result != ReadResult::Ok || id <= 0) {
                write_unavailable(Stage::RequestId);
                return 4;
            }

            int32_t token_count = 0;
            if (read_32(requests, &token_count) != ReadResult::Ok ||
                    token_count < 1 || token_count > kMaxTokens) {
                write_unavailable(Stage::RequestLength);
                return 4;
            }

            for (int32_t index = 0; index < token_count; ++index) {
                if (read_32(requests, &tokens[static_cast<size_t>(index)]) != ReadResult::Ok) {
                    write_unavailable(Stage::RequestTokens);
                    return 4;
                }
            }

            float sequence[kSequenceWidth] = {};
            std::vector<float> keywords(static_cast<size_t>(token_count) * kKeywordWidth, 0.0f);
            error[0] = '\0';
            const int32_t status = evaluate(handle, tokens.data(), token_count, sequence, keywords.data(), error, kErrorCapacity);
            if (status != 0) {
                // 非零状态带回请求序号，不暴露 shim 错误文本。
                if (!write_i32(responses, id) || !write_i32(responses, status)) {
                    write_unavailable(Stage::Response);
                    return 4;
                }
                write_unavailable(Stage::EvaluateFailure);
                return 5;
            }

            const bool ok = write_i32(responses, id) && write_i32(responses, 0) &&
                write_floats(responses, sequence, static_cast<size_t>(kSequenceWidth)) &&
                write_floats(responses, keywords.data(), keywords.size());
            if (!ok) {
                write_unavailable(Stage::Response);
                return 4;
            }
        }
    } catch (const std::exception &) {
        write_unavailable(Stage::Exception);
        state.reset();
        return 4;
    } catch (...) {
        write_unavailable(Stage::Exception);
        state.reset();
        return 4;
    }
}
