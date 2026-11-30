#include <windows.h>
#include <cstdio>
#include <cwchar>
#include "detours.h"

int wmain(int argc, wchar_t** argv)
{
    constexpr wchar_t desktopPrefix[] = L"WinSta0\\GhostStageProteus-";
    if (argc != 4 || wcsncmp(argv[1], desktopPrefix, ARRAYSIZE(desktopPrefix) - 1) != 0) return 2;
    wchar_t executable[MAX_PATH];
    wchar_t* fileName = nullptr;
    DWORD executableLength = GetFullPathNameW(argv[3], ARRAYSIZE(executable), executable, &fileName);
    if (!executableLength || executableLength >= ARRAYSIZE(executable) || !fileName ||
        _wcsicmp(fileName, L"PDS.exe") != 0 || wcschr(executable, L'"')) return 2;
    wchar_t directory[MAX_PATH];
    wmemcpy(directory, executable, fileName - executable - 1);
    directory[fileName - executable - 1] = L'\0';
    wchar_t command[32768];
    if (wcschr(argv[2], L'"') || swprintf(command, ARRAYSIZE(command), L"\"%ls\" \"%ls\"", executable, argv[2]) < 0) return 2;
    STARTUPINFOW startup{};
    startup.cb = sizeof(startup);
    startup.lpDesktop = argv[1];
    PROCESS_INFORMATION process{};
    char dllName[MAX_PATH];
    DWORD dllLength = GetFullPathNameA("rc-private-cursor32.dll", ARRAYSIZE(dllName), dllName, nullptr);
    if (dllLength == 0 || dllLength >= ARRAYSIZE(dllName)) return 2;
    if (!DetourCreateProcessWithDllExW(executable, command, nullptr, nullptr, FALSE, 0, nullptr, directory,
                                      &startup, &process, dllName, nullptr))
    {
        std::fprintf(stderr, "Proteus launch failed: %lu\n", GetLastError());
        return 1;
    }
    std::printf("%lu\n", process.dwProcessId);
    CloseHandle(process.hThread);
    CloseHandle(process.hProcess);
    return 0;
}
