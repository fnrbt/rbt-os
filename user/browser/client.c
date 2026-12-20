// Freestanding SysV host for EngineImage's BLV4 document worker. The same
// ELF runs in ring 3 and in the Linux ABI check. No libc or managed runtime.
#include <stdint.h>
#include <stddef.h>
#include "engine.h"

typedef unsigned char byte;
#define COUNT(a) (sizeof(a)/sizeof(*(a)))
static long call(long nr, long a, long b, long c) {
    __asm__ volatile("syscall" : "+a"(nr) : "D"(a), "S"(b), "d"(c) : "rcx", "r11", "cc", "memory");
    return nr;
}
__attribute__((noreturn)) static void quit(long status) {
    call(60,status,0,0);
    __builtin_unreachable();
}
static void write_all(int fd, const void *p, long n) {
    while (n) {
        long wrote = call(1,fd,(long)p,n);
        if (wrote <= 0) quit(2);
        p = (const byte *)p + wrote;
        n -= wrote;
    }
}
static void log_text(const char *s) {
    long n = 0;
    while (s[n]) n++;
    write_all(2,s,n);
}
static void unavailable(const char *what) {
    log_text("[engine] unavailable: "); log_text(what); log_text("\n"); quit(3);
}
static void fail(const char *what, long value) __attribute__((noreturn));
static void fail(const char *what, long value) {
    char n[17] = {0};
    for (int i = 15; i >= 0; i--, value >>= 4) n[i] = "0123456789abcdef"[value & 15];
    log_text("[engine] "); log_text(what); log_text(" 0x"); log_text(n); log_text("\n"); quit(4);
}
static void copy(byte *dst, const byte *src, long n) {
    __asm__ volatile("rep movsb" : "+D"(dst), "+S"(src), "+c"(n) :: "memory");
}
#ifndef RBT_LIVE
static int equal(const byte *a, const byte *b, long n) {
    for (long i=0; i<n; i++) if (a[i]!=b[i]) return 0;
    return 1;
}
#endif
static uint32_t u32(const byte *p) {
    uint32_t i;
    __builtin_memcpy(&i,p,4);
    return i;
}

