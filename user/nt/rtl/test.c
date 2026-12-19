#include "rtl.h"
#include <stdio.h>
#include <stdlib.h>
#include <string.h>

void test_image(void);
static void check(int ok, const char *what) { if (!ok) { fprintf(stderr, "FAIL: %s\n", what); exit(1); } }
static WCHAR upcase_ref(WCHAR c) { return c >= 'a' && c <= 'z' ? c - ('a' - 'A') : c; }
static unsigned rnd(void) { static unsigned s=0x145f39u; s ^= s<<13; s ^= s>>17; s ^= s<<5; return s; }
static ULONG find_ref(const ULONG *b, ULONG size, ULONG n, ULONG hint)
{
    if (n > size) return MAXINDEX;
    if (hint >= size) hint=0;
    if (!n) return hint & ~7u;
    for (unsigned pass=0; pass < (hint ? 2u : 1u); ++pass) {
        ULONG begin=pass ? 0 : hint, end=pass ? (hint+n < size ? hint+n : size) : size;
        for (ULONG i=begin; i+n<=end; ++i) {
            ULONG j=0; while (j<n && ((b[(i+j)/32] >> ((i+j)%32)) & 1)) ++j;
            if (j==n) return i;
        }
    }
    return MAXINDEX;
}
static LONG compare_ref(const UNICODE_STRING *a,const UNICODE_STRING *b,int fold)
{
    unsigned n=(a->Length < b->Length ? a->Length : b->Length)/2;
    for(unsigned i=0;i<n;i++) { WCHAR x=a->Buffer[i],y=b->Buffer[i]; if(fold) { x=upcase_ref(x); y=upcase_ref(y); } if(x!=y) return (LONG)x-(LONG)y; }
    return (LONG)a->Length-(LONG)b->Length;
}
static void test_memory(void)
{
    unsigned char data[256], ref[256];
    for (unsigned k = 0; k < 2000; ++k) {
        for (unsigned i = 0; i < sizeof(data); ++i)
            data[i] = ref[i] = rnd();
        SIZE_T from = rnd() % 128, to = rnd() % 128, count = rnd() % 129;
        memmove(ref + to, ref + from, count);
        RtlMoveMemory(data + to, data + from, count);
        check(!memcmp(data, ref, sizeof(data)), "overlap-safe move");
        check(RtlCompareMemory(data, ref, sizeof(data)) == sizeof(data), "equal memory");
        SIZE_T mismatch = rnd() % sizeof(data);
        ref[mismatch] ^= 1;
        check(RtlCompareMemory(data, ref, sizeof(data)) == mismatch, "first differing byte");
        ref[mismatch] ^= 1;
        UCHAR value = rnd();
        memset(ref + to, value, count);
        RtlFillMemory(data + to, count, value);
        check(!memcmp(data, ref, sizeof(data)), "fill bounded byte range");
        memset(ref + from, 0, count);
        RtlZeroMemory(data + from, count);
        check(!memcmp(data, ref, sizeof(data)), "zero bounded byte range");
    }
    ULONG words[] = {0, 0, 0x11223344};
    RtlFillMemoryUlong(words, 2 * sizeof(*words) + 3, 0xdeadbeef);
    check(RtlCompareMemoryUlong(words, sizeof(words), 0xdeadbeef) == 2 * sizeof(*words) &&
          words[2] == 0x11223344, "fill and compare complete ULONGs only");
    ULONGLONG qwords[] = {0, 0, 0x1122334455667788};
    RtlFillMemoryUlonglong(qwords, 2 * sizeof(*qwords) + 7, 0xdeadbeeffeedface);
    check(qwords[0] == 0xdeadbeeffeedface && qwords[1] == 0xdeadbeeffeedface &&
          qwords[2] == 0x1122334455667788, "fill complete ULONGLONGs only");
}

int main(void)
{
    test_memory();
    test_image();
    for (unsigned ch = 0; ch < 65536; ++ch)
        check(RtlUpcaseUnicodeChar((WCHAR)ch) == upcase_ref((WCHAR)ch), "FreeLoader upcase");
    for (unsigned k=0;k<15000;k++) {
        ULONG buf[5], ref[5], size=rnd()%129, start=rnd()%(size+1), count=rnd()%(size-start+1);
        for (unsigned i=0;i<5;i++) buf[i]=ref[i]=rnd();
        RTL_BITMAP bm; RtlInitializeBitMap(&bm,buf,size);
        int set=rnd()&1; if(set) RtlSetBits(&bm,start,count); else RtlClearBits(&bm,start,count);
        for(ULONG i=start;i<start+count;i++) if(set) ref[i/32] |= 1u<<(i%32); else ref[i/32] &= ~(1u<<(i%32));
        check(!memcmp(buf,ref,sizeof(buf)),"bitmap range");
        ULONG n=rnd()% (size+3), hint=rnd()% (size+3);
        check(RtlFindSetBits(&bm,n,hint)==find_ref(ref,size,n,hint),"bitmap find");
        if(k%17==0) {
            RtlSetAllBits(&bm); for(ULONG i=0;i<(size+31)/32;i++) ref[i]=MAXINDEX;
            check(!memcmp(buf,ref,sizeof(buf)),"bitmap set all");
            RtlClearAllBits(&bm); for(ULONG i=0;i<(size+31)/32;i++) ref[i]=0;
            check(!memcmp(buf,ref,sizeof(buf)),"bitmap clear all");
        }
    }
    check(RtlFindSetBits(NULL,1,0)==MAXINDEX,"null bitmap");
    WCHAR a[17],b[17];
    for(unsigned k=0;k<15000;k++) {
        for(unsigned i=0;i<17;i++) { a[i]=(WCHAR)(rnd()%256); b[i]=(WCHAR)(rnd()%256); }
        if(k%3==0) memcpy(b,a,sizeof(a));
        UNICODE_STRING x={(USHORT)(rnd()%34),34,a}, y={(USHORT)(rnd()%34),34,b};
        for(int fold=0;fold<2;fold++) check(RtlCompareUnicodeString(&x,&y,fold)==compare_ref(&x,&y,fold),"unicode compare");
    }
    UNICODE_STRING s; WCHAR sample[]={'a','b',0};
    RtlInitUnicodeString(&s,sample); check(s.Length==4 && s.MaximumLength==6 && s.Buffer==sample,"unicode init");
    RtlInitUnicodeString(&s,NULL); check(!s.Length && !s.MaximumLength && !s.Buffer,"unicode null init");
    WCHAR *longstr=calloc(40001,sizeof(WCHAR)); check(longstr!=NULL,"allocation");
    for(unsigned i=0;i<40000;i++) longstr[i]='x';
    RtlInitUnicodeString(&s,longstr); check(s.Length==65532 && s.MaximumLength==65534,"unicode truncation"); free(longstr);
    puts("RTL host reference tests passed (memory, PE loader, bitmap, UTF-16)");
    return 0;
}
