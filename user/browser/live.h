// The VM sees only the streams and services delegated to this document.
#include "http/http.h"
static char page_url[4096];
static long text_length(const char *s) {
    long n=0;
    while (s[n]) n++;
    return n;
}
long web_open(const char *host,unsigned port) { return call(507,(long)host,text_length(host),port); }
long web_open_tls(const char *host,unsigned port) { return call(513,(long)host,text_length(host),port); }
long web_read(long fd,void *buf,unsigned n) { return call(0,fd,(long)buf,n); }
long web_try_read(long fd,void *buf,unsigned n) { return call(511,fd,(long)buf,n); }
long web_write(long fd,const void *buf,unsigned n) { return call(1,fd,(long)buf,n); }
void web_close(long fd) { call(3,fd,0,0); }
long web_time(void) { return wall_time(); }
int web_cancelled(void) { return call(508,0,0,0)!=0; }
static void put_int(long id,int n) {
    if (!append(lookup(id),(byte *)&n,4)) fail("wire integer",id);
}
static void put_double(long id,double d) {
    if (!append(lookup(id),(byte *)&d,8)) fail("wire number",id);
}
static void wire_utf8(long id,const byte *p,long size) {
    struct chain *b=lookup(id);
    long start=b->size;
    put_int(id,0);
    for (long i=0;i<size;) {
        unsigned c=p[i++];
        if (c>=128) {
            int n=c<194 || c>244 ? -1 : c<224 ? 1 : c<240 ? 2 : 3;
            unsigned minimum=n==1?128:n==2?2048:65536;
            c&=n==1?31:n==2?15:7;
            while (n>0 && i<size && (p[i]&192)==128) { c=c*64+(p[i++]&63); n--; }
            if (n || c<minimum || c>0x10ffff || (c>=0xd800 && c<=0xdfff)) c=0xfffd;
        }
        uint16_t units[2]={(uint16_t)c,0};
        if (c>=65536) { c-=65536; units[0]=0xd800+(c>>10); units[1]=0xdc00+(c&1023); }
        if (!append(b,(byte *)units,units[1]?4:2)) fail("wire text",size);
    }
    uint32_t count=(b->size-start-4)/2;
    copy(b->data+start,(byte *)&count,4);
}
static void wire_string(long id,const char *s) { wire_utf8(id,(const byte *)s,text_length(s)); }
static int wire_text(const byte *p,long size,char *out,unsigned cap) {
    if (size<4 || u32(p)>(size-4)/2) return -1;
    long id=begin();
    unsigned count=u32(p);
    for (unsigned i=0;i<count;i++) {
        unsigned c=p[4+2*i]+256u*p[5+2*i];
        if (!c || !code_unit(id,c)) { abort_builder(id); return -1; }
    }
    long source=commit(id), n=length(source);
    if (n<cap) {
        if (n) copy((byte *)out,lookup(source)->data,n);
        out[n]=0;
    }
    release(source);
    return n<cap ? (int)(4+2*count) : -1;
}
#include "resources.h"
