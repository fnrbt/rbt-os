// The guest program around a source file's PipelineTest: PipelineMain, the entry point,
// which runs it in a visible 320x200 popup and exits with its result.
//
// pipeline.c includes this itself. build-client.sh compiles the other fixtures with
// -DFIXTURE_GUEST -include of this file, so their sources need no mention of it and
// still build alone for the native and reference hosts.
//
// PIPELINE_KEY_ADVANCE adds the key handshake. pipeline.c calls it around each Present;
// with FIXTURE_GUEST, IDirect3DDevice9_Present itself is redefined to include it.
#pragma once
#ifndef COBJMACROS
#define COBJMACROS // Exactly as the fixtures define it, which makes theirs a legal repeat.
#endif
#include <windows.h>
#include <d3d9.h>

int PipelineTest(HWND hwnd);

#ifdef PIPELINE_KEY_ADVANCE
enum { KeyTimeoutMs = 30000 };

// Dispatch everything already queued, so that no earlier key press can acknowledge
// the next frame. FALSE means WM_QUIT, or a queue that never emptied.
static BOOL drainMessages(void)
{
    const DWORD start = GetTickCount();
    MSG msg;
    while (PeekMessageW(&msg, NULL, 0, 0, PM_REMOVE)) {
        if (msg.message == WM_QUIT) return FALSE;
        TranslateMessage(&msg);
        DispatchMessageW(&msg);
        if (GetTickCount() - start >= KeyTimeoutMs) return FALSE;
    }
    return TRUE;
}

// Wait for a new press of Space. FALSE means WM_QUIT or a timeout.
static BOOL awaitSpace(HWND hwnd)
{
    const DWORD start = GetTickCount();
    while (GetTickCount() - start < KeyTimeoutMs) {
        MSG msg;
        if (!PeekMessageW(&msg, NULL, 0, 0, PM_REMOVE)) {
            Sleep(10);
            continue;
        }
        if (msg.message == WM_QUIT) return FALSE;
        TranslateMessage(&msg);
        DispatchMessageW(&msg);
        // Bit 30 is set if the key was already down, as in every auto-repeat.
        if (msg.hwnd == hwnd && msg.message == WM_KEYDOWN && msg.wParam == VK_SPACE &&
            !(msg.lParam & (1L << 30)))
            return TRUE;
    }
    return FALSE;
}

#ifdef FIXTURE_GUEST
static HWND fixtureWindow;

// The real Present, then the wait. Its own result is returned unless the handshake
// fails, which is E_ABORT. A failed Present shows nothing, so it does not wait.
static HRESULT fixturePresent(IDirect3DDevice9 *device, const RECT *source, const RECT *destination,
                              HWND window, const RGNDATA *dirty)
{
    if (!drainMessages()) return E_ABORT;
    const HRESULT hr = device->lpVtbl->Present(device, source, destination, window, dirty);
    if (FAILED(hr)) return hr;
    return awaitSpace(fixtureWindow) ? hr : E_ABORT;
}
#undef IDirect3DDevice9_Present
#define IDirect3DDevice9_Present(device, source, destination, window, dirty) \
    fixturePresent(device, source, destination, window, dirty)
#endif
#endif

int _fltused;

// Failures here have bit 16 set, to tell this file's lines from PipelineTest's.
#define GUEST_FAILURE (0x10000 | __LINE__)

static int guestRun(void)
{
    const HINSTANCE instance = GetModuleHandleW(NULL);
    const WNDCLASSW wc = {.lpfnWndProc = DefWindowProcW, .hInstance = instance, .lpszClassName = L"D3D9Pipeline"};
    if (!RegisterClassW(&wc)) return GUEST_FAILURE;
    // Without a frame, the client area is exactly the first back buffer's size.
    const HWND window = CreateWindowExW(0, wc.lpszClassName, L"Direct3D 9 pipeline", WS_POPUP | WS_VISIBLE,
                                        0, 0, 320, 200, NULL, NULL, instance, NULL);
    if (!window) return GUEST_FAILURE;
#if defined(PIPELINE_KEY_ADVANCE) && defined(FIXTURE_GUEST)
    fixtureWindow = window;
#endif
    const int result = PipelineTest(window);
    if (!DestroyWindow(window) && !result) return GUEST_FAILURE;
    return result;
}

// The process exit code is PipelineTest's result.
void WINAPI PipelineMain(void)
{
    ExitProcess((UINT)guestRun());
}