// The VM owns handles, not pointers. Builders are mutable until commit;
// requests and responses coexist (the VM makes nested synchronous queries).
#ifdef RBT_LIVE
#define CAPACITY (4*1024*1024)
#else
#define CAPACITY (1024*1024)
#endif
struct chain { long refs, size; unsigned pending; byte data[CAPACITY]; };
static struct chain chains[96];
static struct chain *lookup(long id) {
    if (id == INPUT) return chains;
    if (id <= 0 || id >= (long)COUNT(chains) || !chains[id].refs) fail("invalid chain",id);
    return chains + id;
}
static long begin(void) {
    for (unsigned i=1; i<COUNT(chains); i++) {
        struct chain *b = chains+i;
        if (!b->refs) { b->refs=-1; b->size=0; b->pending=0; return i; }
    }
    fail("chain limit",COUNT(chains));
}
static long append(struct chain *b, const byte *data, long n) {
    if (b->refs!=-1 || n<0 || n>CAPACITY-b->size) return 0;
    copy(b->data+b->size,data,n);
    b->size+=n;
    return 1;
}
static long put_byte(long id, long c) {
    byte v = c;
    return append(lookup(id), &v, 1);
}
static long code_unit(long id, unsigned c) {
    struct chain *b = lookup(id);
    if (b->pending) {
        unsigned lead=b->pending;
        b->pending=0;
        if (c>=0xdc00 && c<=0xdfff) c=0x10000 + ((lead-0xd800)<<10) + (c-0xdc00);
        else if (!code_unit(id,0xfffd)) return 0;
    }
    if (c>=0xd800 && c<=0xdbff) { b->pending=c; return 1; }
    if (c>=0xdc00 && c<=0xdfff) c=0xfffd;
    byte out[4];
    int len=c<128?1:c<2048?2:c<65536?3:4;
    for (int i=len-1; i; i--, c>>=6) out[i]=128|(c&63);
    out[0]=c|(len==1?0:len==2?192:len==3?224:240);
    return append(b,out,len);
}
static long commit(long id) {
    struct chain *b = lookup(id);
    if (b->refs!=-1) fail("duplicate commit",id);
    if (b->pending) { b->pending=0; if (!code_unit(id,0xfffd)) fail("chain capacity",id); }
    b->refs=b->size!=0;
    return b->refs?id:0;
}
static long abort_builder(long id) {
    struct chain *b=lookup(id);
    if (b->refs!=-1) return 0;
    b->refs=0;
    return 1;
}
static long retain(long id) {
    if (!id) return 0;
    struct chain *b=lookup(id);
    if (b->refs<1) return 0;
    b->refs++;
    return 1;
}
static long release(long id) {
    if (!id) return 0;
    struct chain *b=lookup(id);
    if (b->refs<1) return 0;
    b->refs--;
    return 1;
}
static long length(long id) { return id ? lookup(id)->size : 0; }
static long get_byte(long id, long offset) {
    return offset>=0 && offset<length(id) ? lookup(id)->data[offset] : 0;
}
static long block_length(const byte *block) {
    if (!block || block[0]!=BLOCK_TAG || block[1]!=1) fail("expected byte array",(long)block);
    return u32(block+BLOCK_LENGTH);
}
static long read_bytes(long id, byte *block, long offset) {
    long n=length(id)-offset;
    if (offset<0 || n<=0) return 0;
    if (n>block_length(block)) n=block_length(block);
    copy(block+BLOCK_DATA,lookup(id)->data+offset,n);
    return n;
}
static long put_bytes(long id, const byte *block, long count) {
    return count<=block_length(block) && append(lookup(id),block+BLOCK_DATA,count);
}
static long from_string(const byte *block) {
    if (!block || *block!=STRING_TAG) return -1;
    const uint16_t *s=(const uint16_t *)(block+STRING_DATA);
    long id=begin();
    for (unsigned i=0; i<(u32(block)>>8); i++)
        if (!code_unit(id,s[i])) { abort_builder(id); return -1; }
    return commit(id);
}
static long slice(long id,long offset,long count) {
    if (offset<0 || count<0 || offset>length(id)-count) return -1;
    if (!count) return 0;
    long r=begin();
    append(lookup(r),lookup(id)->data+offset,count);
    return commit(r);
}
static long concat(long left,long right) {
    if (length(left)+length(right)>CAPACITY) return -1;
    long r=begin();
    if (left) append(lookup(r),lookup(left)->data,length(left));
    if (right) append(lookup(r),lookup(right)->data,length(right));
    return commit(r);
}
static long clock_time(long which, long *ts) { return call(228,which,(long)ts,0); }
static long millis(long which) {
    long ts[2];
    if (clock_time(which,ts)) fail("clock_gettime",which);
    return ts[0]*1000+ts[1]/1000000;
}
static long monotonic(void) { return millis(1); }
static long wall_time(void) { return millis(0); }
static long epoch, timer_count, next_timer=-1, next_task=-1, execution_start;
static long callback_start=-1, callback_id, turn_spent;
static long now(void) { return monotonic()-epoch; }
static long publish(long n,long timer,long task) {
    timer_count=n; next_timer=timer; next_task=task;
    return 1;
}
static long begin_script(void) {
    long previous=execution_start;
    execution_start=monotonic();
    return previous;
}
static long end_script(long previous) {
    long elapsed=monotonic()-execution_start;
    execution_start=previous;
    if (elapsed>15000) fail("script deadline",elapsed);
    return 0;
}
// There is no ambient network or worker capability. Input comes via document
// operation 4, not the auxiliary completion ring. Timers belong to the VM.
static long async_ready(void) { return turn_spent>=100; }
static long timer_enter(long id, long kind) {
    (void)kind;
    callback_start=monotonic();
    callback_id=id;
    return 1;
}
static long timer_leave(long id) {
    if (callback_start<0 || callback_id!=id) fail("unmatched timer",id);
    turn_spent+=monotonic()-callback_start;
    callback_start=-1;
    return 1;
}
// These imports ask about external resources only. A sealed offline world
// has no pending fetch/socket completions, navigation or module graph.
static long offline(void) { return 0; }
static long sweep(void) {
    turn_spent=0;
    return timer_count>0 && next_timer>=0 && next_timer<=now();
}
static long source_url, import_base;
static long script_origin(const byte *url,const byte *base) {
    release(source_url);
    release(import_base);
    source_url=from_string(url);
    import_base=from_string(base);
    return 0;
}
#ifdef RBT_LIVE
#include "live.h"
// Both VM providers transfer a source chain and define zero as failure.
// This image has no compiler for downloaded scripts.
static long reject_script(long id) {
    release(id);
    log_text("[engine] downloaded script unavailable: no compiler\n");
    return 0;
}
#else
static long compile_script(long id) {
    long entry=0;
    for (size_t i=0; i!=COUNT(scripts); i++) {
        if (length(id)==scripts[i].size && equal(lookup(id)->data,scripts[i].source,length(id))) {
            entry=scripts[i].entry;
            break;
        }
    }
    release(id);
    if (!entry) {
        if (source_url>0) write_all(2,lookup(source_url)->data,length(source_url));
        if (import_base>0) write_all(2,lookup(import_base)->data,length(import_base));
        unavailable("script outside the linked document");
    }
    return entry;
}
#endif
static long marks[256];
static long query(long request) {
    struct chain *b=lookup(request);
    long response=begin();
    if (b->size==1 && b->data[0]==201) {
#ifdef RBT_LIVE
        put_byte(response,16); // extended media controls
#else
        put_byte(response,0);
#endif
    } else if (b->size==2 && b->data[0]==200) {
        marks[b->data[1]]=now();
        put_byte(response,9);
#ifdef RBT_LIVE
    } else resource_query(b,response);
#else
    } else if (b->size==1 && b->data[0]==21) {
        // No system font catalog was delegated; the VM's no-face response.
        append(lookup(response),(byte[]){21,0,0,0,0},5);
    } else if (b->size>=5 && b->data[0]==19) {
        uint32_t n=u32(b->data+1);
        if (n>(CAPACITY-5)/8) fail("font query size",n);
        append(lookup(response),b->data,5);
        while (n--) append(lookup(response),(byte[8]){0},8);
    } else fail("unsupported engine query",b->data[0]);
