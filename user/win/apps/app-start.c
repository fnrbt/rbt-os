#include <windows.h>

extern IMAGE_DOS_HEADER __ImageBase;

#ifdef UNICODE
#define APP_MAIN wWinMain
#else
#define APP_MAIN WinMain
#endif

int WINAPI APP_MAIN(HINSTANCE instance, HINSTANCE previous, LPTSTR command_line, int show);

int WINAPI AppStart(unsigned identity)
{
    (void)identity;
    TCHAR command_line[] = TEXT("");
    return APP_MAIN((HINSTANCE)&__ImageBase, NULL, command_line, SW_SHOWNORMAL);
}
