#define _GNU_SOURCE
#include <wayland-server.h>
#include <wayland-server-protocol.h>
#include <sys/socket.h>
#include <sys/stat.h>
#include <sys/time.h>
#include <endian.h>
#include <errno.h>
#include <fcntl.h>
#include <poll.h>
#include <time.h>
#include <stdint.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include <unistd.h>

/* This deliberately advertises only wl_compositor v1, wl_shm and a keyboard
 * seat. It is not a desktop compositor or an xdg-shell implementation. */
#define MAX_PIXELS (4u * 1024u * 1024u)
enum { CREATE = 1, FRAME = 2, DESTROY = 3, FOCUS = 4 };
struct server;
struct surface {
    struct wl_resource *resource, *pending, *current;
    struct wl_listener pending_destroy, current_destroy;
    struct server *server;
    struct wl_list link, callbacks;
    uint32_t id;
    unsigned callback_count;
    int attached, damaged;
    int32_t x1, y1, x2, y2;
};
struct callback { struct wl_resource *resource; struct wl_list link; struct surface *surface; };
struct server {
    struct wl_display *display;
    struct wl_resource *keyboard;
    struct surface *focus;
    struct wl_list surfaces;
    uint32_t next_id, surface_count;
    int transport;
    unsigned char input[4];
    unsigned input_len;
    int64_t deadline;
};
static int64_t monotonic_ms(void) {
    struct timespec t;
    if (clock_gettime(CLOCK_MONOTONIC,&t)<0) return -1;
    return (int64_t)t.tv_sec*1000+t.tv_nsec/1000000;
}
static int send_all(struct server *s, const void *buf, size_t n) {
    const char *p = buf;
    while (n) {
        int64_t now=monotonic_ms();
        if (now<0 || now>=s->deadline) return -1;
        ssize_t k=send(s->transport,p,n,MSG_NOSIGNAL|MSG_DONTWAIT);
        if (k<0 && errno==EINTR) continue;
        if (k<0 && (errno==EAGAIN || errno==EWOULDBLOCK)) {
            struct pollfd fd={.fd=s->transport,.events=POLLOUT};
            int rc=poll(&fd,1,(int)(s->deadline-now));
            if (rc<0 && errno==EINTR) continue;
            if (rc<=0 || (fd.revents&(POLLERR|POLLHUP|POLLNVAL))) return -1;
            continue;
        }
        if (k<=0) return -1;
        p+=k; n-=(size_t)k;
    }
    return 0;
}
/* Header: type, id, width, height, stride, format, damage x/y/w/h,
 * payload bytes. All 32-bit little endian; FRAME carries tightly packed rows. */