#endif
    release(request);
    return commit(response);
}

#define HOST(key,fn) {"managed:browser_" key, (long)fn}
static const struct {const char *name; long target;} bindings[]={
    {"os:clock_gettime",(long)clock_time},
    {"managed:script_source_url",(long)script_origin},
    {"managed:runtime_host_now_ms",(long)monotonic},
    {"managed:runtime_host_date_now_ms",(long)wall_time},
    HOST("buffer_length",length), HOST("buffer_u8",get_byte), HOST("buffer_copy_bytes",read_bytes),
    HOST("buffer_release",release), HOST("buffer_retain",retain), HOST("buffer_from_string",from_string),
    HOST("buffer_slice",slice), HOST("buffer_append",concat),
    HOST("buffer_builder_begin",begin), HOST("buffer_builder_commit",commit), HOST("buffer_builder_abort",abort_builder),
    HOST("buffer_builder_byte",put_byte), HOST("buffer_builder_bytes",put_bytes), HOST("buffer_builder_code_unit",code_unit),
    HOST("engine_query",query), HOST("host_now_ms",now), HOST("host_timer_publish_hints",publish),
    HOST("host_async_ready",async_ready), HOST("vm_yield_active",offline),
    HOST("vm_sweep_async",sweep), HOST("vm_next_event",offline), HOST("vm_has_navigation",offline),
    HOST("host_timer_callback_enter",timer_enter), HOST("host_timer_callback_leave",timer_leave),
    HOST("host_timer_callback_debug_enabled",offline),
    HOST("take_resolved_modules",offline),
#ifdef RBT_LIVE
    HOST("execute_module_script_resolve",reject_script),
    HOST("execute_dynamic_module_script_resolve",reject_script),
    HOST("compile_classic_script",reject_script), HOST("compile_page_script",reject_script),
#else
    HOST("compile_classic_script",compile_script), HOST("compile_page_script",compile_script),
#endif
    HOST("begin_classic_script_execution",begin_script), HOST("end_classic_script_execution",end_script),
    HOST("begin_page_script_execution",begin_script), HOST("end_page_script_execution",end_script)
};
static void bind(void) {
    long *slots=(long *)SLOTS;
    for (unsigned i=0; i<COUNT(imports); i++) {
        slots[i]=(long)missing[i];
        for (unsigned j=0; j<COUNT(bindings); j++) {
            const char *a=imports[i], *b=bindings[j].name;
            while (*a && *a==*b) { a++; b++; }
            if (!*a && !*b) { slots[i]=bindings[j].target; break; }
        }
    }
}
static long enter(long entry) {
    for (unsigned i=0; i<COUNT(clear_fields); i++) *(long *)(CONTEXT+clear_fields[i])=0;
    *(long *)(CONTEXT+BASELINE_SITE)=-1;
    *(long *)(CONTEXT+STACK_LIMIT)=(long)&entry-(7L<<20);
    return ((long (*)(long))entry)(CONTEXT);
}
static long document(const byte *data,long size) {
    if (size>CAPACITY) fail("oversized request",size);
    chains->size=size;
    chains->refs=1;
    copy(chains->data,data,size);
    long result=enter(DISPATCH);
    struct chain *r=lookup(result);
    if (r->size<1 || r->data[0]) {
        if (r->size>=5) for (int i=5;i<r->size;i+=2) write_all(2,r->data+i,1);
        fail(" document operation",data[0]);
    }
    return result;
}
#ifndef RBT_LIVE
static byte ops[4096];
static uint32_t ops_size;
static void frame(int profile) {
    long id=document(tick_request,sizeof tick_request);
    struct chain *b=lookup(id);
    if (b->size<40) fail("short frame",b->size);
    long cursor=33L+2L*u32(b->data+17);
    if (cursor>=b->size) fail("invalid title",cursor);
    cursor+=b->data[cursor]?14:6;
    if (cursor>=b->size) fail("invalid frame",cursor);
    if (!b->data[cursor++]) {
        long n=b->size-cursor;
        if (n<4 || n>(long)sizeof ops) fail("display list size",n);
        ops_size=n;
        copy(ops,b->data+cursor,n);
    }
    release(id);
    if (!ops_size) fail("no display list",0);
    uint32_t header=ops_size;
    if (profile) {
        long state=enter(PROFILE);
        if (state!=JS_TRUE && state!=JS_FALSE) fail("profile completion",state);
        header|=(state==JS_TRUE?129u:128u)<<24;
    }
    write_all(1,&header,4);
    write_all(1,ops,ops_size);
}
static long read_input(byte *input) { return call(0,0,(long)input,1); }
// Return 0 on a scheduled VM turn, 1 for an input event, -1 for EOF.
static int next_event(byte *input) {
    long deadline=next_timer;
    if (next_task>=0 && (deadline<0 || next_task<deadline)) deadline=next_task;
    if (timer_count>0 && deadline>=0) {
        long delay=deadline-now();
        _Alignas(8) struct { int fd; short events,revents; } fds={0,1,0};
        long ready=call(7,(long)&fds,1,delay<=0?0:delay>2147483647?2147483647:delay);
        if (ready<0) fail("poll",ready);
        if (!ready) return 0;
    }
    return read_input(input)==1?1:-1;
}
#endif
static void turn(long reply) {
    while (length(reply)==2 && get_byte(reply,1)) {
        release(reply);
        reply=document((byte[]){6},1);
    }
    release(reply);
}
#ifdef RBT_LIVE
#include "navigation.h"
#endif
__attribute__((force_align_arg_pointer,noreturn)) void _start(void) {
    bind();
    epoch=monotonic();
#ifdef RBT_LIVE
    browse();
#else
    byte input;
    if (read_input(&input)!=1 || (input!=63 && input!=128 && input!=129)) fail("missing greeting",0);
    int profile=input!=63;
    release(document(open_request,sizeof open_request));
    for (unsigned i=0; i<COUNT(installers); i++) enter(installers[i]);
    byte install[]={5,0};
    turn(document(install,sizeof install));
    if (input==129) enter(RESTORE);
    frame(profile);
    for (;;) {
        int event=next_event(&input);
        if (event<0) break;
        if (!event) {
            turn(document((byte[]){6},1));
            frame(profile);
            continue;
        }
        byte key=input&127;
        if (key<32 || key>=127) fail("invalid key",input);
        byte request[]={4,5,1,0,0,0,key,0,input>>7,0};
        release(document(request,sizeof request));
        request[1]=11;
        release(document(request,sizeof request));
        frame(profile);
    }
    release(document((byte[]){3},1));
#endif
    quit(0);
}
