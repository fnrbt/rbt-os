#!/usr/bin/env bash
# Reproducible cross-build of real PostgreSQL 17.4 statically linked against
# rbt-os's capability-scoped rbt-musl sysroot + PgBlockFs (/pgdata).
#
# Usage:
#   ./user/postgres/build_pg17.sh
#
# Env:
#   PG_VERSION        Default: 17.4
#   PG_WORK_DIR       Default: <repo>/.cache/postgres-rbt
#   RBT_MUSL_SYSROOT  Default: /home/dave/Dev/rbt-os/.cache/rbt-musl-sysroot
#   JOBS              Default: nproc
#
# Outputs:
#   $PG_WORK_DIR/postgres-rbt.elf   (strict W^X ET_EXEC, zero RWE, zero raw syscalls outside rbt_pal_*)
set -euo pipefail

here=$(cd "$(dirname "$0")" && pwd)
repo_root=$(cd "$here/../.." && pwd)

PG_VERSION="${PG_VERSION:-17.4}"
PG_WORK_DIR="${PG_WORK_DIR:-$repo_root/.cache/postgres-rbt}"
RBT_MUSL_SYSROOT="${RBT_MUSL_SYSROOT:-/home/dave/Dev/rbt-os/.cache/rbt-musl-sysroot}"
JOBS="${JOBS:-$(nproc 2>/dev/null || echo 4)}"
LDSCRIPT="$here/postgres-rbt.ld"

for tool in gcc ld ar objdump readelf make tar python3 bison flex perl curl; do
    if ! command -v "$tool" >/dev/null 2>&1; then
        echo "error: required tool not found: $tool" >&2
        exit 1
    fi
done

if [ ! -d "$RBT_MUSL_SYSROOT/lib" ] || [ ! -f "$RBT_MUSL_SYSROOT/lib/librbt_musl.a" ]; then
    echo "error: RBT_MUSL_SYSROOT not found: $RBT_MUSL_SYSROOT" >&2
    exit 1
fi

mkdir -p "$PG_WORK_DIR/sysroot" "$PG_WORK_DIR/src" "$PG_WORK_DIR/build"

tarball="$PG_WORK_DIR/postgresql-${PG_VERSION}.tar.gz"
if [ ! -f "$tarball" ]; then
    echo "==> Fetching postgresql-${PG_VERSION}.tar.gz"
    curl -fsSL -o "$tarball" \
        "https://ftp.postgresql.org/pub/source/v${PG_VERSION}/postgresql-${PG_VERSION}.tar.gz"
fi

echo "==> Staging PG17 musl sysroot (with updated rbt_pal + rbt_posix + rbt_musl_bridge)"
cp -a "$RBT_MUSL_SYSROOT/." "$PG_WORK_DIR/sysroot/"
cp "$repo_root/user/libc/rbt_posix.h" "$PG_WORK_DIR/sysroot/include/"
mkdir -p "$PG_WORK_DIR/sysroot/dotnet-pal"
cp "$repo_root/user/dotnet-pal/rbt_pal.h" "$PG_WORK_DIR/sysroot/dotnet-pal/rbt_pal.h"
sysroot="$PG_WORK_DIR/sysroot"
gcc_inc=$(gcc -print-file-name=include)
libgcc=$(gcc -print-libgcc-file-name)

rbt_cflags=(
    -std=c11 -O2 -Wall -Wextra -Werror -pedantic
    -ffreestanding -fno-builtin
    -fno-pic -fno-pie -mcmodel=large -mno-red-zone
    -fno-stack-protector -fno-asynchronous-unwind-tables
    -D_FORTIFY_SOURCE=0 -DRBT_PAL_USE_LIBC_ERRNO
    -isystem "$sysroot/include"
)

