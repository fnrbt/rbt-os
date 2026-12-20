// Browser.VmEntry synchronous queries. A reply builder belongs to query();
// successful body replies transfer a separate immutable chain to the VM.
#define RESOURCE_MEDIA_MAX (16u * 1024 * 1024)
#define RESOURCE_FONT_MAX (2u * 1024 * 1024)
#define RESOURCE_REPLY_MAX 65536
_Static_assert(CAPACITY >= RESOURCE_FONT_MAX, "resource chain too small");

static void resource_error(long response,const char *reason) {
    put_byte(response,2);
    wire_string(response,reason);
}
static void resource_body(long response,long body) {
    put_byte(response,10);
    put_int(response,body);
}

// data: is not an HTTP transaction. Decode escapes before forgiving base64,
// keeping %00 and '+' intact and excluding the URL fragment from the bytes.
static int resource_prefix(const char *s,const char *lower) {
    while (*lower) {
        unsigned c=(byte)*s++;
        if (c>='A' && c<='Z') c+='a'-'A';
        if (c!=(byte)*lower++) return 0;
    }
    return 1;
}
static int resource_hex(unsigned c) {
    if (c>='0' && c<='9') return c-'0';
    c|=32;
    if (c>='a' && c<='f') return c-'a'+10;
    return -1;
}
static int resource_data(const char *s,byte *out,unsigned capacity,struct http_response *r) {
    const char *p=s;
    while (*p && *p!=',' && *p!='#') p++;
    if (*p!=',') return 0;
    const char *end=p++;
    while (end>s && end[-1]==' ') end--;
    int base64=end-s>=7 && resource_prefix(end-7,";base64");
    if (base64) end-=7;
    while (s<end && *s==' ') s++;
    const char *type=s;
    while (s<end && *s!=';' && *s!=' ') s++;
    unsigned n=s-type;
    if (n>=sizeof r->type) return 0;
    if (!n) { type="text/plain"; n=10; }
    copy((byte *)r->type,(const byte *)type,n);
    r->type[n]=0;
    unsigned bits=0, acc=0, pad=0, size=0;
    while (*p && *p!='#') {
        unsigned c=(byte)*p++;
        if (c=='%' && p[0] && p[1]) {
            int hi=resource_hex(p[0]), lo=resource_hex(p[1]);
            if (hi>=0 && lo>=0) { c=16*hi+lo; p+=2; }
        }
        if (base64) {
            if (c==' ' || c=='\t' || c=='\n' || c=='\r' || c=='\f') continue;
            if (c=='=') { if (++pad>2) return 0; continue; }
            if (pad) return 0;
            if (c>='A' && c<='Z') c-='A';
            else if (c>='a' && c<='z') c=c-'a'+26;
            else if (c>='0' && c<='9') c=c-'0'+52;
            else if (c=='+') c=62;
            else if (c=='/') c=63;
            else return 0;
            acc=(acc<<6)|c;
            bits+=6;
            if (bits<8) continue;
            bits-=8;
            c=acc>>bits;
        }
        if (size==capacity) return 0;
        out[size++]=(byte)c;
    }
    if (bits==6 || (pad && bits!=2*pad)) return 0;
    r->size=size;
    r->url[0]=0; // caller retains the full data URL, possibly larger than HTTP_URL_MAX
    return 1;
}
static int resource_fetch(const char *url,unsigned mode,byte *out,unsigned capacity,struct http_response *r) {
    if (resource_prefix(url,"data:")) return resource_data(url+5,out,capacity,r);
    return !http_get(url,page_url,mode,out,capacity,r) && r->status>=200 && r->status<300;
}

