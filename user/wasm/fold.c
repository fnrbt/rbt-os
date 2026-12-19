// A single RBX word in and out. Unsigned arithmetic wraps modulo 2^64.
typedef unsigned long long word;

word fold(word x) {
    return (x ^ (x >> 32)) * 7 + 11;
}
