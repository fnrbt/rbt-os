// Between the shared client, route.c, and the endpoint it runs on: route-native.c or route-pe.c.
#pragma once
#ifndef WIN32_LEAN_AND_MEAN
#define WIN32_LEAN_AND_MEAN
#endif
#include <windows.h>

// Every signal lasts 4/15 s: 12800 frames at the output rate, 11760 at 44100 Hz. That is no whole
// number of 1024-frame periods.
enum { RouteRate = 48000, RouteFrames = 12800 };

struct Route {
    BOOL wave; // Through waveOut, not DirectSound
    DWORD rate, channels, frames;
    DWORD align; // Bytes per frame
};

// --- text ---------------------------------------------------------------------

struct Line {
    DWORD used;
    char text[512];
};

static inline void put(struct Line *line, const char *text)
{
    while (*text && line->used + 1 < sizeof(line->text)) line->text[line->used++] = *text++;
    line->text[line->used] = 0;
}

static inline void line_start(struct Line *line, const char *text)
{
    line->used = 0;
    put(line, text);
}

static inline void put_number(struct Line *line, DWORD value)
{
    char digits[11];
    int at = 10;
    digits[at] = 0;
    do digits[--at] = (char)('0' + value % 10);
    while (value /= 10);
    put(line, digits + at);
}

static inline void put_hex(struct Line *line, DWORD value)
{
    char digits[9];
    int at = 8;
    digits[at] = 0;
    do digits[--at] = "0123456789abcdef"[value & 15];
    while (value >>= 4);
    put(line, "0x");
    put(line, digits + at);
}

// --- endpoint -----------------------------------------------------------------

// Whose results, of those in route.c's tables, must be met exactly?
enum Contract { Rbt, Wine, Contracts };
extern enum Contract endpoint_contract; // Does not change once route.c runs.

HWND endpoint_window(void);
void endpoint_line(const char *text);
__attribute__((noreturn)) void endpoint_fail(int line, const char *text);
// In playing order. Those that can observe nothing do nothing.
void endpoint_arm(void);     // The stream is open but idle, and is about to play.
void endpoint_started(void);
void endpoint_step(void);    // Let the device consume one more period.
void endpoint_position(const struct Route *, DWORD frames); // The client has read this new position.
void endpoint_finish(const struct Route *, struct Line *report); // May add to the case's report.

// --- client -------------------------------------------------------------------

enum Denial { NoDriver, InUse };

void route_play(void);
void route_denied(enum Denial); // No backend may open.
int route_sample(DWORD rate, DWORD frame, DWORD channel);
