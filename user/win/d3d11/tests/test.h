// Shared by the freestanding consumers. TestMain returns zero or the failing line.
#pragma once
#define COBJMACROS
#define INITGUID
#define WIN32_LEAN_AND_MEAN
#include <stddef.h>
#include <windows.h>
#include <d3d11.h>

#define CHECK(condition) do { if (!(condition)) return __LINE__; } while (0)
#define RUN(call) do { int line_ = (call); if (line_) return line_; } while (0)

int _fltused;

// The compiler may call these even in freestanding code.
void *memset(void *to, int value, size_t count)
{
    for (size_t i = 0; i < count; ++i) ((unsigned char *)to)[i] = (unsigned char)value;
    return to;
}

void *memcpy(void *to, const void *from, size_t count)
{
    for (size_t i = 0; i < count; ++i) ((unsigned char *)to)[i] = ((const unsigned char *)from)[i];
    return to;
}