// A batch is consumed once, by URL rather than index: an @import may take
// a later sibling first. Preserve failures as well as redirect destinations.
struct resource_sheet {
    char url[HTTP_URL_MAX];
    struct http_response result;
    long body; // -1 failed, 0 empty, positive transferred on consumption
};
static struct resource_sheet resource_sheets[8];
static void resource_clear_sheets(void) {
    for (unsigned i=0;i<COUNT(resource_sheets);i++) {
        struct resource_sheet *s=resource_sheets+i;
        if (s->url[0] && s->body>0) release(s->body);
        s->url[0]=0;
    }
}
static long resource_text_body(const char *url,unsigned mode,struct http_response *r) {
    long id=begin();
    struct chain *body=lookup(id);
    if (!resource_fetch(url,mode,body->data,CAPACITY,r)) {
        abort_builder(id);
        return -1;
    }
    body->size=r->size;
    return commit(id);
}
static void resource_prefetch(struct chain *b,long response) {
    if (b->size<5) return resource_error(response,"Missing stylesheet count");
    unsigned count=u32(b->data+1);
    if (count<2 || count>COUNT(resource_sheets)) return resource_error(response,"Invalid stylesheet count");
    long pos=5;
    for (unsigned i=0;i<count;i++) {
        if (b->size-pos<4 || u32(b->data+pos)>(b->size-pos-4)/2)
            return resource_error(response,"Truncated stylesheet batch");
        pos+=4+2*u32(b->data+pos);
    }
    if (pos!=b->size) return resource_error(response,"Trailing stylesheet bytes");
    resource_clear_sheets();
    pos=5;
    for (unsigned i=0;i<count;i++) {
        unsigned bytes=4+2*u32(b->data+pos);
        struct resource_sheet *s=resource_sheets+i;
        // Long inline URLs can be decoded on demand without network I/O.
        if (bytes<=4+2*sizeof s->url && wire_text(b->data+pos,bytes,s->url,sizeof s->url)>0 &&
            s->url[0] && !resource_prefix(s->url,"data:"))
            s->body=resource_text_body(s->url,HTTP_CORS,&s->result);
        else s->url[0]=0;
        pos+=bytes;
    }
    put_byte(response,9);
}
static void resource_text(int tag,const char *url,long response) {
    struct http_response result;
    const char *effective=result.url;
    long body;
    if (tag==2) {
        for (unsigned i=0;i<COUNT(resource_sheets);i++) {
            struct resource_sheet *s=resource_sheets+i;
            if (!s->url[0]) continue;
            unsigned n=0;
            while (url[n] && s->url[n]==url[n]) n++;
            if (!s->url[n] && !url[n]) {
                s->url[0]=0;
                body=s->body;
                effective=s->result.url;
                goto answer;
            }
        }
    }
    body=resource_text_body(url,tag==15 ? HTTP_EMBED : HTTP_CORS,&result);
answer:
    if (body<0) return resource_error(response,"Resource fetch failed");
    resource_body(response,body);
    wire_string(response,*effective ? effective : url);
}

