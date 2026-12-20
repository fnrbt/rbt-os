#!/usr/bin/env bash
# Static single-threaded x86-64 C runtime for memory-only workers. Build the
# portable parts of musl, not a Linux libc with an emulated syscall layer.
set -euo pipefail
here=$(cd "$(dirname "$0")" && pwd)
src=$1
root=$2
shift 2
cd "$src"

# There is no thread pointer, locale switching or shared FILE in this ABI.
# Keep musl's C locale and its string-backed printf/scanf streams.
sed -i -e 's/^#define CURRENT_LOCALE .*/#define CURRENT_LOCALE C_LOCALE/' \
       -e 's/^#define CURRENT_UTF8 .*/#define CURRENT_UTF8 0/' src/internal/locale_impl.h
sed -i -e '/^#define FLOCK(f) /c#define FLOCK(f)' \
       -e '/^#define FUNLOCK(f) /c#define FUNLOCK(f)' src/internal/stdio_impl.h

units=(ctype/* string/* stdlib/* math/* complex/* multibyte/* fenv/*
       internal/{floatscan,intscan,shgetc} locale/{__lctrans,c_locale,langinfo}
       stdio/{snprintf,vsnprintf,sprintf,vsprintf,vfprintf,fwrite,__towrite}
       stdio/{sscanf,vsscanf,vfscanf,__toread,__uflow}
       time/{gmtime,gmtime_r,strftime,__secs_to_tm,__tm_to_secs,__month_to_secs,__year_to_secs}
       prng/rand errno/strerror env/{getenv,__environ})
base=()
for unit in "${units[@]}"; do base+=("./src/$unit.c"); done
make -s -j"${JOBS:-2}" ARCH=x86_64 CC=clang CFLAGS="$* -Wno-unused-command-line-argument" \
    BASE_GLOBS="${base[*]}" ARCH_GLOBS='./src/string/x86_64/*.s ./src/setjmp/x86_64/*.s ./src/fenv/x86_64/*.s ./src/math/x86_64/*.[csS]' \
    prefix="$root" install-headers lib/libc.a
mkdir -p "$root/lib"
clang "$@" -Os -Wall -Wextra -Werror -c "$here/runtime.c" -o runtime.o
cp lib/libc.a "$root/lib/libc.a"
ar rcs "$root/lib/libc.a" runtime.o
# libm functions live in libc on musl.
ln -sf libc.a "$root/lib/libm.a"