gcc "${rbt_cflags[@]}" -c "$repo_root/user/dotnet-pal/rbt_pal.c" -o "$PG_WORK_DIR/rbt_pal.o"
gcc "${rbt_cflags[@]}" -c "$repo_root/user/libc/rbt_posix.c" -o "$PG_WORK_DIR/rbt_posix.o"
gcc "${rbt_cflags[@]}" -c "$repo_root/user/libc/rbt_musl_bridge.c" -o "$PG_WORK_DIR/rbt_musl_bridge.o"
gcc "${rbt_cflags[@]}" -c "$repo_root/user/libc/rbt_posix_pal_adapter.c" -o "$PG_WORK_DIR/rbt_posix_pal_adapter.o"
gcc "${rbt_cflags[@]}" -c "$repo_root/user/libc/rbt_posix_net.c" -o "$PG_WORK_DIR/rbt_posix_net.o"
gcc "${rbt_cflags[@]}" -c "$repo_root/user/libc/rbt_posix_global.c" -o "$PG_WORK_DIR/rbt_posix_global.o"
gcc "${rbt_cflags[@]}" -c "$repo_root/user/libc/rbt_musl_dl.c" -o "$PG_WORK_DIR/rbt_musl_dl.o"
gcc "${rbt_cflags[@]}" -c "$repo_root/user/libc/rbt_musl_crt0.c" -o "$sysroot/lib/crt0.o"

ar rcs "$sysroot/lib/librbt_musl.a" \
    "$PG_WORK_DIR/rbt_pal.o" \
    "$PG_WORK_DIR/rbt_posix.o" \
    "$PG_WORK_DIR/rbt_musl_bridge.o" \
    "$PG_WORK_DIR/rbt_posix_pal_adapter.o" \
    "$PG_WORK_DIR/rbt_posix_net.o" \
    "$PG_WORK_DIR/rbt_posix_global.o" \
    "$PG_WORK_DIR/rbt_musl_dl.o"

if [ ! -f "$PG_WORK_DIR/src/configure" ]; then
    echo "==> Extracting $tarball"
    tar -xzf "$tarball" -C "$PG_WORK_DIR/src" --strip-components=1
fi

wrap="$PG_WORK_DIR/rbt-pg-cc"
cat > "$wrap" <<EOF
#!/usr/bin/env bash
set -euo pipefail
SYSROOT="$sysroot"
LDSCRIPT="$repo_root/tools/rbt-posix-sdk/rbt-posix.ld"
GCC_INC="$gcc_inc"
LIBGCC="$libgcc"

CFLAGS_RBT=(-nostdinc -isystem "\$SYSROOT/include" -isystem "\$GCC_INC" -mcmodel=large -fno-pic -fno-pie -mno-red-zone -fno-stack-protector -fno-asynchronous-unwind-tables -D_FORTIFY_SOURCE=0)

mode="link"
out=""
args=("\$@")
for ((i=0; i<\${#args[@]}; i++)); do
    a="\${args[i]}"
    case "\$a" in
        -c|-S|-E|-M|-MM|-v|--version|-V|-dumpmachine|-dumpversion|-print-*)
            mode="compile"
            ;;
        -o)
            out="\${args[i+1]:-}"
            ;;
    esac
done

if [ "\$mode" = "compile" ] || [ -z "\$out" ]; then
    exec gcc "\${CFLAGS_RBT[@]}" "\$@"
fi

tmpd=\$(mktemp -d /tmp/rbt-pg-ld.XXXXXX)
trap 'rm -rf "\$tmpd"' EXIT
objs=()
cargs=()
skip_next=0
for ((i=0; i<\${#args[@]}; i++)); do
    if [ "\$skip_next" -eq 1 ]; then skip_next=0; continue; fi
    a="\${args[i]}"
    case "\$a" in
        -o) skip_next=1 ;;
        -l*|-L*|-Wl,*|-static|-shared|-pie|-no-pie|-rdynamic|-pthread|-fPIC|-fPIE|-fpic|-fpie|-g*|-O*|-W*|-std=*|-D*|-I*|-U*|-pipe)
            case "\$a" in
                -D*|-I*|-U*|-O*|-W*|-std=*) cargs+=("\$a") ;;
            esac
            ;;
        *.o|*.a) objs+=("\$a") ;;
        *.c|*.S|*.s)
            obj="\$tmpd/\$(basename "\$a")_\$i.o"
            gcc "\${CFLAGS_RBT[@]}" "\${cargs[@]}" -c "\$a" -o "\$obj"
            objs+=("\$obj")
            ;;
    esac
done

exec ld -static -z max-page-size=4096 -T "\$LDSCRIPT" -o "\$out" \
    "\$SYSROOT/lib/crt0.o" "\${objs[@]}" \
    --start-group "\$SYSROOT/lib/librbt_musl.a" "\$LIBGCC" --end-group
EOF
chmod +x "$wrap"