// WOFF 1.0 is a directory of individually zlib-compressed sfnt tables.
// Reconstruct one sfnt for both the VM shaper and the OS glyph rasterizer.
static unsigned font_be16(const byte *p) { return (p[0]<<8)|p[1]; }
static unsigned font_be32(const byte *p) { return __builtin_bswap32(u32(p)); }
static void font_put16(byte *p,unsigned n) { p[0]=n>>8; p[1]=n; }
static void font_put32(byte *p,unsigned n) { font_put16(p,n>>16); font_put16(p+2,n); }
static unsigned resource_woff(const byte *src,unsigned n,byte *dst) {
    if (n<44 || font_be32(src+8)!=n || font_be16(src+14)) return 0;
    unsigned count=font_be16(src+12), total=font_be32(src+16);
    unsigned dir=44+20*count, pos=12+16*count;
    if (!count || count>4095 || dir>n || total<pos || total>RESOURCE_FONT_MAX) return 0;
    unsigned power=1, log=0, head=0;
    while (2*power<=count) { power*=2; log++; }
    copy(dst,src+4,4);
    font_put16(dst+4,count);
    font_put16(dst+6,power*16);
    font_put16(dst+8,log);
    font_put16(dst+10,(count-power)*16);
    for (unsigned i=0;i<count;i++) {
        const byte *table=src+44+i*20;
        byte *entry=dst+12+i*16;
        unsigned offset=font_be32(table+4), packed=font_be32(table+8), size=font_be32(table+12);
        if (offset<dir || offset>n || packed>n-offset || packed>size || size>total-pos ||
            (i && font_be32(table)<=font_be32(table-20))) return 0;
        unsigned padded=(size+3)&~3u;
        if (padded>total-pos) return 0;
        copy(entry,table,4);
        copy(entry+4,table+16,4);
        font_put32(entry+8,pos);
        font_put32(entry+12,size);
        if (packed==size) copy(dst+pos,src+offset,size);
        else if (http_inflate(src+offset,packed,dst+pos,size)!=(int)size) return 0;
        if (font_be32(table)==0x68656164 && size>=12) head=pos;
        for (unsigned j=size;j<padded;j++) dst[pos+j]=0;
        pos+=padded;
    }
    if (pos!=total || !head) return 0;
    font_put32(dst+head+8,0);
    unsigned sum=0;
    for (unsigned i=0;i<total;i+=4) sum+=font_be32(dst+i);
    font_put32(dst+head+8,0xb1b0afba-sum);
    return total;
}
static void resource_font(const char *url,long response) {
    struct http_response r;
    long id=begin();
    struct chain *body=lookup(id);
    if (!resource_fetch(url,HTTP_CORS,body->data,RESOURCE_FONT_MAX,&r)) {
        abort_builder(id);
        return resource_error(response,"Web font fetch failed");
    }
    unsigned size=r.size;
    if (size>=4 && font_be32(body->data)==0x774f4646) {
        long sfnt=begin();
        size=resource_woff(body->data,size,lookup(sfnt)->data);
        abort_builder(id);
        id=sfnt;
        body=lookup(id);
    }
    long handle=size ? call(509,(long)body->data,size,0) : -1;
    if (handle<=0) {
        abort_builder(id);
        return resource_error(response,"Web font does not load");
    }
    body->size=size;
    resource_body(response,commit(id));
    put_int(response,handle);
}
static void resource_system_font(struct chain *b,long response) {
    struct chain *out=lookup(response);
    long n=call(500,(long)b->data,b->size,(long)out->data);
    if (n<=0 || n>RESOURCE_REPLY_MAX) return resource_error(response,"System font unavailable");
    if (b->data[0]==20 && out->data[0]==10) {
        if (n<9) return resource_error(response,"Truncated font slice");
        long id=begin();
        append(lookup(id),out->data+9,n-9);
        uint32_t chain=commit(id);
        copy(out->data+1,(byte *)&chain,4);
        n=9;
    }
    out->size=n;
}

static long resource_command(const byte *request,long size,const byte *input,long count,byte *out) {
    long args[5]={(long)request,size,(long)input,count,(long)out};
    return call(501,(long)args,0,0);
}
static void resource_media(const byte *request,long size,const byte *input,long count,long response) {
    struct chain *out=lookup(response);
    long n=resource_command(request,size,input,count,out->data);
    if (n<=0 || n>RESOURCE_REPLY_MAX) return resource_error(response,"Media service unavailable");
    out->size=n;
}

// The request/response chains of a load can be recycled before any bytes
// arrive. Keep only the resource id, load parameters and unsent bytes.
#define RESOURCE_CHUNK (128u * 1024)
struct resource_stream {
    struct http_job *job;
    uint32_t id;
    byte loop, started;
    unsigned used, sent;
    long flush_at;
    byte input[RESOURCE_CHUNK];
};
static struct resource_stream resource_streams[HTTP_DOWNLOADS];

