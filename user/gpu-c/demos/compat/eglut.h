/* Minimal freestanding eglut shim backed by rbt-os libEGL.so.1 + libGLESv2.so.2 */
#ifndef RBT_COMPAT_EGLUT_H
#define RBT_COMPAT_EGLUT_H

#define EGLUT_OPENGL_ES2_BIT 0x0004
#define EGLUT_ELAPSED_TIME   0x0001
#define EGLUT_KEY_LEFT       100
#define EGLUT_KEY_RIGHT      101
#define EGLUT_KEY_UP         102
#define EGLUT_KEY_DOWN       103

void eglutInitWindowSize(int width, int height);
void eglutInitAPIMask(int mask);
void eglutInit(int argc, char **argv);
int  eglutCreateWindow(const char *title);
void eglutIdleFunc(void (*func)(void));
void eglutReshapeFunc(void (*func)(int width, int height));
void eglutDisplayFunc(void (*func)(void));
void eglutSpecialFunc(void (*func)(int special));
void eglutPostRedisplay(void);
int  eglutGet(int state);
void eglutMainLoop(void);

#endif
