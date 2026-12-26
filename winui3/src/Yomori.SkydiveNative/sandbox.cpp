#include <windows.h>
#include <userenv.h>
#include <string>
#include <vector>

namespace {
struct Attributes {
    LPPROC_THREAD_ATTRIBUTE_LIST list = nullptr;
    PSID sid = nullptr;
    HANDLE job = nullptr;
    std::vector<BYTE> storage;
    ~Attributes() {
        if (list) DeleteProcThreadAttributeList(list);
        if (sid) FreeSid(sid);
        if (job) CloseHandle(job);
    }
    bool set(DWORD_PTR key, void* data, size_t n) {
        return UpdateProcThreadAttribute(list, 0, key, data, n, nullptr, nullptr) != FALSE;
    }
};
}

// Atomic job membership: even a controller crash between creation and return closes the peer.
extern "C" __declspec(dllexport) HRESULT sky_launch(const wchar_t* exe, HANDLE input, HANDLE output,
    HANDLE* job, HANDLE* process) noexcept try {
    Attributes a;
    constexpr auto name = L"Yomori.Skydive.Transport.v1";
    HRESULT hr = CreateAppContainerProfile(name, name, name, nullptr, 0, &a.sid);
    if (hr == HRESULT_FROM_WIN32(ERROR_ALREADY_EXISTS)) hr = DeriveAppContainerSidFromAppContainerName(name, &a.sid);
    if (FAILED(hr) || !a.sid) return E_ACCESSDENIED;
    BYTE internet[SECURITY_MAX_SID_SIZE]{};
    DWORD cb = sizeof(internet);
    if (!CreateWellKnownSid(WinCapabilityInternetClientSid, nullptr, internet, &cb)) return E_ACCESSDENIED;
    SID_AND_ATTRIBUTES capability{internet, SE_GROUP_ENABLED};
    SECURITY_CAPABILITIES caps{a.sid, &capability, 1, 0};
    a.job = CreateJobObjectW(nullptr, nullptr);
    JOBOBJECT_EXTENDED_LIMIT_INFORMATION limits{};
    limits.BasicLimitInformation.LimitFlags = JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE | JOB_OBJECT_LIMIT_ACTIVE_PROCESS | JOB_OBJECT_LIMIT_PROCESS_MEMORY;
    limits.BasicLimitInformation.ActiveProcessLimit = 1;
    limits.ProcessMemoryLimit = 256ull << 20;
    if (!a.job || !SetInformationJobObject(a.job, JobObjectExtendedLimitInformation, &limits, sizeof(limits))) return E_FAIL;
    SIZE_T size = 0;
    InitializeProcThreadAttributeList(nullptr, 3, 0, &size);
    a.storage.resize(size);
    auto list = reinterpret_cast<LPPROC_THREAD_ATTRIBUTE_LIST>(a.storage.data());
    if (!InitializeProcThreadAttributeList(list, 3, 0, &size)) return E_FAIL;
    a.list = list;
    HANDLE handles[]{input, output};
    if (!a.set(PROC_THREAD_ATTRIBUTE_HANDLE_LIST, handles, sizeof(handles)) ||
        !a.set(PROC_THREAD_ATTRIBUTE_SECURITY_CAPABILITIES, &caps, sizeof(caps)) ||
        !a.set(PROC_THREAD_ATTRIBUTE_JOB_LIST, &a.job, sizeof(HANDLE))) return E_ACCESSDENIED;
    STARTUPINFOEXW si{};
    si.StartupInfo.cb = sizeof(si);
    si.StartupInfo.dwFlags = STARTF_USESTDHANDLES;
    si.StartupInfo.hStdInput = input;
    si.StartupInfo.hStdOutput = si.StartupInfo.hStdError = output;
    si.lpAttributeList = a.list;
    wchar_t system[MAX_PATH]{}, windows[MAX_PATH]{};
    auto n = GetSystemDirectoryW(system, MAX_PATH), w = GetSystemWindowsDirectoryW(windows, MAX_PATH);
    if (!n || n >= MAX_PATH || !w || w >= MAX_PATH) return E_FAIL;
    // Windows needs LOCALAPPDATA while constructing the AppContainer's redirected profile.
    // Never inherit the parent's full environment (tokens, proxies, user PATH, etc.).
    const DWORD length = GetEnvironmentVariableW(L"LOCALAPPDATA", nullptr, 0);
    if (length < 2 || length > 32767) return HRESULT_FROM_WIN32(ERROR_ENVVAR_NOT_FOUND);
    std::vector<wchar_t> local(length);
    if (GetEnvironmentVariableW(L"LOCALAPPDATA", local.data(), length) != length - 1)
        return HRESULT_FROM_WIN32(ERROR_ENVVAR_NOT_FOUND);
    std::wstring env = std::wstring(L"LOCALAPPDATA=") + local.data() + L'\0';
    env += std::wstring(L"SystemRoot=") + windows + L'\0';
    PROCESS_INFORMATION pi{};
    if (!CreateProcessW(exe, nullptr, nullptr, nullptr, TRUE,
        EXTENDED_STARTUPINFO_PRESENT | CREATE_UNICODE_ENVIRONMENT | CREATE_NO_WINDOW,
        env.data(), system, &si.StartupInfo, &pi)) return HRESULT_FROM_WIN32(GetLastError());
    CloseHandle(pi.hThread);
    *process = pi.hProcess;
    *job = a.job;
    a.job = nullptr;
    return S_OK;
} catch (...) { return E_FAIL; }
