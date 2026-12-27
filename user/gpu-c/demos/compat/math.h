/* Minimal freestanding compat header for unmodified Mesa es2gears.c / matrix.c */
#ifndef RBT_COMPAT_MATH_H
#define RBT_COMPAT_MATH_H

#ifndef M_PI
#define M_PI 3.14159265358979323846
#endif

static inline double rbt_wrap_pi(double x) {
    const double two_pi = 6.28318530717958647692;
    const double pi = 3.14159265358979323846;
    while (x > pi) x -= two_pi;
    while (x < -pi) x += two_pi;
    return x;
}

static inline double sin(double x) {
    x = rbt_wrap_pi(x);
    double x2 = x * x;
    double term = x;
    double sum = x;
    for (int i = 1; i <= 9; i++) {
        term *= -x2 / (double)((2 * i) * (2 * i + 1));
        sum += term;
    }
    return sum;
}

static inline double cos(double x) {
    x = rbt_wrap_pi(x);
    double x2 = x * x;
    double term = 1.0;
    double sum = 1.0;
    for (int i = 1; i <= 9; i++) {
        term *= -x2 / (double)((2 * i - 1) * (2 * i));
        sum += term;
    }
    return sum;
}

static inline float sinf(float x) { return (float)sin((double)x); }
static inline float cosf(float x) { return (float)cos((double)x); }
static inline float tanf(float x) {
    float c = cosf(x);
    return (c > 1e-7f || c < -1e-7f) ? (sinf(x) / c) : 0.0f;
}
static inline float sqrtf(float x) {
    if (x <= 0.0f) return 0.0f;
    float r = x > 1.0f ? x : 1.0f;
    for (int i = 0; i < 16; i++) r = 0.5f * (r + x / r);
    return r;
}
static inline float fmodf(float x, float y) {
    if (y == 0.0f) return 0.0f;
    while (x >= y) x -= y;
    while (x < 0.0f) x += y;
    return x;
}
static inline float acosf(float x) { (void)x; return 0.0f; } /* unused by vkcube */

#endif
