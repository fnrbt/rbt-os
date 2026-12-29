// Controls and observations of the \\.\RbtWave device that kernel32.c simulates.
#pragma once
#include <stdatomic.h>
#include <stdint.h>

enum { HostCaptureBytes = 4 << 20, HostPeriods = 4 };

extern struct Host {
    // Set by the test.
    atomic_bool granted;     // The device exists and PROBE succeeds.
    atomic_bool foreign;     // Another process owns the claim.
    atomic_bool hold;        // Submitted audio is not consumed.
    atomic_uint step;        // Periods to consume in spite of `hold`; the device counts it down.
    atomic_bool failSubmit, failPoll, shortCount;
    atomic_uint busyClaims;  // CLAIMs still to answer ERROR_BUSY.
    atomic_uint skew;        // Added to GetTickCount.
    // Set by the device.
    atomic_uint submissions, violations; // Violations break the device contract.
    atomic_uint bytes;                   // Submitted, and captured, so far.
    atomic_uint consumed;                // Bytes consumed so far. The test resets it with `bytes`.
    atomic_uint depth;                   // Periods outstanding, at most HostPeriods. Never set by the test.
    atomic_int handles, modules;         // Open handles and module references.
    uint8_t captured[HostCaptureBytes];
} host;

// Sets `hold` between device calls: on return, `consumed` changes only by `step`.
void host_hold(void);

// Critical sections the calling thread is in.
int host_lock_depth(void);

// Wait until exactly `count` threads are blocked in WaitForSingleObject. Zero if 30 seconds pass first.
int host_await_blocked(unsigned count);
