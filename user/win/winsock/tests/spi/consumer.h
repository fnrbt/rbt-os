// Shared by consumer.c and kernel32.c, the Win64 side of the native test.
#pragma once
#define WIN32_LEAN_AND_MEAN
#include <winsock2.h>
#include <ws2spi.h>
#include <windows.h>
#include "host.h"

extern const struct Host *host;
extern IMAGE_DOS_HEADER __ImageBase; // From the linker.
extern BOOL threadCallsDisabled;     // kernel32.c
