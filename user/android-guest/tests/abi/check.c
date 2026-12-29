/* CPU-only driver for librbtprobe.so; never packaged in the APK. */
int printf(const char *format, ...);
int Java_org_rbt_abi_MainActivity_compute(void *env, void *class, int n);

#if defined(__aarch64__)
#define ABI "arm64-v8a"
#define EXPECT_17 0x10337 /* tag 1, 823 */
#define EXPECT_29 0x106d3 /* tag 1, 1747 */
#elif defined(__x86_64__)
#define ABI "x86_64"
#define EXPECT_17 0x2033b /* tag 2, 827 */
#define EXPECT_29 0x206d7 /* tag 2, 1751 */
#else
#error "unsupported ABI"
#endif

static int check(int challenge, int expected)
{
    int packed = Java_org_rbt_abi_MainActivity_compute(0, 0, challenge);
    printf("abi=%s challenge=%d tag=%d result=%d %s\n", ABI, challenge,
           packed >> 16, packed & 0xffff, packed == expected ? "ok" : "MISMATCH");
    return packed != expected;
}

int main(void)
{
    int failures = check(17, EXPECT_17);
    failures += check(29, EXPECT_29);
    return failures != 0;
}
