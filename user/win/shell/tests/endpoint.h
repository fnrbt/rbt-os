// A synthetic kernel32.dll that also holds the broker side of transport.S, for one thread.
#pragma once
#define WIN32_LEAN_AND_MEAN
#include <stdint.h>
#include <windows.h>

// bind.py maps one writable page here and nothing after it.
#define GUARD_PAGE 0x8050000000ull

struct Endpoint {
    int64_t result;      // What RbtResourceCall returns
    unsigned calls;      // of RbtResourceCall
    unsigned violations; // Calls that break HomeActivation.fs's protocol or the Win64 ABI
    int64_t length;
    uint8_t target[1024];
    DWORD error;         // The last error
};
#ifdef ENDPOINT
#define ENDPOINT_API
#else
#define ENDPOINT_API __declspec(dllimport)
#endif
ENDPOINT_API struct Endpoint *WINAPI EndpointState(void);
ENDPOINT_API int64_t WINAPI EndpointCall(int64_t service, int64_t op, uint8_t *buffer, int64_t length);