static int record(struct server *s, uint32_t type, uint32_t id, uint32_t w, uint32_t h, uint32_t stride, uint32_t format, uint32_t x, uint32_t y, uint32_t dw, uint32_t dh, uint32_t len) {
    uint32_t a[] = {type,id,w,h,stride,format,x,y,dw,dh,len};
    for (size_t i=0;i<sizeof a/sizeof a[0];i++) a[i]=htole32(a[i]);
    int64_t now=monotonic_ms();
    if (now<0) { wl_display_terminate(s->display); return -1; }
    s->deadline=now+2000;
    if (send_all(s,a,sizeof a)<0) { wl_display_terminate(s->display); return -1; }
    return 0;
}
static void pending_gone(struct wl_listener *l, void *data) {
    (void)data; struct surface *s=wl_container_of(l,s,pending_destroy);
    wl_list_remove(&s->pending_destroy.link); wl_list_init(&s->pending_destroy.link); s->pending=NULL;
}
static void forget_pending(struct surface *s) { if (s->pending) { wl_list_remove(&s->pending_destroy.link); wl_list_init(&s->pending_destroy.link); s->pending=NULL; } }
static void current_gone(struct wl_listener *l, void *data) { (void)data; struct surface *s=wl_container_of(l,s,current_destroy); wl_list_remove(&l->link); wl_list_init(&l->link); s->current=NULL; }
static void forget_current(struct surface *s) { if (s->current) { wl_list_remove(&s->current_destroy.link); wl_list_init(&s->current_destroy.link); s->current=NULL; } }
static void callback_destroy(struct wl_resource *r) { struct callback *cb=wl_resource_get_user_data(r); wl_list_remove(&cb->link); cb->surface->callback_count--; free(cb); }
static void focus_set(struct server *s, struct surface *next) {
    if (next==s->focus) return;
    uint32_t serial=wl_display_next_serial(s->display);
    if (s->focus && s->keyboard) wl_keyboard_send_leave(s->keyboard,serial,s->focus->resource);
    s->focus=next;
    if (next && s->keyboard) { struct wl_array keys; wl_array_init(&keys); wl_keyboard_send_enter(s->keyboard,serial,next->resource,&keys); wl_array_release(&keys); }
    record(s,FOCUS,next ? next->id : 0,0,0,0,0,0,0,0,0,0);
}
static void surface_gone(struct wl_resource *r) {
    struct surface *s=wl_resource_get_user_data(r); struct callback *cb,*tmp;
    if (s->server->focus==s) { s->server->focus=NULL; record(s->server,FOCUS,0,0,0,0,0,0,0,0,0,0); }
    forget_pending(s); forget_current(s);
    wl_list_for_each_safe(cb,tmp,&s->callbacks,link) wl_resource_destroy(cb->resource);
    record(s->server,DESTROY,s->id,0,0,0,0,0,0,0,0,0); s->server->surface_count--; wl_list_remove(&s->link); free(s);
}
static void destroy_req(struct wl_client *c, struct wl_resource *r) { (void)c; wl_resource_destroy(r); }
static void attach(struct wl_client *c, struct wl_resource *r, struct wl_resource *buffer, int32_t x, int32_t y) {
    (void)c; struct surface *s=wl_resource_get_user_data(r);
    if (x || y) { wl_resource_post_error(r,WL_DISPLAY_ERROR_INVALID_OBJECT,"nonzero attach offset unsupported"); return; }
    forget_pending(s); s->pending=buffer; s->attached=1;
    if (buffer) wl_resource_add_destroy_listener(buffer,&s->pending_destroy);
}
static void damage(struct wl_client *c, struct wl_resource *r, int32_t x, int32_t y, int32_t w, int32_t h) {
    (void)c; struct surface *s=wl_resource_get_user_data(r); if (w<=0 || h<=0) return;
    int64_t x2=(int64_t)x+w, y2=(int64_t)y+h;
    if (x2>INT32_MAX) x2=INT32_MAX;
    if (y2>INT32_MAX) y2=INT32_MAX;
    if (!s->damaged) { s->x1=x; s->y1=y; s->x2=(int32_t)x2; s->y2=(int32_t)y2; s->damaged=1; }
    else { if(x<s->x1)s->x1=x; if(y<s->y1)s->y1=y; if(x2>s->x2)s->x2=(int32_t)x2; if(y2>s->y2)s->y2=(int32_t)y2; }
}
static void frame(struct wl_client *c, struct wl_resource *r, uint32_t id) {
    struct surface *s=wl_resource_get_user_data(r);
    if (s->callback_count == 16) { wl_resource_post_error(r,WL_DISPLAY_ERROR_INVALID_OBJECT,"too many frame callbacks"); return; }
    struct callback *cb=calloc(1,sizeof *cb);
    if (!cb) { wl_client_post_no_memory(c); return; }
    cb->resource=wl_resource_create(c,&wl_callback_interface,1,id);
    if (!cb->resource) { free(cb); wl_client_post_no_memory(c); return; }
    cb->surface=s; s->callback_count++; wl_list_insert(&s->callbacks,&cb->link); wl_resource_set_implementation(cb->resource,NULL,cb,callback_destroy);
}
static void region_ignored(struct wl_client *c, struct wl_resource *r, struct wl_resource *region) { (void)c;(void)r;(void)region; }
static void commit(struct wl_client *c, struct wl_resource *r) {
    struct surface *s=wl_resource_get_user_data(r); struct callback *cb,*tmp;
    if (s->attached) {
        forget_current(s); s->current=s->pending;
        if (s->current) wl_resource_add_destroy_listener(s->current,&s->current_destroy);
        forget_pending(s);
    }
    if (s->current && (s->attached || s->damaged)) {
        struct wl_shm_buffer *b=wl_shm_buffer_get(s->current);
        if (!b) { wl_resource_post_error(r,WL_DISPLAY_ERROR_INVALID_OBJECT,"only wl_shm buffers supported"); return; }
        int32_t w=wl_shm_buffer_get_width(b), h=wl_shm_buffer_get_height(b), stride=wl_shm_buffer_get_stride(b); uint32_t fmt=wl_shm_buffer_get_format(b);
        if (w<=0 || h<=0 || w>4096 || h>4096 || (uint64_t)w*4*(uint64_t)h>MAX_PIXELS || stride<(int64_t)w*4 || (fmt!=WL_SHM_FORMAT_ARGB8888 && fmt!=WL_SHM_FORMAT_XRGB8888)) { wl_resource_post_error(r,WL_DISPLAY_ERROR_INVALID_OBJECT,"unsupported buffer"); return; }
        int32_t x1=s->damaged ? s->x1 : 0, y1=s->damaged ? s->y1 : 0, x2=s->damaged ? s->x2 : w, y2=s->damaged ? s->y2 : h;
        if(x1<0)x1=0;
        if(y1<0)y1=0;
        if(x1>w)x1=w;
        if(y1>h)y1=h;
        if(x2<0)x2=0;
        if(y2<0)y2=0;
        if(x2>w)x2=w;
        if(y2>h)y2=h;
        if(x2<x1)x2=x1;
        if(y2<y1)y2=y1;
        uint32_t row=(uint32_t)w*4;
        wl_shm_buffer_begin_access(b);
        if (record(s->server,FRAME,s->id,w,h,row,fmt,x1,y1,x2-x1,y2-y1,row*(uint32_t)h)==0) {
            const char *p=wl_shm_buffer_get_data(b);
            for(int32_t y=0;y<h;y++) if(send_all(s->server,p+(size_t)y*stride,row)<0) { wl_display_terminate(s->server->display); break; }
        }
        wl_shm_buffer_end_access(b); wl_buffer_send_release(s->current);
    } else if (s->attached) { record(s->server,FRAME,s->id,0,0,0,0,0,0,0,0,0); }
    s->attached=0; s->damaged=0;
    int64_t now=monotonic_ms();
    wl_list_for_each_safe(cb,tmp,&s->callbacks,link) { wl_callback_send_done(cb->resource,now<0 ? 0 : (uint32_t)now); wl_resource_destroy(cb->resource); }
    (void)c;
}
static const struct wl_surface_interface surface_impl={ .destroy=destroy_req,.attach=attach,.damage=damage,.frame=frame,.set_opaque_region=region_ignored,.set_input_region=region_ignored,.commit=commit };
static void create_surface(struct wl_client *c, struct wl_resource *r, uint32_t id) {
    struct server *srv=wl_resource_get_user_data(r);
    if (srv->surface_count==32 || srv->next_id==UINT32_MAX) { wl_resource_post_error(r,WL_DISPLAY_ERROR_INVALID_OBJECT,"surface limit reached"); return; }
    struct surface *s=calloc(1,sizeof *s);
    if (!s) { wl_client_post_no_memory(c); return; }
    s->resource=wl_resource_create(c,&wl_surface_interface,1,id); if(!s->resource){free(s);wl_client_post_no_memory(c);return;}
    s->server=srv; s->id=++srv->next_id; srv->surface_count++; s->pending_destroy.notify=pending_gone; s->current_destroy.notify=current_gone; wl_list_init(&s->pending_destroy.link); wl_list_init(&s->current_destroy.link); wl_list_init(&s->callbacks); wl_list_insert(&srv->surfaces,&s->link);
    wl_resource_set_implementation(s->resource,&surface_impl,s,surface_gone); record(srv,CREATE,s->id,0,0,0,0,0,0,0,0,0);
}
static void region_op(struct wl_client *c, struct wl_resource *r, int32_t x,int32_t y,int32_t w,int32_t h) { (void)c;(void)r;(void)x;(void)y;(void)w;(void)h; }
static const struct wl_region_interface region_impl={.destroy=destroy_req,.add=region_op,.subtract=region_op};
static void create_region(struct wl_client *c, struct wl_resource *r, uint32_t id) { (void)r; struct wl_resource *region=wl_resource_create(c,&wl_region_interface,1,id); if(!region){wl_client_post_no_memory(c);return;} wl_resource_set_implementation(region,&region_impl,NULL,NULL); }
static const struct wl_compositor_interface compositor_impl={.create_surface=create_surface,.create_region=create_region};
static void bind_compositor(struct wl_client *c,void *data,uint32_t version,uint32_t id) { (void)version; struct wl_resource *r=wl_resource_create(c,&wl_compositor_interface,1,id); if(!r){wl_client_post_no_memory(c);return;} wl_resource_set_implementation(r,&compositor_impl,data,NULL); }
static void keyboard_gone(struct wl_resource *r) { struct server *s=wl_resource_get_user_data(r); if(s->keyboard==r)s->keyboard=NULL; }
static const struct wl_keyboard_interface keyboard_impl={.release=destroy_req};
static void get_keyboard(struct wl_client *c,struct wl_resource *r,uint32_t id) {
    struct server *s=wl_resource_get_user_data(r); if(s->keyboard) { wl_resource_post_error(r,WL_DISPLAY_ERROR_INVALID_OBJECT,"one keyboard per client");return; }
    s->keyboard=wl_resource_create(c,&wl_keyboard_interface,1,id); if(!s->keyboard){wl_client_post_no_memory(c);return;} wl_resource_set_implementation(s->keyboard,&keyboard_impl,s,keyboard_gone);
    int fd=open("/dev/null",O_RDONLY|O_CLOEXEC); if(fd<0){wl_resource_post_no_memory(r);return;} wl_keyboard_send_keymap(s->keyboard,WL_KEYBOARD_KEYMAP_FORMAT_NO_KEYMAP,fd,0); close(fd);
    if (s->focus) { struct wl_array keys; wl_array_init(&keys); wl_keyboard_send_enter(s->keyboard,wl_display_next_serial(s->display),s->focus->resource,&keys); wl_array_release(&keys); }
}
static void no_pointer(struct wl_client *c,struct wl_resource *r,uint32_t id) { (void)c;(void)id;wl_resource_post_error(r,WL_DISPLAY_ERROR_INVALID_OBJECT,"unsupported seat capability"); }
static const struct wl_seat_interface seat_impl={.get_pointer=no_pointer,.get_keyboard=get_keyboard,.get_touch=no_pointer,.release=destroy_req};
static void bind_seat(struct wl_client *c,void *data,uint32_t version,uint32_t id) { (void)version;struct wl_resource *r=wl_resource_create(c,&wl_seat_interface,1,id);if(!r){wl_client_post_no_memory(c);return;}wl_resource_set_implementation(r,&seat_impl,data,NULL);wl_seat_send_capabilities(r,WL_SEAT_CAPABILITY_KEYBOARD); }
static int command(int fd,uint32_t mask,void *data) {
    struct server *s=data; if(mask&(WL_EVENT_HANGUP|WL_EVENT_ERROR)){wl_display_terminate(s->display);return 0;}
    ssize_t n=recv(fd,s->input+s->input_len,4-s->input_len,0); if(n<=0){if(n<0 && (errno==EINTR || errno==EAGAIN))return 0;wl_display_terminate(s->display);return 0;}
    s->input_len+=(unsigned)n; if(s->input_len==4){uint32_t id;memcpy(&id,s->input,4);id=le32toh(id);s->input_len=0;struct surface *v,*target=NULL;wl_list_for_each(v,&s->surfaces,link) if(v->id==id){target=v;break;} if(!id || target)focus_set(s,target);}
    return 0;
}
int main(int argc,char **argv) {
    if(argc!=3){fprintf(stderr,"usage: %s WAYLAND_CLIENT_FD TRANSPORT_FD\n",argv[0]);return 2;}
    char *end; long a=strtol(argv[1],&end,10);if(*end || a<0 || a>INT32_MAX)return 2;long b=strtol(argv[2],&end,10);if(*end || b<0 || b>INT32_MAX || a==b)return 2;
    struct server s={.transport=(int)b};wl_list_init(&s.surfaces);s.display=wl_display_create();if(!s.display)return 1;
    if(wl_display_init_shm(s.display)<0 || !wl_global_create(s.display,&wl_compositor_interface,1,&s,bind_compositor) || !wl_global_create(s.display,&wl_seat_interface,1,&s,bind_seat) || !wl_event_loop_add_fd(wl_display_get_event_loop(s.display),s.transport,WL_EVENT_READABLE,command,&s) || !wl_client_create(s.display,(int)a)){fprintf(stderr,"wayland setup failed\n");wl_display_destroy(s.display);return 1;}
    wl_display_run(s.display); wl_display_destroy_clients(s.display); wl_display_destroy(s.display);close(s.transport);return 0;
}
