#include <windows.h>
#include <cstdint>
#include <intrin.h>
#include "detours.h"

struct CursorState
{
    volatile LONG hwnd;
    volatile LONG clientX;
    volatile LONG clientY;
    volatile LONG sampleCount;
    volatile LONG hooked;
    volatile LONG armedCalls;
    volatile LONG ownerMatches;
};

static CursorState* state;
static decltype(&GetCursorPos) realGetCursorPos = GetCursorPos;
static decltype(&SetCursorPos) realSetCursorPos = SetCursorPos;

static BOOL WINAPI IgnorePhysicalCursorMove(int, int)
{
    return TRUE;
}

static BOOL WINAPI ReadCursor(LPPOINT point)
{
    HWND window = reinterpret_cast<HWND>(static_cast<ULONG_PTR>(state->hwnd));
    if (point && window)
    {
        InterlockedIncrement(&state->armedCalls);
        DWORD pid = 0;
        DWORD tid = GetWindowThreadProcessId(window, &pid);
        if (pid == GetCurrentProcessId() && tid == GetCurrentThreadId())
        {
            InterlockedIncrement(&state->ownerMatches);
            POINT virtualPoint{state->clientX, state->clientY};
            if (ClientToScreen(window, &virtualPoint))
            {
                *point = virtualPoint;
                InterlockedIncrement(&state->sampleCount);
                return TRUE;
            }
        }
    }
    return realGetCursorPos(point);
}

extern "C" __declspec(dllexport) void CursorShim() {}

BOOL WINAPI DllMain(HINSTANCE self, DWORD reason, LPVOID)
{
    if (reason != DLL_PROCESS_ATTACH) return TRUE;
    if (DetourIsHelperProcess()) return TRUE;
    DetourRestoreAfterWith();
    DisableThreadLibraryCalls(self);
    wchar_t mappingName[96];
    DWORD length = GetEnvironmentVariableW(L"GHOSTSTAGE_PROTEUS_CURSOR_MAP", mappingName, ARRAYSIZE(mappingName));
    if (!length || length >= ARRAYSIZE(mappingName)) return FALSE;

    HANDLE mapping = OpenFileMappingW(FILE_MAP_READ | FILE_MAP_WRITE, FALSE, mappingName);
    if (!mapping) return FALSE;
    state = static_cast<CursorState*>(MapViewOfFile(mapping, FILE_MAP_READ | FILE_MAP_WRITE, 0, 0, sizeof(CursorState)));
    CloseHandle(mapping);
    if (!state) return FALSE;

    if (DetourTransactionBegin() != NO_ERROR) return FALSE;
    if (DetourUpdateThread(GetCurrentThread()) != NO_ERROR ||
        DetourAttach(&realGetCursorPos, static_cast<decltype(realGetCursorPos)>(ReadCursor)) != NO_ERROR ||
        DetourAttach(&realSetCursorPos, static_cast<decltype(realSetCursorPos)>(IgnorePhysicalCursorMove)) != NO_ERROR)
    {
        DetourTransactionAbort();
        return FALSE;
    }
    if (DetourTransactionCommit() != NO_ERROR) return FALSE;
    InterlockedExchange(&state->hooked, 1);
    return TRUE;
}
