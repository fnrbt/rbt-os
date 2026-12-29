// A synthetic USER32 and KERNEL32 for one real thread that can pose as others. It has only
// the functions in ../user32.def and ../kernel32.def, and no input state beyond this.
// \\.\RbtMouse is part of it. Its motion is independent of the cursor, which the desktop bounds.
#pragma once
#define WIN32_LEAN_AND_MEAN
#include <windows.h>

enum { Windows = 4, Child = 3, MainThread = 100, OtherThread = 200 };
enum { DesktopWidth = 1024, DesktopHeight = 768 };

struct Endpoint {
    DWORD thread;               // The calling thread's ID
    HWND foreground, focus, capture;
    DWORD owners[Windows];      // Thread of each window. Window Child is a child of window 0.
    POINT origins[Windows];     // Screen position of each client area
    unsigned hooks;             // Installed now
    unsigned captures, releases, chained, signals, posts, blocks;
    DWORD postedTo;
    BOOL refuseHooks;
    DWORD ticks;                // What GetTickCount returns
    POINT cursor;               // On the screen
    POINT motion;               // Raw motion since the last poll. Neither open nor grant resets it.
    HANDLE mouse;               // The open \\.\RbtMouse. There may be only one.
    HWND granted;               // The window it is granted to
    unsigned opens, polls;
    BOOL noMouse, refuseGrant, failPolls, shortPolls;
    int lockDepth;
    unsigned violations;        // Calls that the real system would refuse, or that could deadlock
};
extern struct Endpoint endpoint;

HWND windowAt(int index);
void resetEndpoint(void);       // Everything but heap blocks, hooks, the open mouse and the lock

// Send a message to a window procedure, as WH_CALLWNDPROC hooks see it.
void send(HWND window, UINT message, WPARAM wParam, LPARAM lParam);
// Remove a message from the queue, or only peek at it, as WH_GETMESSAGE hooks see it.
void retrieve(HWND window, UINT message, WPARAM wParam, LPARAM lParam, DWORD time, WPARAM removal);
// Move the mouse itself. Window 0 retrieves a WM_MOUSEMOVE only if it is in the foreground and
// the cursor could move too.
void moveMouse(LONG dx, LONG dy);
// Move the foreground and focus, with the messages that this sends.
void activate(HWND window);