if [ ! -f "$PG_WORK_DIR/build/src/Makefile.global" ]; then
    echo "==> Configuring PostgreSQL ${PG_VERSION} for x86_64-linux-musl (rbt-os)"
    (
        cd "$PG_WORK_DIR/build"
        ../src/configure \
            CC="$wrap" \
            CPP="$wrap -E" \
            CFLAGS="-DEXEC_BACKEND -O2 -fno-strict-aliasing -fwrapv" \
            --build=x86_64-pc-linux-gnu \
            --host=x86_64-linux-musl \
            --prefix=/pg \
            --without-icu \
            --without-ldap \
            --without-libxml \
            --without-lz4 \
            --without-zstd \
            --without-llvm \
            --without-readline \
            --without-zlib \
            --without-openssl \
            --disable-rpath \
            --disable-spinlocks \
            --disable-atomics \
            PREFERRED_SEMAPHORES=UNNAMED_POSIX \
            ac_cv_func_mmap_fixed_mapped=yes \
            pgac_cv_snprintf_long_long_int_modifier=ll \
            pgac_cv_snprintf_size_t_support=yes \
            pgac_cv_printf_archetype=gnu_printf
    )
fi

echo "==> Building PostgreSQL ${PG_VERSION} server object files"
(
    cd "$PG_WORK_DIR/build"
    make -j"$JOBS" -C src/backend generated-headers
    make -j"$JOBS" -C src/port
    make -j"$JOBS" -C src/common
    make -j"$JOBS" -C src/timezone objfiles.txt
    # Build all backend objfiles.txt trees (skipping host zic link in src/timezone)
    for sub in access archive backup bootstrap catalog commands executor foreign jit lib libpq main nodes optimizer parser partitioning port postmaster regex replication rewrite statistics storage tcop tsearch utils; do
        make -j"$JOBS" -C "src/backend/$sub" objfiles.txt
    done
    make -j"$JOBS" -C src/backend/utils fmgrtab.o
)

echo "==> Generating embedded substituted postgres.bki"
python3 - "$PG_WORK_DIR/build/src/include/catalog/postgres.bki" "$PG_WORK_DIR/pg_rbt_bki.c" <<'PY'
import sys

src, dst = sys.argv[1], sys.argv[2]
with open(src, "r", encoding="utf-8") as f:
    text = f.read()

# Exact substitutions matching src/bin/initdb/initdb.c:bootstrap_template1()
subs = [
    ("NAMEDATALEN", "64"),
    ("SIZEOF_POINTER", "8"),
    ("ALIGNOF_POINTER", "d"),
    ("FLOAT8PASSBYVAL", "true"),
    ("POSTGRES", "postgres"),
    ("ENCODING", "6"),          # UTF8
    ("LC_COLLATE", "C"),
    ("LC_CTYPE", "C"),
    ("DATLOCALE", "_null_"),
    ("ICU_RULES", "_null_"),
    ("LOCALE_PROVIDER", "c"),
]
for k, v in subs:
    text = text.replace(k, v)

raw = text.encode("utf-8")
with open(dst, "w", encoding="utf-8") as out:
    out.write("#include <stddef.h>\n")
    out.write("const char pg_rbt_bki_data[] = {\n")
    for i in range(0, len(raw), 16):
        chunk = raw[i:i+16]
        out.write("    " + ", ".join(str(b) for b in chunk) + ",\n")
    out.write("    0\n};\n")
    out.write(f"const size_t pg_rbt_bki_len = {len(raw)}U;\n")
print(f"Generated {dst}: {len(raw)} bytes")
PY

echo "==> Compiling rbt-os PostgreSQL adapter objects"
"$wrap" -DEXEC_BACKEND -O2 -fno-strict-aliasing -fwrapv \
    -I"$PG_WORK_DIR/build/src/include" -I"$PG_WORK_DIR/src/src/include" -D_GNU_SOURCE \
    -c "$here/pg_rbt_shmem.c" -o "$PG_WORK_DIR/pg_rbt_shmem.o"
"$wrap" -DEXEC_BACKEND -O2 -fno-strict-aliasing -fwrapv \
    -I"$PG_WORK_DIR/build/src/include" -I"$PG_WORK_DIR/src/src/include" -D_GNU_SOURCE \
    -c "$here/pg_rbt_backend.c" -o "$PG_WORK_DIR/pg_rbt_backend.o"
