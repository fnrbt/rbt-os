#define _KERNEL32_ // Define these functions instead of importing them.
#define ENDPOINT
#include "endpoint.h"

static struct Endpoint endpoint;

struct Endpoint *WINAPI EndpointState(void) { return &endpoint; }
void WINAPI SetLastError(DWORD error) { endpoint.error = error; }
DWORD WINAPI GetLastError(void) { return endpoint.error; }

int64_t WINAPI EndpointCall(int64_t service, int64_t op, uint8_t *buffer, int64_t length)
{
    ++endpoint.calls;
    endpoint.length = 0;
    if (service != 2 || op != 1 || !buffer || length < 1 || length > (int64_t)sizeof endpoint.target) {
        ++endpoint.violations;
        return -1;
    }
    for (int64_t i = 0; i < length; ++i) {
        if (buffer[i] < 0x20 || buffer[i] > 0x7e) ++endpoint.violations;
        endpoint.target[i] = buffer[i];
        buffer[i] = 0xff; // The buffer is the broker's to write.
    }
    endpoint.length = length;
    return endpoint.result;
}
