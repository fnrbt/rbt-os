// Startup ABI thunk for an unmodified wWinMain application. It stands in for
// the CRT's wWinMainCRTStartup, which this image does not have.
#include <windows.h>

int _fltused;

int WINAPI ClientMain(unsigned role)
{
    (void)role; // Both launcher instances run the same application.
    WCHAR arguments[1] = {0};
    return wWinMain(GetModuleHandleW(NULL), NULL, arguments, SW_SHOWDEFAULT);
}