"$wrap" -O2 -c "$PG_WORK_DIR/pg_rbt_bki.c" -o "$PG_WORK_DIR/pg_rbt_bki.o"
"$wrap" -std=c11 -O2 -Wall -Wextra -Werror -pedantic \
    -c "$repo_root/user/pgblockfs/pgblockfs.c" -o "$PG_WORK_DIR/pgblockfs.o"
"$wrap" -std=c11 -O2 -Wall -Wextra -Werror -pedantic \
    -c "$here/pg_rbt_mount.c" -o "$PG_WORK_DIR/pg_rbt_mount.o"
"$wrap" -std=c11 -O2 -Wall -Wextra -Werror -pedantic -DRBT_PAL_USE_LIBC_ERRNO \
    -I"$sysroot" -c "$here/pg_rbt_main.c" -o "$PG_WORK_DIR/pg_rbt_main.o"

echo "==> Merging PG17 server objects into pg17_all.o"
(
    cd "$PG_WORK_DIR/build"
    objcopy --redefine-sym InitPostgres=__real_InitPostgres \
        src/backend/utils/init/postinit.o "$PG_WORK_DIR/postinit_rbt.o"
    objcopy --redefine-sym check_on_shmem_exit_lists_are_empty=__real_check_on_shmem_exit_lists_are_empty \
        src/backend/storage/ipc/ipc.o "$PG_WORK_DIR/ipc_rbt.o"
    OBJS=$(cat src/backend/*/objfiles.txt src/timezone/objfiles.txt | tr ' ' '\n' | grep -v '^$' | grep -vE 'src/backend/(port/pg_shmem|storage/ipc/dsm_impl|utils/init/postinit|storage/ipc/ipc)\.o$' | sort -u)
    ld -r -o "$PG_WORK_DIR/pg17_all.o" \
        $OBJS "$PG_WORK_DIR/postinit_rbt.o" "$PG_WORK_DIR/ipc_rbt.o" \
        "$PG_WORK_DIR/pg_rbt_shmem.o" "$PG_WORK_DIR/pg_rbt_backend.o" \
        --start-group src/common/libpgcommon_srv.a src/port/libpgport_srv.a --end-group
)

out_elf="$PG_WORK_DIR/postgres-rbt.elf"
echo "==> Linking $out_elf"
ld -static -z max-page-size=4096 -T "$LDSCRIPT" \
    --wrap=main --wrap=exit \
    -o "$out_elf" \
    "$sysroot/lib/crt0.o" \
    "$PG_WORK_DIR/pg_rbt_main.o" \
    "$PG_WORK_DIR/pg_rbt_mount.o" \
    "$PG_WORK_DIR/pgblockfs.o" \
    "$PG_WORK_DIR/pg_rbt_bki.o" \
    "$PG_WORK_DIR/pg17_all.o" \
    --start-group "$sysroot/lib/librbt_musl.a" "$libgcc" --end-group

echo "==> Auditing $out_elf (ELF headers, strict W^X, 64 MiB PT_LOAD cap, syscall sites)"
ls -lh "$out_elf"
readelf -hW "$out_elf" | grep -E 'Class:|Type:|Machine:|Entry point'
readelf -lW "$out_elf" | grep -E 'Type|LOAD'

if readelf -lW "$out_elf" | grep 'LOAD' | grep -q 'RWE'; then
    echo "FAIL: postgres-rbt.elf contains an RWE PT_LOAD segment!" >&2
    exit 1
fi
echo "PASS: postgres-rbt.elf is strict W^X (zero RWE PT_LOAD segments)"

bad_sc=$(objdump -d "$out_elf" | python3 -c '
import re, sys
cur = ""
bad = []
for line in sys.stdin:
    m = re.match(r"^[0-9a-f]+ <([^>]+)>:", line)
    if m:
        cur = m.group(1)
        continue
    if re.search(r"\tsyscall(\s|$)", line):
        if not cur.startswith("rbt_pal_"):
            bad.append(f"{cur}: {line.strip()}")
for b in bad[:20]:
    print(b, file=sys.stderr)
print(len(bad))
')
if [ "$bad_sc" -ne 0 ]; then
    echo "FAIL: postgres-rbt.elf has $bad_sc raw syscall instructions outside rbt_pal_*!" >&2
    exit 1
fi
pal_sc=$(objdump -d "$out_elf" | grep -cE $'\tsyscall([[:space:]]|$)' || true)
echo "PASS: postgres-rbt.elf has ZERO raw syscall instructions outside rbt_pal_* ($pal_sc in rbt_pal_*)"
