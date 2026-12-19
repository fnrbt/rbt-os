#include <windows.h>

int WINAPI wWinMain(HINSTANCE, HINSTANCE, PWSTR, int);

void WINAPI CatalogStart(void)
{
    STARTUPINFOW startup = { sizeof(startup) };
    PWSTR command = GetCommandLineW();
    if (*command == L'"') {
        ++command;
        while (*command && *command != L'"') ++command;
        if (*command) ++command;
    } else {
        while (*command && *command != L' ' && *command != L'\t') ++command;
    }
    while (*command == L' ' || *command == L'\t') ++command;
    GetStartupInfoW(&startup);
    ExitProcess(wWinMain(GetModuleHandleW(NULL), NULL, command,
                         startup.dwFlags & STARTF_USESHOWWINDOW ? startup.wShowWindow : SW_SHOWDEFAULT));
}
