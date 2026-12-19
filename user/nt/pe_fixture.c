/* Real PE imports and process attaches, called from a host Win64 ABI adapter. */
#if defined(HOST)
#include <stdint.h>

int run_entry(uintptr_t entry, unsigned role)
{
    return ((int (__attribute__((ms_abi)) *)(unsigned))entry)(role);
}
#else
#define IMPORT __declspec(dllimport)
#define EXPORT __declspec(dllexport)

#if !defined(CLIENT)
extern const char __ImageBase;
static int ready;

static int process_attach(const void *module, unsigned reason)
{
    return module == &__ImageBase && reason == 1 && !ready;
}
#endif

#if defined(ALPHA)
IMPORT int BetaReady(void);
IMPORT int BetaLeafReady(void);
EXPORT int AlphaReady(void) { return ready; }
EXPORT int AlphaResult(void) { return 10 * ready + BetaReady(); }

int DllMain(const void *module, unsigned reason, void *reserved)
{
    (void)reserved;
    return (ready = process_attach(module, reason) && BetaReady() == 0 && BetaLeafReady() == 1);
}
#elif defined(BETA)
IMPORT int AlphaReady(void);
IMPORT int LeafReady(void);
EXPORT int BetaReady(void) { return ready; }
EXPORT int BetaLeafReady(void) { return LeafReady(); }

int DllMain(const void *module, unsigned reason, void *reserved)
{
    (void)reserved;
    ready = process_attach(module, reason) && AlphaReady() == 1 && LeafReady() == 1;
#if defined(REJECT_ATTACH)
    return 0;
#else
    return ready;
#endif
}
#elif defined(LEAF)
EXPORT int LeafReady(void) { return ready; }

int DllMain(const void *module, unsigned reason, void *reserved)
{
    (void)reserved;
    return (ready = process_attach(module, reason));
}
#elif defined(OMEGA)
IMPORT int AlphaResult(void);
EXPORT int OmegaReady(void) { return ready; }
EXPORT void OmegaMarkClient(void) { ready |= 2; }

int DllMain(const void *module, unsigned reason, void *reserved)
{
    (void)reserved;
    return (ready = process_attach(module, reason) && AlphaResult() == 11);
}
#elif defined(CLIENT)
IMPORT int AlphaReady(void);
IMPORT int AlphaResult(void);
IMPORT int OmegaReady(void);
IMPORT void OmegaMarkClient(void);

int ClientMain(unsigned role)
{
    int initialized = AlphaReady() == 1 && AlphaResult() == 11 && OmegaReady() == 1;
    OmegaMarkClient();
    return initialized ? (int)role + 500 : -1;
}
#endif
#endif
