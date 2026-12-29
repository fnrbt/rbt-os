/* Import consumer for extensions.py, which links it to wsock32.dll by ordinal alone:
 * #1141 AcceptEx and #1142 GetAcceptExSockaddrs. It is inspected, never run.
 * The declarations are written out so that no SDK headers are needed. */
typedef unsigned long long SOCKET;
typedef unsigned int DWORD;
struct sockaddr;

__declspec(dllimport) int __stdcall AcceptEx(SOCKET listener, SOCKET accepted, void *output, DWORD received,
                                             DWORD local, DWORD remote, DWORD *bytes, void *overlapped);
__declspec(dllimport) void __stdcall GetAcceptExSockaddrs(void *output, DWORD received, DWORD local, DWORD remote,
                                                          struct sockaddr **local_address, int *local_length,
                                                          struct sockaddr **remote_address, int *remote_length);

enum { ADDRESS = 16 + 16 }; /* A sockaddr_in and the 16 spare bytes that AcceptEx requires. */

int __stdcall ExtensionsMain(void)
{
    static unsigned char output[2 * ADDRESS];
    static unsigned long long overlapped[4]; /* sizeof(OVERLAPPED) on Win64 */
    struct sockaddr *local = 0, *remote = 0;
    int local_length = 0, remote_length = 0;
    DWORD bytes = 0;

    if (!AcceptEx(~0ull, ~0ull, output, 0, ADDRESS, ADDRESS, &bytes, overlapped)) return 1;
    GetAcceptExSockaddrs(output, 0, ADDRESS, ADDRESS, &local, &local_length, &remote, &remote_length);
    return !local || !remote ? 2 : 0;
}
