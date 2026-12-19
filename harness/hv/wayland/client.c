#define _GNU_SOURCE
#include <wayland-client.h>
#include <sys/mman.h>
#include <sys/types.h>
#include <stdint.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include <unistd.h>

static struct wl_compositor *compositor;
static struct wl_shm *shm;
static struct wl_seat *seat;
static struct wl_keyboard *keyboard;
static struct wl_surface *surfaces[2];
static int enters[2], leaves[2];
static void keymap(void *d,struct wl_keyboard *k,uint32_t f,int32_t fd,uint32_t n){(void)d;(void)k;(void)f;(void)n;close(fd);}
static void enter(void *d,struct wl_keyboard *k,uint32_t serial,struct wl_surface *s,struct wl_array *keys){(void)d;(void)k;(void)serial;(void)keys;for(int i=0;i<2;i++)if(s==surfaces[i])enters[i]++;}
static void leave(void *d,struct wl_keyboard *k,uint32_t serial,struct wl_surface *s){(void)d;(void)k;(void)serial;for(int i=0;i<2;i++)if(s==surfaces[i])leaves[i]++;}
static void key(void *d,struct wl_keyboard *k,uint32_t a,uint32_t b,uint32_t c,uint32_t e){(void)d;(void)k;(void)a;(void)b;(void)c;(void)e;}
static void modifiers(void *d,struct wl_keyboard *k,uint32_t a,uint32_t b,uint32_t c,uint32_t e,uint32_t f){(void)d;(void)k;(void)a;(void)b;(void)c;(void)e;(void)f;}
static const struct wl_keyboard_listener keyboard_listener={.keymap=keymap,.enter=enter,.leave=leave,.key=key,.modifiers=modifiers};
static void capabilities(void *d,struct wl_seat *s,uint32_t caps){(void)d;if((caps&WL_SEAT_CAPABILITY_KEYBOARD)&&!keyboard){keyboard=wl_seat_get_keyboard(s);wl_keyboard_add_listener(keyboard,&keyboard_listener,NULL);}}
static void name(void *d,struct wl_seat *s,const char *n){(void)d;(void)s;(void)n;}
static const struct wl_seat_listener seat_listener={.capabilities=capabilities,.name=name};
static void global(void *d,struct wl_registry *r,uint32_t n,const char *iface,uint32_t version){(void)d;(void)version;if(!strcmp(iface,"wl_compositor"))compositor=wl_registry_bind(r,n,&wl_compositor_interface,1);else if(!strcmp(iface,"wl_shm"))shm=wl_registry_bind(r,n,&wl_shm_interface,1);else if(!strcmp(iface,"wl_seat")){seat=wl_registry_bind(r,n,&wl_seat_interface,1);wl_seat_add_listener(seat,&seat_listener,NULL);}}
static void remove_global(void *d,struct wl_registry *r,uint32_t n){(void)d;(void)r;(void)n;}
static const struct wl_registry_listener registry_listener={.global=global,.global_remove=remove_global};
struct image { struct wl_buffer *buffer; uint32_t *pixels; size_t size; };
static struct image image(int w,int h,uint32_t color){
    struct image out={0};out.size=(size_t)w*h*4;int fd=memfd_create("wayland-proof",MFD_CLOEXEC);if(fd<0||ftruncate(fd,(off_t)out.size)<0)exit(3);
    out.pixels=mmap(NULL,out.size,PROT_READ|PROT_WRITE,MAP_SHARED,fd,0);if(out.pixels==MAP_FAILED)exit(3);
    for(int i=0;i<w*h;i++)out.pixels[i]=color;
    struct wl_shm_pool *pool=wl_shm_create_pool(shm,fd,(int)out.size);out.buffer=wl_shm_pool_create_buffer(pool,0,w,h,w*4,WL_SHM_FORMAT_XRGB8888);wl_shm_pool_destroy(pool);close(fd);return out;
}
static void put(struct wl_surface *s,struct image *i,int w,int h){wl_surface_attach(s,i->buffer,0,0);wl_surface_damage(s,0,0,w,h);wl_surface_commit(s);}
int main(int argc,char **argv){
    if(argc!=2)return 2;
    char *end;long fd=strtol(argv[1],&end,10);if(*end||fd<0)return 2;
    struct wl_display *display=wl_display_connect_to_fd((int)fd);if(!display)return 3;
    struct wl_registry *registry=wl_display_get_registry(display);wl_registry_add_listener(registry,&registry_listener,NULL);
    if(wl_display_roundtrip(display)<0||wl_display_roundtrip(display)<0||!compositor||!shm||!keyboard)return 4;
    surfaces[0]=wl_compositor_create_surface(compositor);surfaces[1]=wl_compositor_create_surface(compositor);
    struct image a=image(3,2,0xff112233), b=image(2,2,0xff445566), resize=image(4,3,0xff778899);
    put(surfaces[0],&a,3,2);put(surfaces[1],&b,2,2);if(wl_display_roundtrip(display)<0)return 5;puts("ready");fflush(stdout);
    char line[32];while(fgets(line,sizeof line,stdin)){
        if(!strcmp(line,"resize\n")){put(surfaces[0],&resize,4,3);}
        else if(!strcmp(line,"damage\n")){b.pixels[1]=0xffabcdef;wl_surface_damage(surfaces[1],1,0,1,1);wl_surface_commit(surfaces[1]);}
        else if(!strcmp(line,"destroy0\n")){wl_surface_destroy(surfaces[0]);surfaces[0]=NULL;}
        else if(!strcmp(line,"destroy1\n")){wl_surface_destroy(surfaces[1]);surfaces[1]=NULL;}
        else if(!strcmp(line,"sync\n")){}
        else return 6;
        if(wl_display_roundtrip(display)<0)return 7;
        printf("ok %d %d %d %d\n",enters[0],leaves[0],enters[1],leaves[1]);fflush(stdout);
    }
    wl_buffer_destroy(a.buffer);wl_buffer_destroy(b.buffer);wl_buffer_destroy(resize.buffer);munmap(a.pixels,a.size);munmap(b.pixels,b.size);munmap(resize.pixels,resize.size);wl_display_disconnect(display);return 0;
}
