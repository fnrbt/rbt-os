// Linux loopback adapter for the production live guest's VM wire and chains.
// Connect, nonblocking reads and cancellation use Linux equivalents.
#include <arpa/inet.h>
#include <assert.h>
#include <errno.h>
#include <poll.h>
#include <stdio.h>
#include <string.h>
#include <unistd.h>
#define _start browser_start
#define bind browser_bind
#define web_open guest_open
#define web_try_read guest_try_read
#define web_cancelled guest_cancelled
#include "../user/browser/client.c"
#undef web_cancelled
#undef web_open
#undef web_try_read
#undef bind
#undef _start

static long deadline;
static int waiting;
long web_try_read(long fd,void *buf,unsigned n) {
    waiting=fd;
    long result=recv(fd,buf,n,MSG_DONTWAIT);
    return result<0 ? -errno : result;
}
int web_cancelled(void) { return monotonic() >= deadline; }
long web_open(const char *host,unsigned port) {
    struct sockaddr_in address={.sin_family=AF_INET,.sin_port=htons(port)};
    assert(inet_pton(AF_INET,host,&address.sin_addr)==1);
    assert(ntohl(address.sin_addr.s_addr)==INADDR_LOOPBACK);
    int fd=socket(AF_INET,SOCK_STREAM,0);
    assert(fd>=0 && connect(fd,(struct sockaddr *)&address,sizeof address)==0);
    return fd;
}

