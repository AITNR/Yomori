// Run beside the unpacked Yomori.exe. Python's own runtime may have already loaded a different CRT.
#include <windows.h>
#include <cstdio>
#include <cwchar>
#include <initializer_list>
#include <mutex>
#include <string>

int wmain(int argc, wchar_t** argv)
{
    if (argc != 2 || !SetDefaultDllDirectories(LOAD_LIBRARY_SEARCH_APPLICATION_DIR | LOAD_LIBRARY_SEARCH_SYSTEM32))
        return 1;
    if (!LoadLibraryW(L"ycn_rdp.dll")) {
        std::fwprintf(stderr, L"ycn_rdp.dll load failed: %lu\n", GetLastError());
        return 2;
    }
    for (auto name : {L"ycn_rdp.dll", L"msvcp140.dll", L"vcruntime140.dll", L"vcruntime140_1.dll"}) {
        const HMODULE module = GetModuleHandleW(name);
        wchar_t path[32768];
        const DWORD size = module ? GetModuleFileNameW(module, path, _countof(path)) : 0;
        if (!size || size >= _countof(path)) {
            std::fwprintf(stderr, L"Module path unavailable: %ls\n", name);
            return 3;
        }
        std::wprintf(L"Loaded %ls\n", path);
        const auto expected = std::wstring(argv[1]) + L"\\" + name;
        if (_wcsicmp(path, expected.c_str()) != 0)
            return 4;
    }
    std::mutex mutex;
    { const std::lock_guard guard(mutex); }
    const std::unique_lock guard(mutex, std::try_to_lock);
    return guard.owns_lock() ? 0 : 5;
}