static int resources_pending(void) {
    for (unsigned i=0;i<COUNT(resource_streams);i++) if (resource_streams[i].job) return 1;
    return 0;
}
static void resource_cancel(uint32_t id) {
    for (unsigned i=0;i<COUNT(resource_streams);i++) {
        struct resource_stream *s=resource_streams+i;
        if (s->job && (!id || s->id==id)) {
            http_cancel(s->job);
            s->job=0;
        }
    }
}
static void resources_reset(void) {
    resource_clear_sheets();
    resource_cancel(0);
}

// At most one decoder grant per player per turn. Forward the first page
// immediately and coalesce later reads for up to 100 ms. Prefer whole
// pages for loans, but don't strand a slow stream behind a partial page.
static int resource_next(struct resource_stream *s,byte cmd[10],unsigned *count) {
    unsigned n;
    int status=http_next(s->job,s->input+s->used,sizeof s->input-s->used,&n);
    s->used+=n;
    if (status<=0) s->job=0;
    copy(cmd+1,(byte *)&s->id,4);
    if (status<0 || (!status && !s->started && !s->used)) {
        cmd[0]=211;
        *count=0;
        return 5;
    }
    if (status>0) {
        if (!s->used) return 0;
        long now=monotonic();
        if ((s->started || s->used<4096) && s->used<sizeof s->input && now<s->flush_at) return 0;
        s->flush_at=now+100;
        unsigned boundary=(s->sent+s->used)&~4095u;
        *count=boundary>s->sent ? boundary-s->sent : s->used;
    } else *count=s->used;
    if (!s->started && !status) {
        // A short complete file can be opened seekable from the outset.
        cmd[0]=11;
        cmd[5]=cmd[6]=cmd[7]=cmd[8]=0;
        cmd[9]=s->loop;
        return 10;
    }
    cmd[0]=s->started ? 210 : 209;
    cmd[5]=s->started ? !status : s->loop;
    s->started=1;
    return 6;
}
static void resource_sent(struct resource_stream *s,unsigned count) {
    s->sent+=count;
    s->used-=count;
    if (s->used) copy(s->input,s->input+count,s->used);
}
static void resources_pump(void) {
    static byte reply[RESOURCE_REPLY_MAX];
    for (unsigned i=0;i<COUNT(resource_streams);i++) {
        struct resource_stream *s=resource_streams+i;
        if (!s->job) continue;
        byte cmd[10];
        unsigned count;
        int size=resource_next(s,cmd,&count);
        if (!size) continue;
        if (resource_command(cmd,size,count ? s->input : 0,count,reply)!=1 || reply[0]!=9) {
            resource_cancel(s->id);
            if (cmd[0]!=211) {
                cmd[0]=211;
                resource_command(cmd,5,0,0,reply);
            }
        } else resource_sent(s,count);
    }
}
static void resource_movie(struct chain *b,const char *url,byte *input,long response) {
    byte cmd[10]={11};
    copy(cmd+1,b->data+1,4);
    cmd[9]=b->data[b->size-1];
    if (resource_prefix(url,"data:")) {
        struct http_response r;
        unsigned size=resource_data(url+5,input,RESOURCE_MEDIA_MAX,&r) ? r.size : 0;
        return resource_media(cmd,sizeof cmd,size ? input : 0,size,response);
    }
    for (unsigned i=0;i<COUNT(resource_streams);i++) {
        struct resource_stream *s=resource_streams+i;
        if (s->job) continue;
        s->job=http_download(url,page_url,HTTP_EMBED,RESOURCE_MEDIA_MAX);
        if (!s->job) break;
        s->id=u32(cmd+1);
        s->loop=cmd[9];
        s->sent=s->used=s->started=0;
        s->flush_at=monotonic()+100;
        // Enter NETWORK_LOADING before returning to the VM. The element may
        // play, pause or change its loop/volume before the first grant.
        cmd[0]=212;
        cmd[5]=s->loop;
        resource_media(cmd,6,0,0,response);
        if (lookup(response)->data[0]!=9) resource_cancel(s->id);
        return;
    }
    resource_media(cmd,sizeof cmd,0,0,response);
}
static void resource_load(struct chain *b,const char *url,long response) {
    static byte input[RESOURCE_MEDIA_MAX];
    if (b->data[0]==11) return resource_movie(b,url,input,response);
    struct http_response r;
    if (!resource_fetch(url,HTTP_EMBED,input,sizeof input,&r)) return resource_error(response,"Image fetch failed");
    struct chain *out=lookup(response);
    if (!resource_prefix(r.type,"image/svg+xml")) {
        resource_media(b->data,1,input,r.size,response);
        if (out->data[0]!=2) return;
        out->size=0;
    }
    // ResourceStore, not the bitmap decoder, classifies SVG and undecoded data.
    if (r.size>CAPACITY) return resource_error(response,"Undecoded image too large");
    long id=begin();
    append(lookup(id),input,r.size);
    resource_body(response,commit(id));
    wire_string(response,r.type);
}
static void resource_entropy(struct chain *b,long response) {
    if (b->size!=5 || !u32(b->data+1) || u32(b->data+1)>65536)
        return resource_error(response,"Invalid entropy request length");
    long count=u32(b->data+1), id=begin();
    struct chain *body=lookup(id);
    while (body->size<count) {
        long n=call(318,(long)(body->data+body->size),count-body->size,0);
        if (n==-4) continue; // EINTR
        if (n<=0) {
            abort_builder(id);
            return resource_error(response,"Entropy unavailable");
        }
        body->size+=n;
    }
    resource_body(response,commit(id));
}
static void resource_cookie(struct chain *b,long response) {
    char url[HTTP_URL_MAX];
    int n=b->size>=2 ? wire_text(b->data+2,b->size-2,url,sizeof url) : -1;
    if (n<0 || !http_same_origin(page_url,url)) return resource_error(response,"Invalid cookie URL");
    long pos=2+n;
    if (b->data[1]==0 && pos==b->size) {
        char cookies[65536];
        int size=http_cookie_get(url,cookies,sizeof cookies);
        if (size<0) return resource_error(response,"Cannot read cookies");
        put_byte(response,1);
        wire_utf8(response,(const byte *)cookies,size);
    } else if (b->data[1]==1) {
        char value[4097];
        if (wire_text(b->data+pos,b->size-pos,value,sizeof value)!=b->size-pos || http_cookie_set(url,value)<0)
            return resource_error(response,"Invalid cookie");
        put_byte(response,9);
    } else resource_error(response,"Invalid cookie request");
}
static void resource_query(struct chain *b,long response) {
    if (!b->size) return resource_error(response,"Empty resource request");
    int tag=b->data[0];
    if ((tag==11 || tag==14 || tag==26) && b->size>=5 && u32(b->data+1))
        resource_cancel(u32(b->data+1));
    switch (tag) {
    case 2: case 7: case 9: case 11: case 15: {
        static char url[CAPACITY+1]; // data URLs can be larger than network URLs
        int start=tag==11 ? 5 : 1;
        long size=b->size-start-(tag==11);
        if (size<4 || wire_text(b->data+start,size,url,sizeof url)!=size)
            return resource_error(response,"Invalid resource URL");
        if (tag==7 || tag==11) return resource_load(b,url,response);
        if (tag==9) return resource_font(url,response);
        if (b->size>CAPACITY-4) return resource_error(response,"Resource URL too large");
        return resource_text(tag,url,response);
    }
    case 10: case 12: case 13: case 14: case 16: case 24: case 25: case 26: case 207: case 208:
        resource_media(b->data,b->size,0,0,response);
        if (tag==24 && length(response)>=5 && get_byte(response,0)==24 && u32(lookup(response)->data+1)==3)
            resource_cancel(u32(b->data+1));
        return;
    case 19: case 20: case 21: return resource_system_font(b,response);
    case 22: return resource_prefetch(b,response);
    case 204: return resource_entropy(b,response);
    case 205: return resource_cookie(b,response);
    default: return resource_error(response,"Unknown resource query");
    }
}
