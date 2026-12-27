#ifndef __RBT_GL2_H__
#define __RBT_GL2_H__

#include <stdint.h>
#include <stddef.h>

#ifdef __cplusplus
extern "C" {
#endif

typedef uint32_t GLenum;
typedef uint8_t  GLboolean;
typedef uint32_t GLbitfield;
typedef int8_t   GLbyte;
typedef int16_t  GLshort;
typedef int32_t  GLint;
typedef int32_t  GLsizei;
typedef uint8_t  GLubyte;
typedef uint16_t GLushort;
typedef uint32_t GLuint;
typedef float    GLfloat;
typedef float    GLclampf;
typedef char     GLchar;
typedef intptr_t GLintptr;
typedef ptrdiff_t GLsizeiptr;

#define GL_FALSE                          0
#define GL_TRUE                           1

#define GL_DEPTH_BUFFER_BIT               0x00000100
#define GL_STENCIL_BUFFER_BIT             0x00000400
#define GL_COLOR_BUFFER_BIT               0x00004000

#define GL_POINTS                         0x0000
#define GL_LINES                          0x0001
#define GL_LINE_LOOP                      0x0002
#define GL_LINE_STRIP                     0x0003
#define GL_TRIANGLES                      0x0004
#define GL_TRIANGLE_STRIP                 0x0005
#define GL_TRIANGLE_FAN                   0x0006

#define GL_NEVER                          0x0200
#define GL_LESS                           0x0201
#define GL_EQUAL                          0x0202
#define GL_LEQUAL                         0x0203
#define GL_GREATER                        0x0204
#define GL_NOTEQUAL                       0x0205
#define GL_GEQUAL                         0x0206
#define GL_ALWAYS                         0x0207

#define GL_FRONT                          0x0404
#define GL_BACK                           0x0405
#define GL_FRONT_AND_BACK                 0x0408
#define GL_CW                             0x0900
#define GL_CCW                            0x0901

#define GL_CULL_FACE                      0x0B44
#define GL_DEPTH_TEST                     0x0B71
#define GL_SCISSOR_TEST                   0x0C11
#define GL_BLEND                          0x0BE2

#define GL_ZERO                           0
#define GL_ONE                            1
#define GL_SRC_ALPHA                      0x0302
#define GL_ONE_MINUS_SRC_ALPHA            0x0303
#define GL_DST_ALPHA                      0x0304
#define GL_ONE_MINUS_DST_ALPHA            0x0305
#define GL_BLEND_DST_ALPHA                0x80CA
#define GL_BLEND_SRC_ALPHA                0x80CB

#define GL_FRAMEBUFFER                    0x8D40
#define GL_COLOR_ATTACHMENT0              0x8CE0
#define GL_DEPTH_ATTACHMENT               0x8D00
#define GL_FRAMEBUFFER_COMPLETE           0x8CD5
#define GL_FRAMEBUFFER_BINDING            0x8CA6

#define GL_NO_ERROR                       0
#define GL_INVALID_ENUM                   0x0500
#define GL_INVALID_VALUE                  0x0501
#define GL_INVALID_OPERATION              0x0502
#define GL_OUT_OF_MEMORY                  0x0505

#define GL_BYTE                           0x1400
#define GL_UNSIGNED_BYTE                  0x1401
#define GL_SHORT                          0x1402
#define GL_UNSIGNED_SHORT                 0x1403
#define GL_INT                            0x1404
#define GL_UNSIGNED_INT                   0x1405
#define GL_FLOAT                          0x1406

#define GL_RGBA                           0x1908
#define GL_RGB                            0x1907
#define GL_BGRA_EXT                       0x80E1

#define GL_TEXTURE_2D                     0x0DE1
#define GL_TEXTURE_MAG_FILTER             0x2800
#define GL_TEXTURE_MIN_FILTER             0x2801
#define GL_TEXTURE_WRAP_S                 0x2802
#define GL_TEXTURE_WRAP_T                 0x2803
#define GL_NEAREST                        0x2600
#define GL_LINEAR                         0x2601
#define GL_REPEAT                         0x2901
#define GL_CLAMP_TO_EDGE                  0x812F

#define GL_ARRAY_BUFFER                   0x8892
#define GL_ELEMENT_ARRAY_BUFFER           0x8893
#define GL_STATIC_DRAW                    0x88E4
#define GL_DYNAMIC_DRAW                   0x88E8
#define GL_STREAM_DRAW                    0x88E0

#define GL_FRAGMENT_SHADER                0x8B30
#define GL_VERTEX_SHADER                  0x8B31
#define GL_COMPILE_STATUS                 0x8B81
#define GL_LINK_STATUS                    0x8B82
#define GL_INFO_LOG_LENGTH                0x8B84

GLenum glGetError(void);
void   glViewport(GLint x, GLint y, GLsizei width, GLsizei height);
void   glScissor(GLint x, GLint y, GLsizei width, GLsizei height);
void   glClearColor(GLfloat red, GLfloat green, GLfloat blue, GLfloat alpha);
void   glClearDepthf(GLfloat d);
void   glClear(GLbitfield mask);
void   glEnable(GLenum cap);
void   glDisable(GLenum cap);
void   glDepthFunc(GLenum func);
void   glDepthMask(GLboolean flag);
void   glCullFace(GLenum mode);
void   glFrontFace(GLenum mode);
void   glBlendFunc(GLenum sfactor, GLenum dfactor);

void   glGenBuffers(GLsizei n, GLuint *buffers);
void   glDeleteBuffers(GLsizei n, const GLuint *buffers);
void   glBindBuffer(GLenum target, GLuint buffer);
void   glBufferData(GLenum target, GLsizeiptr size, const void *data, GLenum usage);

GLuint glCreateShader(GLenum type);
void   glDeleteShader(GLuint shader);
void   glShaderSource(GLuint shader, GLsizei count, const GLchar *const *string, const GLint *length);
void   glCompileShader(GLuint shader);
void   glGetShaderiv(GLuint shader, GLenum pname, GLint *params);
void   glGetShaderInfoLog(GLuint shader, GLsizei bufSize, GLsizei *length, GLchar *infoLog);

GLuint glCreateProgram(void);
void   glDeleteProgram(GLuint program);
void   glAttachShader(GLuint program, GLuint shader);
void   glLinkProgram(GLuint program);
void   glGetProgramiv(GLuint program, GLenum pname, GLint *params);
void   glGetProgramInfoLog(GLuint program, GLsizei bufSize, GLsizei *length, GLchar *infoLog);
void   glUseProgram(GLuint program);

GLint  glGetUniformLocation(GLuint program, const GLchar *name);
GLint  glGetAttribLocation(GLuint program, const GLchar *name);
void   glBindAttribLocation(GLuint program, GLuint index, const GLchar *name);
void   glUniform1f(GLint location, GLfloat v0);
void   glUniform2f(GLint location, GLfloat v0, GLfloat v1);
void   glUniform3f(GLint location, GLfloat v0, GLfloat v1, GLfloat v2);
void   glUniform4f(GLint location, GLfloat v0, GLfloat v1, GLfloat v2, GLfloat v3);
void   glUniform1fv(GLint location, GLsizei count, const GLfloat *value);
void   glUniform2fv(GLint location, GLsizei count, const GLfloat *value);
void   glUniform3fv(GLint location, GLsizei count, const GLfloat *value);
void   glUniform4fv(GLint location, GLsizei count, const GLfloat *value);
void   glUniform1i(GLint location, GLint v0);
void   glUniformMatrix4fv(GLint location, GLsizei count, GLboolean transpose, const GLfloat *value);

void   glEnableVertexAttribArray(GLuint index);
void   glDisableVertexAttribArray(GLuint index);
void   glVertexAttribPointer(GLuint index, GLint size, GLenum type, GLboolean normalized, GLsizei stride, const void *pointer);

void   glGenTextures(GLsizei n, GLuint *textures);
void   glDeleteTextures(GLsizei n, const GLuint *textures);
void   glBindTexture(GLenum target, GLuint texture);
void   glTexImage2D(GLenum target, GLint level, GLint internalformat, GLsizei width, GLsizei height, GLint border, GLenum format, GLenum type, const void *pixels);
void   glTexParameteri(GLenum target, GLenum pname, GLint param);

void   glGenFramebuffers(GLsizei n, GLuint *framebuffers);
void   glDeleteFramebuffers(GLsizei n, const GLuint *framebuffers);
void   glBindFramebuffer(GLenum target, GLuint framebuffer);
void   glFramebufferTexture2D(GLenum target, GLenum attachment, GLenum textarget, GLuint texture, GLint level);
GLenum glCheckFramebufferStatus(GLenum target);

void   glDrawArrays(GLenum mode, GLint first, GLsizei count);
void   glDrawElements(GLenum mode, GLsizei count, GLenum type, const void *indices);
void   glReadPixels(GLint x, GLint y, GLsizei width, GLsizei height, GLenum format, GLenum type, void *pixels);
void   glFinish(void);
void   glFlush(void);

#ifdef __cplusplus
}
#endif

#endif /* __RBT_GL2_H__ */
