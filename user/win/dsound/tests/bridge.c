// KERNEL32 inside the Win64 image: every function calls the runner's.
#define _KERNEL32_ // Define these functions instead of importing them.
#include "bridge.h"

// The compiler cannot see that the runner's FreeLibraryAndExitThread does not return.
#pragma clang diagnostic ignored "-Winvalid-noreturn"

const struct Bridge *bridge;

#define X(result, name, parameters, arguments) \
    result WINAPI name parameters { return bridge->name arguments; }
KERNEL32_IMPORTS(X)
