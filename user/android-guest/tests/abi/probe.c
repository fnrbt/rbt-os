/* Freestanding JNI probe whose result identifies the ABI that executed it. */
#if defined(__aarch64__)
#define ABI_TAG 1
#define ABI_BIAS 7
#elif defined(__x86_64__)
#define ABI_TAG 2
#define ABI_BIAS 11
#else
#error "unsupported ABI"
#endif

_Static_assert(sizeof(int) == 4, "JNI int is 32 bits");

__attribute__((visibility("default")))
int Java_org_rbt_abi_MainActivity_compute(void *env, void *class, int n)
{
    (void)env;
    (void)class;
    unsigned x = (unsigned)n;
    return (int)((ABI_TAG << 16) | (x * x + 31 * x + ABI_BIAS));
}