static long request(int tag) {
    long id=begin();
    put_byte(id,tag);
    return id;
}
static long answer(long id,int tag) {
    long reply=query(commit(id));
    assert(get_byte(reply,0)==tag);
    return reply;
}
static void check_text(long reply,int offset,const char *expected) {
    char value[4096];
    long n=length(reply)-offset;
    assert(wire_text(lookup(reply)->data+offset,n,value,sizeof value)==n);
    assert(!strcmp(value,expected));
    release(reply);
}
static void cookie_set(const char *value) {
    long id=request(205);
    put_byte(id,1); wire_string(id,page_url); wire_string(id,value);
    release(answer(id,9));
}
static void cookie_check(const char *expected) {
    long id=request(205);
    put_byte(id,0); wire_string(id,page_url);
    check_text(answer(id,1),1,expected);
}
static void body_check(int tag,const char *url,const char *info,const char *data,unsigned size) {
    long id=request(tag);
    wire_string(id,url);
    long reply=answer(id,10);
    long body=u32(lookup(reply)->data+1);
    assert(length(body)==size && (!size || !memcmp(lookup(body)->data,data,size)));
    check_text(reply,5,info);
    release(body);
}
static void reject_url(int tag,const char *url) {
    long id=request(tag);
    wire_string(id,url);
    release(answer(id,2));
}
static void check_woff(const char *path) {
    byte input[512], sfnt[512];
    FILE *file=fopen(path,"rb");
    assert(file);
    unsigned n=fread(input,1,sizeof input,file);
    fclose(file);
    unsigned size=resource_woff(input,n,sfnt);
    assert(size==108 && font_be32(sfnt)==0x10000);
    assert(!memcmp(sfnt+12,"head",4) && font_be32(sfnt+20)==44);
    assert(!memcmp(sfnt+28,"maxp",4) && font_be32(sfnt+36)==100);
    assert(font_be32(sfnt+56)==0x5f0f3cf5 && font_be16(sfnt+104)==123);
    unsigned sum=0;
    for (unsigned i=0;i<size;i+=4) sum+=font_be32(sfnt+i);
    assert(sum==0xb1b0afba);
    // Inconsistent decompressed size and wrapping table ranges must fail.
    input[59]++;
    assert(!resource_woff(input,n,sfnt));
    input[59]--;
    memset(input+48,0xff,4);
    assert(!resource_woff(input,n,sfnt));
}
static void check_progressive(void) {
    struct resource_stream *s=resource_streams;
    s->id=17;
    s->loop=1;
    s->flush_at=monotonic()+100;
    s->job=http_download("/movie",page_url,HTTP_EMBED,RESOURCE_MEDIA_MAX);
    assert(s->job);
    // No body until the VM fetches /start. A blocking media read deadlocks.
    resources_pump();
    assert(resources_pending());
    char url[HTTP_URL_MAX];
    assert(!http_resolve(page_url,"/start",url));
    body_check(2,"/start",url,"ok",2);
    unsigned offset=0;
    while (resources_pending()) {
        assert(!web_cancelled());
        byte cmd[10];
        unsigned count;
        int n=resource_next(s,cmd,&count);
        if (!n) {
            struct pollfd fd={waiting,POLLIN,0};
            assert(poll(&fd,1,10)>=0);
            continue;
        }
        assert(n==6 && u32(cmd+1)==17);
        if (!offset) {
            assert(cmd[0]==209 && cmd[5]==1 && count>0);
            // No EOF until the VM consumes the first progressive grant.
            assert(!http_resolve(page_url,"/finish",url));
            body_check(2,"/finish",url,"done",4);
        } else assert(cmd[0]==210 && cmd[5]==!s->job);
        for (unsigned i=0;i<count;i++) assert(s->input[i]==(byte)(offset+i));
        offset+=count;
        resource_sent(s,count);
    }
    assert(offset==131333);
    for (int i=0;i<2;i++) {
        s->job=http_download("/stall",page_url,HTTP_EMBED,RESOURCE_MEDIA_MAX);
        assert(s->job);
        resources_pump();
        assert(resources_pending());
        if (i) resources_reset();
        else resource_cancel(s->id);
        assert(!resources_pending());
    }
}
int main(int argc,char **argv) {
    assert(argc==3 && strlen(argv[1])<sizeof page_url);
    strcpy(page_url,argv[1]);
    deadline=monotonic()+5000;
    cookie_set("visible=one; Path=/");
    cookie_check("visible=one");
    long id=request(205);
    put_byte(id,0); wire_string(id,"http://127.0.0.1:9/");
    release(answer(id,2));

    id=request(22);
    put_int(id,3);
    wire_string(id,"/first"); wire_string(id,"/missing"); wire_string(id,"/other.css");
    release(answer(id,9));
    // An import can consume a sibling first; errors aren't retried either.
    char url[HTTP_URL_MAX];
    assert(!http_resolve(page_url,"/other.css",url));
    body_check(2,"/other.css",url,"b{}",3);
    reject_url(2,"/missing");
    assert(!http_resolve(page_url,"/styles/a.css",url));
    body_check(2,"/first",url,"a{}",3);
    cookie_set("private=overwritten; Path=/");
    cookie_check("visible=one");
    assert(!http_resolve(page_url,"/app.js",url));
    body_check(15,"/app.js",url,"/*\xc3\xa9*/",6);
    cookie_check("visible=one; loaded=yes");

    body_check(7,"data:image/svg+xml,%3Csvg/%3E#icon","image/svg+xml","<svg/>",6);
    const char *data="data:text/plain;base64,QQ%0AAr%2Fw%3D%3D";
    body_check(2,data,data,"A\0+\xff",4);
    reject_url(7,"data:image/svg+xml;base64,dw=");
    reject_url(9,"data:font/woff;base64,AA===");
    reject_url(15,"file:///app.js");
    id=request(204); put_int(id,65536);
    long reply=answer(id,10), body=u32(lookup(reply)->data+1);
    assert(length(body)==65536 && length(reply)==5);
    release(body); release(reply);
    id=request(204); put_int(id,65537); release(answer(id,2));
    id=request(204); put_int(id,-1); release(answer(id,2));
    check_woff(argv[2]);
    check_progressive();
    resources_reset();
    for (unsigned i=1;i<COUNT(chains);i++) assert(!chains[i].refs);
    return 0;
}
