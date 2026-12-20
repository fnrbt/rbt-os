// Single-threaded, freestanding frontend to Js.Compile.BaselineV4. No source
// bytes or script entry points are required when the image is linked.
#pragma once
struct js_spelling { const char *text; unsigned char length, token; };
struct js_binary { unsigned char precedence; long word; };
#include "baseline_words.h"

#define JS_LEN(a) (sizeof(a)/sizeof(*(a)))
#define JS_CELL(address) (*(long *)(address))
static long baseline_bump_epoch(long symbol) {
    (void)symbol;
    return ++JS_CELL(B4_Epoch);
}
static long baseline_error_frames(long sp) {
    long current = JS_CELL(B4_Current);
    log_text("[js] ReferenceError, function ");
    char buf[32], *p = buf + sizeof buf;
    unsigned long n = current < 0 ? -current : current;
    do *--p = '0' + n%10; while ((n /= 10));
    if (current < 0) *--p = '-';
    write_all(2,p,buf+sizeof buf-p);
    log_text("\n");
    return sp;
}

// Everything except the literal pool, FuncTable, ic data and sealed native
// pages is scratch, released as a unit even on syntax and admission errors.
static void *js_escape[5];
static unsigned js_location;
__attribute__((noreturn)) static void js_reject(const char *reason) {
    char buf[16], *p = buf + sizeof buf;
    unsigned n = js_location;
    do *--p = '0' + n%10; while ((n /= 10));
    log_text("[js] compilation rejected at UTF-16 offset ");
    write_all(2,p,buf+sizeof buf-p);
    log_text(": "); log_text(reason); log_text("\n");
    __builtin_longjmp(js_escape,1);
}

// NameSymbols.internNameInfo: the baseline IC words use the same UTF-16 FNV
// hash, permanent compressed string, name index and open-addressed map as the
// snapshot. Resize in the existing reserved range. No movable GC pointers.
struct js_name { uint32_t bits, flags; uint64_t hash; };
struct js_map { uint64_t hash; uint32_t symbol, pad; };
#define JS_NAMES ((struct js_name *)JS_CELL(B4_Names))
#define JS_MAP ((struct js_map *)JS_CELL(B4_Map))
static long js_perm = B4_Strings;
static void *js_permanent(unsigned size) {
    long addr = js_perm;
    long end = addr + ((size+7u)&~7u);
    if (end > B4_Limit) js_reject("permanent string space exhausted");
    js_perm = end;
    return (void *)addr;
}
static void js_rehash(unsigned capacity) {
    for (unsigned i=0; i<capacity; ++i) JS_MAP[i].symbol = 0;
    for (unsigned i=1; i<JS_CELL(B4_NameCount); ++i) {
        uint64_t hash = JS_NAMES[i].hash;
        unsigned pos = hash & (capacity-1);
        while (JS_MAP[pos].symbol) pos = (pos+1)&(capacity-1);
        JS_MAP[pos] = (struct js_map){hash,i,0};
    }
    JS_CELL(B4_MapCapacity) = capacity;
}
static unsigned js_intern(const uint16_t *s, unsigned length) {
    uint64_t hash = 0xcbf29ce484222325ULL;
    for (unsigned i=0; i<length; ++i) hash = (hash^s[i])*0x100000001b3ULL;
    unsigned capacity = JS_CELL(B4_MapCapacity), count = JS_CELL(B4_NameCount);
    unsigned pos = hash & (capacity-1);
    for (; JS_MAP[pos].symbol; pos = (pos+1)&(capacity-1)) {
        if (JS_MAP[pos].hash != hash) continue;
        unsigned symbol = JS_MAP[pos].symbol;
        const byte *text = (const byte *)(B4_Heap + JS_NAMES[symbol].bits);
        if (u32(text)>>8 != length) continue;
        const uint16_t *chars = (const uint16_t *)(text + STRING_DATA);
        unsigned i = 0;
        while (i<length && chars[i]==s[i]) ++i;
        if (i==length) return symbol;
    }
    if (count*4 >= capacity*3) {
        if (capacity >= 4194304) js_reject("name map exhausted");
        js_rehash(2*capacity);
        return js_intern(s,length);
    }
    byte *str = js_permanent(STRING_DATA + length*2);
    *(uint32_t *)str = (length<<8) | STRING_TAG;
    copy(str+STRING_DATA,(const byte *)s,length*2);
    JS_NAMES[count] = (struct js_name){(long)str-B4_Heap,0,hash};
    JS_MAP[pos] = (struct js_map){hash,count,0};
    if (count >= JS_CELL(B4_NameCapacity)) JS_CELL(B4_NameCapacity) *= 2;
    JS_CELL(B4_NameCount) = count+1;
    return count;
}
static long js_ic(unsigned symbol) {
    long index = JS_CELL(B4_ICCount);
    if (index >= B4_ICLimit) js_reject("inline cache limit");
    long slot = JS_CELL(B4_ICBase)+index*B4_ICSize;
    JS_CELL(slot) = 0;
    for (int i=8; i<72; i+=16) {
        JS_CELL(slot+i) = 0xdeadbeefL;
        JS_CELL(slot+i+8) = 0;
    }
    JS_CELL(slot+72) = symbol ? (0x344e4943L<<32) | JS_NAMES[symbol].bits : 0;
    JS_CELL(slot+80) = symbol ? JS_NAMES[symbol].hash : 0;
    ++JS_CELL(B4_ICCount);
    return slot;
}

#include "syntax.h"
#include "emit.h"

struct js_checkpoint { long perm, count, ic; };
static struct js_checkpoint js_checkpoint(void) {
    return (struct js_checkpoint){js_perm,JS_CELL(B4_NameCount),JS_CELL(B4_ICCount)};
}
static void js_rollback(struct js_checkpoint saved) {
    js_perm=saved.perm;
    JS_CELL(B4_ICCount)=saved.ic;
    if (JS_CELL(B4_NameCount)!=saved.count) {
        JS_CELL(B4_NameCount)=saved.count;
        js_rehash(JS_CELL(B4_MapCapacity));
    }
}
static long compile_js(const byte *src, long size) {
    struct js_checkpoint saved=js_checkpoint();
    if (__builtin_setjmp(js_escape)) {
        js_rollback(saved);
        return 0;
    }
    js_parse(src,size);
    return js_publish();
}
