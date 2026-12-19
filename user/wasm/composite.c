// A 12-byte unaligned record in one page of Wasm linear memory.
// The host supplies one Renderer/1 operation, not a service resolver.
typedef unsigned int pixel;
typedef unsigned long long word;

struct __attribute__((packed)) request {
    pixel src, dst, out;
};

__attribute__((import_module("rbt"), import_name("call")))
extern word call(word pair);

word composite(word offset) {
    volatile struct request *r = (volatile struct request *)(unsigned int)offset;
    pixel src = r->src;
    pixel dst = r->dst;
    r->out = (pixel)call(((word)src << 32) | dst);
    return r->out;
}
