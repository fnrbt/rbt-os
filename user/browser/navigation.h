// One document per address space. Navigation returns to the shell; a new
// document never receives a previous world's JS heap or native code pages.
static double scroll_y, max_scroll;
static int pointer_x, pointer_y;
static int refresh_ms;
static void live_open(void) {
    long n=call(502,(long)page_url,sizeof page_url-1,0);
    if (n<=0 || n>=(long)sizeof page_url) fail("navigation URL",n);
    page_url[n]=0;
    struct http_response response;
    long body=begin();
    int rc=http_get(page_url,0,HTTP_NAVIGATE,lookup(body)->data,(CAPACITY-16384)/2,&response);
    if (rc<0) fail("HTTP navigation",rc);
    copy((byte *)page_url,(byte *)response.url,text_length(response.url)+1);
    long open=begin();
    put_byte(open,1);
    wire_string(open,page_url);
    wire_utf8(open,lookup(body)->data,response.size);
    // Pin the original response in this document until its address space
    // retires. Ctrl+S borrows the bytes without refetching a mutable URL.
    lookup(body)->size=response.size;
    if (response.size) {
        commit(body);
        call(512,(long)lookup(body)->data,response.size,0);
    } else abort_builder(body);
    put_double(open,800); put_double(open,500); put_double(open,1);
    release(document(lookup(open)->data,length(open)));
    abort_builder(open);
    for (unsigned i=0;i<COUNT(installers);i++) enter(installers[i]);
    turn(document((byte[]){5,0},2));
    call(504,(long)page_url,text_length(page_url),0);
}
static double number_at(const byte *p) {
    double d;
    copy((byte *)&d,p,8);
    return d;
}
static void live_frame(void) {
    long cmd=begin();
    put_byte(cmd,2);
    put_double(cmd,800); put_double(cmd,500); put_double(cmd,1);
    put_double(cmd,0); put_double(cmd,scroll_y);
    long reply=document(lookup(cmd)->data,length(cmd));
    abort_builder(cmd);
    struct chain *b=lookup(reply);
    if (b->size<40 || u32(b->data+17)>(b->size-40)/2) fail("frame header",b->size);
    double height=number_at(b->data+9);
    max_scroll=height>500 && height<1e8 ? height-500 : 0;
    char title[1024];
    if (wire_text(b->data+17,b->size-17,title,sizeof title)>=0) call(505,(long)title,text_length(title),0);
    long color=21+2L*u32(b->data+17), cursor=color+12;
    cursor+=b->data[cursor]?9:1;
    if (cursor+6>b->size) fail("frame flags",cursor);
    int ready=b->data[cursor++];
    int ms=(int)u32(b->data+cursor);
    cursor+=4;
    refresh_ms=(!ready || ms>0)?16:-1;
    int unchanged=b->data[cursor++];
    long frame[4]={(long)(b->data+cursor),unchanged?0:b->size-cursor,u32(b->data+color),(long)scroll_y};
    if (call(503,(long)frame,0,0)<0) fail("paint",frame[1]);
    release(reply);
}
static void live_input(const int *event) {
    int scalar=event[0], tag=scalar>>24;
    long cmd=begin();
    put_byte(cmd,4);
    double delta=0;
    if (tag==1 && event[2]) {
        put_byte(cmd,scalar&0x30000 ? 5 : 11);
        wire_string(cmd,(const char *)(event+2));
        put_byte(cmd,!!(event[1]&0x22)); put_byte(cmd,!!(event[1]&0x11));
    } else if (tag==5 && !(scalar&1)) put_byte(cmd,4);
    else if (tag==2 || (tag==3 && (scalar&65535)==0x110) || tag==4) {
        if (tag==2) { pointer_x=scalar&4095; pointer_y=(scalar>>12)&4095; }
        put_byte(cmd,tag==2?0:tag==4?8:scalar&0x10000?1:2);
        put_double(cmd,pointer_x); put_double(cmd,pointer_y);
        if (tag==4) {
            // REL_WHEEL is positive up; DOM deltaY is positive down.
            delta=-40*((scalar&2047)-(scalar&2048));
            put_double(cmd,40*(((scalar>>12)&2047)-((scalar>>12)&2048)));
            put_double(cmd,delta);
        }
    } else { abort_builder(cmd); return; }
    long reply=document(lookup(cmd)->data,length(cmd));
    abort_builder(cmd);
    struct chain *b=lookup(reply);
    if (b->size<11) fail("input response",b->size);
    if (!b->data[1]) scroll_y+=delta;
    long pos=8+2L*u32(b->data+4);
    if (pos>=b->size) fail("input link",pos);
    if (b->data[pos++]) {
        char url[4096];
        int n=wire_text(b->data+pos,b->size-pos,url,sizeof url);
        if (n<0) fail("link URL",pos);
        call(506,(long)url,text_length(url),0);
        pos+=n;
    }
    if (pos<b->size && b->data[pos] && pos+9<=b->size) scroll_y=number_at(b->data+pos+1);
    if (!(scroll_y>=0)) scroll_y=0;
    if (scroll_y>max_scroll) scroll_y=max_scroll;
    release(reply);
}
static void browse(void) {
    live_open();
    for (;;) {
        live_frame();
        int event[10]={0};
        long delay=refresh_ms;
        if (resources_pending() && (delay<0 || delay>16)) delay=16;
        if (timer_count>0) {
            long due=next_timer;
            if (next_task>=0 && (due<0 || next_task<due)) due=next_task;
            if (due>=0) {
                long wait=due-now();
                if (delay<0 || wait<delay) delay=wait<0?0:wait;
            }
        }
        long result=call(510,(long)event,sizeof event,delay);
        if (result<0) break;
        if (result) live_input(event);
        resources_pump();
        turn(document((byte[]){6},1));
    }
    release(document((byte[]){3},1));
    resources_reset();
}
