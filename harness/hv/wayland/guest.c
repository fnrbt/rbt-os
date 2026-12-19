#define _GNU_SOURCE
#include <sys/socket.h>
#include <sys/wait.h>
#include <poll.h>
#include <termios.h>
#include <signal.h>
#include <fcntl.h>
#include <endian.h>
#include <errno.h>
#include <stdint.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include <unistd.h>

/* All communication to the host is carried by the explicitly opened hvc0.
 * Wayland fd passing stays within the guest on a private socket pair.
 * Guest-to-host records use the endpoint's 11 little-endian word header.
 * Types 1..4 pass through; type 5 carries a bounded proof-client response,
 * and type 6 acknowledges that both children have exited successfully.
 * Host-to-guest words 0..32 select focus; 100..104 request resize, damage,
 * destroy surface 1, destroy surface 2 and sync; 105 requests teardown. */
static int write_all(int fd,const void *p,size_t n) {
    const char *b=p; while(n){ssize_t k=write(fd,b,n);if(k<0&&errno==EINTR)continue;if(k<=0)return -1;b+=k;n-=(size_t)k;}return 0;
}
static int read_all(int fd,void *p,size_t n) {
    char *b=p;while(n){ssize_t k=read(fd,b,n);if(k<0&&errno==EINTR)continue;if(k<=0)return -1;b+=k;n-=(size_t)k;}return 0;
}
static int result(int fd,uint32_t type,const void *data,uint32_t n) {
    uint32_t h[11]={0};h[0]=htole32(type);h[10]=htole32(n);
    return write_all(fd,h,sizeof h) || (n && write_all(fd,data,n));
}
static int forward_record(int src,int dst) {
    uint32_t h[11];if(read_all(src,h,sizeof h))return -1;
    uint32_t n=le32toh(h[10]);if(n>4u*1024u*1024u)return -1;
    if(write_all(dst,h,sizeof h))return -1;
    char buf[4096];while(n){size_t take=n<sizeof buf?n:sizeof buf;if(read_all(src,buf,take)||write_all(dst,buf,take))return -1;n-=(uint32_t)take;}
    return 0;
}
static pid_t spawn_server(int wl,int wire) {
    pid_t p=fork();if(p==0){char a[16],b[16];snprintf(a,sizeof a,"%d",wl);snprintf(b,sizeof b,"%d",wire);execl("/wayland-forward","wayland-forward",a,b,(char *)NULL);_exit(127);}return p;
}
static pid_t spawn_client(int wl,int input,int output) {
    pid_t p=fork();if(p==0){char a[16];if(dup2(input,0)<0||dup2(output,1)<0)_exit(127);snprintf(a,sizeof a,"%d",wl);execl("/wayland-client-proof","wayland-client-proof",a,(char *)NULL);_exit(127);}return p;
}
static int wait_ok(pid_t p) { int status;while(waitpid(p,&status,0)<0){if(errno!=EINTR)return 0;}return WIFEXITED(status)&&WEXITSTATUS(status)==0; }
int main(void) {
    signal(SIGPIPE,SIG_IGN);int serial=open("/dev/hvc0",O_RDWR|O_NOCTTY|O_CLOEXEC);if(serial<0){perror("hvc0");return 1;}
    struct termios t;if(tcgetattr(serial,&t)<0){perror("tcgetattr");return 1;}cfmakeraw(&t);if(tcsetattr(serial,TCSANOW,&t)<0){perror("tcsetattr");return 1;}
    int wl[2],wire[2],in[2],out[2];
    if(socketpair(AF_UNIX,SOCK_STREAM|SOCK_CLOEXEC,0,wl)||socketpair(AF_UNIX,SOCK_STREAM|SOCK_CLOEXEC,0,wire)||pipe2(in,O_CLOEXEC)||pipe2(out,O_CLOEXEC))return 1;
    /* Only the two explicitly delegated descriptors survive each exec. */
    if(fcntl(wl[0],F_SETFD,0)||fcntl(wire[0],F_SETFD,0))return 1;
    pid_t server=spawn_server(wl[0],wire[0]);if(server<0)return 1;
    if(fcntl(wl[0],F_SETFD,FD_CLOEXEC)||fcntl(wire[0],F_SETFD,FD_CLOEXEC)||fcntl(wl[1],F_SETFD,0))return 1;
    pid_t client=spawn_client(wl[1],in[0],out[1]);if(client<0)return 1;
    close(wl[0]);close(wl[1]);close(wire[0]);close(in[0]);close(out[1]);
    struct pollfd fds[]={{serial,POLLIN,0},{wire[1],POLLIN,0},{out[0],POLLIN,0}};
    char text[128];size_t used=0;unsigned char cmd[4];unsigned have=0;int ok=1,done=0;
    while(ok&&!done) {
        int n=poll(fds,3,-1);if(n<0&&errno==EINTR)continue;if(n<0){ok=0;break;}
        if(fds[1].revents&POLLIN)if(forward_record(wire[1],serial))ok=0;
        if(fds[2].revents&POLLIN) {
            char ch;ssize_t k=read(out[0],&ch,1);if(k!=1){ok=0;break;}
            if(ch=='\n'){if(result(serial,5,text,(uint32_t)used))ok=0;used=0;}
            else if(used<sizeof text)text[used++]=ch;else ok=0;
        }
        if(fds[0].revents&POLLIN) {
            ssize_t k=read(serial,cmd+have,4-have);if(k<=0){ok=0;break;}have+=(unsigned)k;
            if(have==4){uint32_t v;memcpy(&v,cmd,4);v=le32toh(v);have=0;
                if(v<=32){if(write_all(wire[1],cmd,4))ok=0;}
                else {const char *s=v==100?"resize\n":v==101?"damage\n":v==102?"destroy0\n":v==103?"destroy1\n":v==104?"sync\n":NULL;
                    if(v==105)done=1;else if(!s||write_all(in[1],s,strlen(s)))ok=0;}
            }
        }
        for(int i=0;i<3;i++)if(fds[i].revents&(POLLERR|POLLNVAL))ok=0;
        if((fds[0].revents|fds[1].revents|fds[2].revents)&POLLHUP)ok=0;
    }
    close(in[1]);if(!ok){kill(client,SIGKILL);kill(server,SIGKILL);}
    int client_ok=wait_ok(client);close(wire[1]);int server_ok=wait_ok(server);close(out[0]);
    if(ok&&done&&client_ok&&server_ok)ok=!result(serial,6,NULL,0);else ok=0;
    close(serial);return ok?0:1;
}
