#ifndef APP_FT_PRIVATE_H
#define APP_FT_PRIVATE_H

#include <freetype/config/ftoption.h>
#include <freetype/config/ftstdlib.h>

#define FT_CONFIG_OPTION_DISABLE_STREAM_SUPPORT
#undef FT_CONFIG_OPTION_MAC_FONTS
#undef FT_CONFIG_OPTION_GUESSING_EMBEDDED_RFORK
#undef FT_CONFIG_OPTION_USE_LZW
#undef FT_CONFIG_OPTION_USE_ZLIB

/* Use ReactOS's AMD64 register save/restore without SEH or an OS unwinder. */
#undef ft_jmp_buf
#undef ft_setjmp
#undef ft_longjmp
#define ft_jmp_buf _JUMP_BUFFER
int AppFtSetJump(ft_jmp_buf *, void *) __attribute__((returns_twice));
void AppFtLongJump(const ft_jmp_buf *, int) __attribute__((noreturn));
#define ft_setjmp(buf) AppFtSetJump((ft_jmp_buf *)&(buf), NULL)
#define ft_longjmp(buf, value) AppFtLongJump(&(buf), (value))

/* Keep these CRT symbols from competing with the projection's other users. */
#undef ft_memchr
#undef ft_memcmp
#undef ft_qsort
#undef ft_strcmp
#undef ft_strcpy
#undef ft_strncmp
#undef ft_strstr
#define ft_memchr AppFtMemChr
#define ft_memcmp AppFtMemCmp
#define ft_qsort AppFtSort
#define ft_strcmp AppFtStrCmp
#define ft_strcpy AppFtStrCpy
#define ft_strncmp AppFtStrNCmp
#define ft_strstr AppFtStrStr
void *AppFtMemChr(const void *, int, size_t);
int AppFtMemCmp(const void *, const void *, size_t);
void AppFtSort(void *, size_t, size_t, int (*)(const void *, const void *));
int AppFtStrCmp(const char *, const char *);
char *AppFtStrCpy(char *, const char *);
int AppFtStrNCmp(const char *, const char *, size_t);
char *AppFtStrStr(const char *, const char *);

#endif
