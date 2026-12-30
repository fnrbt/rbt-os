#!/bin/sh
# Build strict-W^X freestanding -fPIC shared libraries for the rbt-os C GPU env:
#   out/lib/libGLESv2.so.2
#   out/lib/libEGL.so.1
#   out/lib/libvulkan.so.1
# Also builds standalone strict-W^X ring-3 demo ELFs (gles_3d_demo.elf, vk_3d_demo.elf)
# linked with rbt_crt0.o + rbt_pal.o + the exact same C library sources so they boot
# directly via opt/fsc/pal-guest on rbt-os QEMU/VirGL!
#
# Usage:
#   sh user/gpu-c/build.sh [OUT]
#       Default route described above; RBT_POSIX_ENV_DIR must be unset.
#   RBT_POSIX_ENV_DIR=/abs/input sh user/gpu-c/build.sh /abs/newout
#       Consume a prebuilt user/environments/build.sh posix directory instead of the
#       C GPU providers: lib/ (startup, archives, linker script, root + facade DSOs),
#       include/, bin/*.elf.
#       All apps but es2gears are its prebuilt gles_3d_demo.o, vk_3d_demo.o and vkcube.o,
#       not demos/*.c. The apps are linked exactly as a customer links app.o (-u _start
#       pulls the CRT out of the boot archive, which must come last):
#         ld -static --gc-sections -u _start -z max-page-size=4096 -z noexecstack \
#            -T newout/lib/rbt-posix.ld -o app.elf \
#            newout/lib/rbt_posix_start.o app.o \
#            --whole-archive newout/lib/librbt_posix_env.a --no-whole-archive \
#            newout/lib/librbt_posix_boot.a
#   RBT_POSIX_ENV_DIR=/abs/input sh user/gpu-c/build.sh /abs/newout --shared
#       Only the DSO SDK, for external dynamic clients: include/ and lib/ with the root and
#       facade DSOs, exports.tsv and rbt-posix-root.rsp. The input needs no startup, archive
#       or demo objects. Clients name the libc facade explicitly; there is no libc.so:
#         ld ... --as-needed app.o -L newout/lib -rpath-link newout/lib \
#            @newout/lib/rbt-posix-root.rsp -l:libEGL.so.1 -l:libGLESv2.so.2 \
#            -l:libc.musl-x86_64.so.1
#   RBT_POSIX_ENV_DIR=/abs/input sh user/gpu-c/build.sh /abs/newout --standalone NAME
#       Only bin/NAME.elf; NAME is gles_3d_demo, vk_3d_demo, es2gears, vkcube or sdk_render.
#       sdk_render (tests/Render.fs) also needs RBTC=/abs/compiler.
#       rbt_posix_start.o must import exactly one render grant: rbt_env_render for sdk_render,
#       either for the Vulkan apps, rbt_env_render_present for the rest and the full SDK.
#       The prebuilt Vulkan apps must match it: they import rbt_window_present_vk_image if and
#       only if the startup imports rbt_env_render_present.
#       This only checks the expected profile; the service enforces the authority.
#   RBT_POSIX_ENV_DIR=/abs/image sh user/gpu-c/build.sh --check-abi gles|vulkan|all
#       Link the original C clients against the image's DSOs under TMPDIR. Nothing is run
#       or published; the image needs no startup, archive or demo objects.
# Setting RBT_POSIX_ENV_DIR (even to empty, an error) never falls back to the default
# route. newout must not exist, its parent must; it appears only once fully verified.
set -eu

HERE=$(CDPATH= cd -- "$(dirname -- "$0")" && pwd)
REPO=$(CDPATH= cd -- "$HERE/../.." && pwd)

CC=${CC:-gcc}
LD=${LD:-ld}

BASE_CFLAGS="-std=c11 -O2 -Wall -Wextra -Werror -pedantic -ffreestanding -fno-builtin -mno-red-zone -fno-stack-protector -fno-asynchronous-unwind-tables -U__linux__ -U__unix__ -U_FORTIFY_SOURCE -D_FORTIFY_SOURCE=0"
PIC_CFLAGS="$BASE_CFLAGS -fPIC -fno-plt"
STATIC_CFLAGS="$BASE_CFLAGS -fno-pic -fno-pie -mcmodel=large"

# cc_c FLAGS ARG...: FLAGS is split into words, paths stay quoted.
cc_c() {
    cc_flags=$1; shift
    $CC $cc_flags -I"$HERE/include" -I"$HERE/src" -I"$REPO/user/dotnet-pal" "$@"
}

cc_upstream() {
    cc_flags=$1; shift
    cc_c "$cc_flags" -I"$HERE/demos/compat" -I"$HERE/demos/upstream" "$@"
}

# compile_demo NAME OBJ_DIR FLAGS [MAIN_DEFINE]
compile_demo() {
    demo_obj=$2 demo_flags=$3 demo_main=${4:-}
    case $1 in
        gles_3d_demo|vk_3d_demo)
            cc_c "$demo_flags" ${demo_main:+"$demo_main"} -c "$HERE/demos/$1.c" -o "$demo_obj/$1.o" ;;
        es2gears)
            cc_upstream "$demo_flags" -Wno-pedantic -Wno-unused-parameter -Wno-unused-function -Wno-sign-compare -Wno-old-style-declaration \
                -Dmain=es2gears_upstream_main -c "$HERE/demos/upstream/es2gears.c" -o "$demo_obj/es2gears_upstream.o"
            cc_upstream "$demo_flags" -Wno-pedantic -Wno-unused-parameter -Wno-unused-function \
                -c "$HERE/demos/upstream/matrix.c" -o "$demo_obj/es2gears_matrix.o"
            cc_upstream "$demo_flags" ${demo_main:+"$demo_main"} \
                -c "$HERE/demos/rbt_es2gears_eglut.c" -o "$demo_obj/rbt_es2gears_eglut.o" ;;
        vkcube)
            cc_upstream "$demo_flags" -Wno-pedantic -Wno-unused-function ${demo_main:+"$demo_main"} \
                -c "$HERE/demos/rbt_vkcube.c" -o "$demo_obj/rbt_vkcube.o" ;;
        *) echo "FAIL: unknown demo $1" >&2; exit 1 ;;
    esac
}

env_fail() { echo "FAIL: $*" >&2; exit 1; }

# env_audit CHECK ARG... [-- CHECK ARG...]...: checks are the Python functions listed at
# the end; they run in order and any tool or check failure is fatal.
env_audit() {
    python3 -I - "$@" <<'PY'
import hashlib, os, re, stat, struct, subprocess, sys

ROOT, VER, PAGE = "librbt_posix.so.1", "RBT_POSIX_1.0", 4096
LIBC, RING = "libc.musl-x86_64.so.1", "rbt_pal_ring_syscall"
VULKAN, VK_PRESENT = "libvulkan.so.1", "rbt_window_present_vk_image"
FACADES = ("libEGL.so.1", "libGLESv2.so.2", VULKAN)
ENV = dict(os.environ, LC_ALL="C")
RAW = re.compile(r"\s(?:syscall|sysenter)\s*$|\bint\s+\$0x80\b")
OLD_C = r"(?:glsl|spirv)_tgsi(?:\.c$|_|$)|rbt_(?:(?:glsl|spirv)_compile_to|vb_shader)_tgsi(?:\.|$)"
OLD_PAL = r"rbt_pal_gpu_(?:submit3d|present)(?:\.|$)"

def need(ok, msg):
    if not ok:
        sys.exit("FAIL: " + msg)

def tool(*cmd):
    return subprocess.run(cmd, check=True, stdout=subprocess.PIPE, text=True, errors="replace", env=ENV).stdout

def regular(path):
    with open(os.open(path, os.O_RDONLY | os.O_NOFOLLOW | os.O_NONBLOCK), "rb") as f:
        need(stat.S_ISREG(os.fstat(f.fileno()).st_mode), f"{path}: not a regular file")
        return f.read()

def stage(src, *args):
    """Copy verified inputs; args are absolute destination directories, each followed by its file names."""
    lines = regular(os.path.join(src, "rbt-posix.sha256")).decode().splitlines()
    rows = [re.fullmatch(r"([0-9a-f]{64}) [ *]([^/\s]+)", line) for line in lines]
    need(rows and all(rows), "rbt-posix.sha256: malformed manifest")
    for arg in args:
        if arg.startswith("/"):
            dst = arg
            continue
        want = [m[1] for m in rows if m[2] == arg]
        need(len(want) == 1, f"{arg}: needs exactly one manifest digest, found {len(want)}")
        data = regular(os.path.join(src, arg))
        need(hashlib.sha256(data).hexdigest() == want[0], f"{arg}: digest mismatch")
        with open(os.path.join(dst, arg), "xb") as f:
            f.write(data)

def raw_syscalls(path):
    """Return the containing function of each raw syscall instruction."""
    found, func = [], "?"
    with subprocess.Popen(["objdump", "-d", path], stdout=subprocess.PIPE, text=True, errors="replace", env=ENV) as p:
        for line in p.stdout:
            if line.endswith(">:\n"):
                func = line[line.index("<") + 1:-3]
            elif RAW.search(line):
                found.append(func)
    need(p.returncode == 0, f"objdump failed on {path}")
    return found

def load(path, kind):
    with open(path, "rb") as f:
        data = f.read()
    need(len(data) >= 64 and data[:7] == b"\x7fELF\x02\x01\x01", f"{path}: not little-endian ELF64")
    etype, machine, _, entry, phoff, shoff, _, _, phsize, phnum, shsize, shnum, _ = \
        struct.unpack_from("<HHIQQQIHHHHHH", data, 16)
    need((etype, machine, phsize) == (kind, 62, 56), f"{path}: wrong ELF type or machine")
    ph = [struct.unpack_from("<IIQQQQQQ", data, phoff + i * 56) for i in range(phnum)]
    segs = []  # first page, end page, flags, file offset, vaddr, filesz
    for typ, flags, off, va, _, filesz, memsz, _ in ph:
        need(typ != 3, f"{path}: has PT_INTERP")
        need(typ != 0x6474E551 or not flags & 1, f"{path}: executable stack")
        if typ != 1:
            continue
        need(0 < memsz <= 64 << 20 and filesz <= memsz and off + filesz <= len(data)
             and (va - off) % PAGE == 0, f"{path}: invalid PT_LOAD at {va:#x}")
        need(flags & 3 != 3, f"{path}: writable and executable PT_LOAD at {va:#x}")
        segs.append((va // PAGE, (va + memsz + PAGE - 1) // PAGE, flags, off, va, filesz))
    segs.sort()
    need(segs and all(a[1] <= b[0] for a, b in zip(segs, segs[1:])), f"{path}: missing or page-overlapping PT_LOADs")
    return data, ph, segs, entry, (shoff, shsize, shnum)

def symbols(path, table):
    rows = []
    for line in tool("readelf", "-W", table, path).splitlines():
        p = line.split()
        if len(p) >= 8 and re.fullmatch(r"\d+:", p[0]):
            rows.append((p[4], p[6], p[7]))  # binding, section index, name
    return rows

def no_legacy(path, pattern=OLD_C):
    rows = symbols(path, "-s")
    need(rows, f"{path}: no symbols to audit")
    bad = [name for _, _, name in rows if re.match(pattern, name)]
    need(not bad, f"{path}: legacy GPU symbols: {bad[:4]}")
    return rows

def objects(*paths, pattern=OLD_C):
    for path in paths:
        bad = raw_syscalls(path)
        need(not bad, f"{path}: raw syscall instructions in {bad[:4]}")
        no_legacy(path, pattern)

def app(*paths):
    objects(*paths, pattern=f"{OLD_C}|{OLD_PAL}")

def ring(path):
    names = tool("nm", "-g", "--defined-only", "-j", path).split()
    need(names == [RING], f"{path}: unexpected global definitions: {names[:8]}")
    found = raw_syscalls(path)
    need(found == [RING], f"{path}: needs exactly one raw syscall, in {RING}; found {found[:4]}")

def grant(path, want, *clients):
    """Check the startup's render grant import; want is its name or "any".

    clients are the prebuilt Vulkan app objects linked with it: each must import the window
    image export API exactly when the startup has the window grant.
    """
    got = {"rbt_env_render", "rbt_env_render_present"} & set(tool("nm", "-u", "-j", path).split())
    need(len(got) == 1 and (want == "any" or want in got),
         f"{path}: wrong grant profile: imports {sorted(got)}, needs exactly one ({want})")
    window = "rbt_env_render_present" in got
    for client in clients:
        need((VK_PRESENT in tool("nm", "-u", "-j", client).split()) == window,
             f"{client}: must {'' if window else 'not '}import {VK_PRESENT}: the startup imports {sorted(got)}")

def exe(path):
    data, ph, segs, entry, (shoff, shsize, shnum) = load(path, 2)
    need(all(p[0] != 2 for p in ph), f"{path}: has PT_DYNAMIC")
    need(all(s[4] % PAGE == 0 for s in segs), f"{path}: PT_LOAD not 4KiB aligned")
    need(sum(s[1] - s[0] for s in segs) <= 16384, f"{path}: more than 16384 pages")
    need(any(s[2] & 1 and s[4] <= entry < s[4] + s[5] for s in segs), f"{path}: entry is not executable")
    need(shnum and shsize == 64, f"{path}: no section headers to audit")
    for i in range(shnum):
        _, typ, flags, _, _, size = struct.unpack_from("<IIQQQQ", data, shoff + i * 64)
        need(not (typ in (4, 9, 19) and flags & 2 and size), f"{path}: has runtime relocations")
    undefined = [name for _, index, name in no_legacy(path, f"{OLD_C}|{OLD_PAL}") if index == "UND"]
    need(not undefined, f"{path}: unresolved symbols: {undefined[:8]}")
    print(f"PASS: {os.path.basename(path)} (static ET_EXEC, strict W^X, no unresolved symbols)")

def dso(path, soname):
    """Check the guest rbt_dl contract; return (DT_NEEDED, DT_RUNPATH)."""
    data, ph, segs, _, _ = load(path, 3)
    ro, rw = [s for s in segs if not s[2] & 2], [s for s in segs if s[2] & 2]
    need(ro and rw and len(segs) <= 8 and ro[-1][1] <= rw[0][0], f"{path}: unsupported PT_LOAD layout")
    need((rw[0][0] - ro[0][0]) * PAGE <= 15 << 20, f"{path}: RX+RO span exceeds 15MiB")
    need((rw[-1][1] - rw[0][0]) * PAGE <= 1 << 20, f"{path}: RW span exceeds 1MiB")

    def at(va, size):
        for _, _, _, off, start, filesz in segs:
            if start <= va and va + size <= start + filesz:
                return off + va - start
        need(False, f"{path}: dynamic data outside a file-backed PT_LOAD")

    dynamic = [p for p in ph if p[0] == 2]
    need(len(dynamic) == 1 and dynamic[0][5] % 16 == 0, f"{path}: invalid PT_DYNAMIC")
    off, tags = at(dynamic[0][3], dynamic[0][5]), {}
    for tag, value in struct.iter_unpack("<QQ", data[off:off + dynamic[0][5]]):
        if tag == 0:
            break
        tags.setdefault(tag, []).append(value)

    def one(tag, default=0):
        values = tags.get(tag, [default])
        need(len(values) == 1, f"{path}: duplicate dynamic tag {tag}")
        return values[0]

    # RPATH, REL, TEXTREL, RELRSZ, RELR; DF_TEXTREL; PLTREL must be RELA.
    need(not tags.keys() & {15, 17, 22, 35, 36} and not one(30) & 4 and one(20, 7) == 7,
         f"{path}: forbidden dynamic tag")
    types = set()
    for addr, size in ((one(7), one(8)), (one(23), one(2))):
        if size:
            need(size % 24 == 0, f"{path}: invalid relocation table")
            off = at(addr, size)
            types |= {info & 0xFFFFFFFF for _, info, _ in struct.iter_unpack("<QQq", data[off:off + size])}
    # NONE, 64, GLOB_DAT, JUMP_SLOT, RELATIVE
    need(types <= {0, 1, 6, 7, 8}, f"{path}: forbidden relocation types {sorted(types - {0, 1, 6, 7, 8})}")
    off = at(one(5), one(10))
    strings = data[off:off + one(10)]
    text = lambda o: strings[o:strings.index(b"\0", o)].decode()
    need(text(one(14)) == soname, f"{path}: SONAME is not {soname!r}")
    return [text(v) for v in tags.get(1, [])], [text(v) for v in tags.get(29, [])]

def dynsyms(path):
    """Return ({(name, "@VER" default | "VER" | "")} defined, {(name, "VER" | "")} undefined)."""
    defined, undefined = set(), set()
    for binding, index, name in symbols(path, "--dyn-syms"):
        base, _, version = name.partition("@")
        if index == "UND":
            undefined.add((base, version.lstrip("@")))
        elif binding != "LOCAL" and not (index == "ABS" and base == VER):
            defined.add((base, version))
    return defined, undefined

def sdk(lib, *facades):
    """facades: libc and at least one GPU facade, each once."""
    known = {LIBC, *FACADES}
    need(len(facades) == len(set(facades)) > 1 and LIBC in facades and set(facades) <= known,
         f"sdk: invalid facade selection {facades}")
    need(regular(os.path.join(lib, "rbt-posix-root.rsp")).decode().split()
         == ["--push-state", "--no-as-needed", "-l:" + ROOT, "--pop-state"],
         "rbt-posix-root.rsp: unexpected linker arguments")
    # SONAME, public name, root implementation, version, "-"
    rows = [line.split("\t") for line in regular(os.path.join(lib, "exports.tsv")).decode().splitlines()]
    for row in rows:
        need(len(row) == 5 and all(row) and row[0] in known and row[3:] == [VER, "-"],
             f"exports.tsv: malformed row or unsupported provider {row}")
    # The RBT loader resolves bare names, so a public name may have only one provider. Each
    # facade's exports must equal its rows below, which extends this to the DSOs themselves.
    need(len({row[1] for row in rows}) == len(rows), "exports.tsv: duplicate public name")
    objects(*(os.path.join(lib, so) for so in (ROOT, *facades)))
    root = os.path.join(lib, ROOT)
    needed, _ = dso(root, ROOT)
    defined, undefined = dynsyms(root)
    need(not needed and not undefined, f"{ROOT}: not self-contained: {needed} {sorted(undefined)[:8]}")
    provided = {(name, version.lstrip("@")) for name, version in defined}
    need({"rbt_bind_heap", "rbt_env_start"} <= {name for name, _ in provided}, f"{ROOT}: missing runtime exports")
    for so in facades:
        path = os.path.join(lib, so)
        needed, runpath = dso(path, so)
        need(needed == [ROOT] and runpath == ["$ORIGIN"], f"{so}: wrong NEEDED {needed} or RUNPATH {runpath}")
        defined, undefined = dynsyms(path)
        public = {(row[1], "@" + VER) for row in rows if row[0] == so}
        need(public, f"exports.tsv: no rows for {so}")
        need(defined == public, f"{so}: exports differ from exports.tsv: {sorted(defined ^ public)[:8]}")
        if so == VULKAN:
            missing = {(name, "@" + VER) for name in ("vkGetInstanceProcAddr", "vkGetDeviceProcAddr")} - defined
            need(not missing, f"{so}: missing required exports: {sorted(missing)}")
        diff = {name for name, _ in undefined} ^ {row[2] for row in rows if row[0] == so}
        need(not diff, f"{so}: imports differ from exports.tsv: {sorted(diff)[:8]}")
        need(undefined <= provided, f"{so}: imports not in {ROOT}: {sorted(undefined - provided)[:8]}")
    print(f"PASS: {ROOT} {' '.join(facades)} (closure, exports, W^X, rbt_dl bounds)")

def probe(lib, path, *args):
    """args: the expected GPU facade SONAMEs, then every object linked in, including the PAL."""
    gpu = [arg for arg in args if arg in FACADES]
    linked = [arg for arg in args if arg not in FACADES]
    need(gpu and linked and all(arg.startswith("/") and arg.endswith(".o") for arg in linked),
         f"probe: unsupported provider or object in {args}")
    exports = {so: {(name, VER) for name, version in dynsyms(os.path.join(lib, so))[0] if version == "@" + VER}
               for so in (LIBC, *gpu)}
    rows = [row for arg in linked for row in symbols(arg, "-s")]
    # ld --wrap resolves __real_NAME to NAME.
    used = {re.sub("^__real_", "", name) for _, index, name in rows if index == "UND"}
    used -= {name for binding, index, name in rows if index != "UND" and binding != "LOCAL"}
    want = {symbol for names in exports.values() for symbol in names if symbol[0] in used}
    # Equality also rejects weak, unversioned and root imports: none is a facade export.
    imports = dynsyms(path)[1]
    need(imports == want, f"{path}: imports differ from the facade exports its objects use: {sorted(imports ^ want)[:8]}")
    for so in gpu:
        need(imports & exports[so], f"{path}: no imports from {so}")
    libc = sorted(imports & exports[LIBC])
    needed, runpath = dso(path, "")
    need(sorted(needed) == sorted([ROOT, *gpu, *([LIBC] if libc else [])]) and not runpath,
         f"{path}: wrong NEEDED {needed} or RUNPATH {runpath}")
    print(f"PASS: {os.path.basename(path)} (DSO consumer link, {len(imports)} imports; non-GPU: "
          f"{' '.join('@'.join(symbol) for symbol in libc) or 'none'})")

def publish(src, dst):
    need(not os.path.lexists(dst), f"{dst}: already exists")
    os.rename(src, dst)

CHECKS = {f.__name__: f for f in (stage, ring, objects, app, grant, exe, sdk, probe, publish)}
args = sys.argv[1:]
try:
    while args:
        end = args.index("--") if "--" in args else len(args)
        CHECKS[args[0]](*args[1:end])
        args = args[end + 1:]
except (OSError, ValueError, struct.error, subprocess.SubprocessError) as e:
    sys.exit(f"FAIL: {args[0]}: {e}")
PY
}

ENV_GLES="libEGL.so.1 libGLESv2.so.2"
ENV_VK=libvulkan.so.1
ENV_LIBC=libc.musl-x86_64.so.1

# env_work PARENT: private work tree, always removed on exit.
env_work() {
    ENV_WORK=$(mktemp -d "$1/.rbt-posix-env.XXXXXX")
    trap 'rm -rf "$ENV_WORK"' EXIT
    trap 'exit 1' HUP INT TERM
    ENV_OUT="$ENV_WORK/out" ENV_OBJ="$ENV_WORK/obj" ENV_LIB="$ENV_WORK/out/lib"
    [ -z "$ENV_ONLY" ] || ENV_LIB="$ENV_WORK/lib"
    ENV_CFLAGS="$PIC_CFLAGS -ffunction-sections -fdata-sections"
    unset LD_RUN_PATH  # GNU ld would turn it into DT_RUNPATH
    mkdir -p "$ENV_OUT" "$ENV_OBJ" "$ENV_LIB"
}

# env_sdk "GPU_FACADE..." [FILE...] [-- CHECK ARG...]...: stage the DSO SDK with its matching
# libc facade, plus any more files for lib/, from one manifest read, then audit it.
env_sdk() {
    sdk_sos="$ENV_LIBC $1"; shift
    env_audit stage "$RBT_POSIX_ENV_DIR" "$ENV_LIB" librbt_posix.so.1 exports.tsv rbt-posix-root.rsp \
        $sdk_sos "$@" -- sdk "$ENV_LIB" $sdk_sos
    $CC $ENV_CFLAGS -URBT_PAL_USE_LIBC_ERRNO \
        -c "$REPO/user/dotnet-pal/rbt_pal.c" -o "$ENV_OBJ/rbt_pal_pic.o"
}

# env_package [FILE...] [-- CHECK ARG...]...: env_sdk with every facade, GPU aliases and headers.
env_package() {
    env_sdk "$ENV_GLES $ENV_VK" "$@"
    ln -s libEGL.so.1    "$ENV_LIB/libEGL.so"
    ln -s libGLESv2.so.2 "$ENV_LIB/libGLESv2.so"
    ln -s libvulkan.so.1 "$ENV_LIB/libvulkan.so"
    mkdir "$ENV_OUT/include"
    cp -r "$HERE/include/." "$ENV_OUT/include/"
}

# env_demo FUNC NAME OBJ_DIR: call FUNC NAME "GPU_SONAME..." "LD_FLAG..." OBJ...
env_demo() {
    case $2 in
        es2gears) "$1" "$2" "$ENV_GLES" --wrap=mat4_frustum_gl \
                      "$3/es2gears_upstream.o" "$3/es2gears_matrix.o" "$3/rbt_es2gears_eglut.o" ;;
        vk_3d_demo|vkcube) "$1" "$2" "$ENV_VK" "" "$3/$2.o" ;;
        *) "$1" "$2" "$ENV_GLES" "" "$3/$2.o" ;;
    esac
}

# env_probe (see env_demo): audited throwaway DSO consumer, linked only against the staged SDK.
env_probe() {
    probe_out="${4%/*}/$1.probe.so" probe_gpu=$2 probe_libs= probe_flags=$3
    for so in $2 "$ENV_LIBC"; do probe_libs="$probe_libs -l:$so"; done
    shift 3
    set -- "$@" "$ENV_OBJ/rbt_pal_pic.o"
    $LD -shared -nostdlib --as-needed -z defs -z now -z noexecstack -z max-page-size=4096 \
        -Bsymbolic --hash-style=both $probe_flags -o "$probe_out" "$@" \
        -L "$ENV_LIB" -rpath-link "$ENV_LIB" "@$ENV_LIB/rbt-posix-root.rsp" $probe_libs
    env_audit probe "$ENV_LIB" "$probe_out" $probe_gpu "$@"
}

# env_c_probes NAME...: the original C clients, as DSO consumers only.
env_c_probes() {
    echo "==> Checking original C client imports (link only: never run or shipped)"
    mkdir "$ENV_OBJ/c"
    for demo in "$@"; do
        compile_demo "$demo" "$ENV_OBJ/c" "$ENV_CFLAGS" -Dmain=rbt_demo_main
        [ "$demo" != vkcube ] || mv "$ENV_OBJ/c/rbt_vkcube.o" "$ENV_OBJ/c/vkcube.o"
        env_demo env_probe "$demo" "$ENV_OBJ/c"
    done
}

env_check_abi() {
    case $1 in
        gles)   abi_sos=$ENV_GLES abi_demos="gles_3d_demo es2gears" ;;
        vulkan) abi_sos=$ENV_VK abi_demos="vk_3d_demo vkcube" ;;
        all)    abi_sos="$ENV_GLES $ENV_VK" abi_demos="gles_3d_demo es2gears vk_3d_demo vkcube" ;;
        *) env_fail "--check-abi needs gles, vulkan or all, not: $1" ;;
    esac
    case ${TMPDIR:-/tmp} in /*) ;; *) env_fail "TMPDIR must be an absolute path" ;; esac
    env_work "${TMPDIR:-/tmp}"
    env_sdk "$abi_sos"
    env_c_probes $abi_demos
    echo "==> Link check passed: $1 (nothing was run or published)"
}

# env_link (see env_demo): static ET_EXEC and, for the full SDK, a DSO consumer of the same objects.
env_link() {
    app=$1 app_gpu=$2 app_flags=$3
    shift 3
    $LD -static --gc-sections -u _start -z max-page-size=4096 -z noexecstack $app_flags \
        -T "$ENV_LIB/rbt-posix.ld" -o "$ENV_OUT/bin/$app.elf" \
        "$ENV_LIB/rbt_posix_start.o" "$@" --whole-archive "$ENV_LIB/librbt_posix_env.a" --no-whole-archive \
        "$ENV_LIB/librbt_posix_boot.a"
    env_audit app "$@" -- exe "$ENV_OUT/bin/$app.elf"
    [ -n "$ENV_ONLY" ] || env_probe "$app" "$app_gpu" "$app_flags" "$@"
}

# env_app NAME: apps not built here are staged prebuilt objects.
env_app() {
    case $1 in
        es2gears) compile_demo "$1" "$ENV_OBJ" "$ENV_CFLAGS" -Dmain=rbt_demo_main ;;
        sdk_render) "$RBTC" --shared --no-heap --target x86_64-linux --define RBT_POSIX --emit-obj \
                        -o "$ENV_OBJ/sdk_render.o" "$HERE/tests/Render.fs" ;;
    esac
    env_demo env_link "$1" "$ENV_OBJ"
}

# env_static: PAL, startup and archives, then the static apps; the full SDK is packaged with them.
env_static() {
    mkdir "$ENV_OUT/bin"

    echo "==> Compiling PAL objects"
    for src in libc/rbt_crt0 dotnet-pal/rbt_pal libc/rbt_posix_pal_adapter; do
        $CC $STATIC_CFLAGS -ffunction-sections -fdata-sections -URBT_PAL_USE_LIBC_ERRNO \
            -c "$REPO/user/$src.c" -o "$ENV_OBJ/${src##*/}.o"
    done
    # rbt_posix_start.o imports the header's static ring syscall: emit it and make it global.
    $CC -x c $STATIC_CFLAGS -ffunction-sections -fdata-sections -fkeep-static-functions \
        -c "$REPO/user/dotnet-pal/rbt_ring.h" -o "$ENV_OBJ/rbt_pal_ring.o"
    objcopy --globalize-symbol=rbt_pal_ring_syscall "$ENV_OBJ/rbt_pal_ring.o"

    echo "==> Verifying prebuilt POSIX environment"
    set -- rbt_posix_start.o librbt_posix_env.a
    case $ENV_ONLY in
        '') set -- "$@" "$ENV_OBJ" gles_3d_demo.o vk_3d_demo.o vkcube.o ;;
        gles_3d_demo|vk_3d_demo|vkcube) set -- "$@" "$ENV_OBJ" "$ENV_ONLY.o" ;;
    esac
    set -- "$@" -- grant "$ENV_LIB/rbt_posix_start.o" "$env_grant"
    case $ENV_ONLY in
        '') set -- "$@" "$ENV_OBJ/vk_3d_demo.o" "$ENV_OBJ/vkcube.o" ;;
        vk_3d_demo|vkcube) set -- "$@" "$ENV_OBJ/$ENV_ONLY.o" ;;
    esac
    set -- "$@" -- ring "$ENV_OBJ/rbt_pal_ring.o" \
        -- objects "$ENV_LIB/rbt_posix_start.o" "$ENV_LIB/librbt_posix_env.a" \
        "$ENV_OBJ/rbt_crt0.o" "$ENV_OBJ/rbt_posix_pal_adapter.o"
    if [ -n "$ENV_ONLY" ]; then
        env_audit stage "$RBT_POSIX_ENV_DIR" "$ENV_LIB" "$@"
    else
        env_package "$@"
    fi
    ar rcs "$ENV_LIB/librbt_posix_boot.a" "$ENV_OBJ/rbt_crt0.o" "$ENV_OBJ/rbt_pal.o" \
        "$ENV_OBJ/rbt_pal_ring.o" "$ENV_OBJ/rbt_posix_pal_adapter.o"
    cp "$REPO/tools/rbt-posix-sdk/rbt-posix.ld" "$ENV_LIB/rbt-posix.ld"

    echo "==> Building ring-3 ELFs against the prebuilt POSIX environment"
    for demo in ${ENV_ONLY:-gles_3d_demo vk_3d_demo es2gears vkcube}; do env_app "$demo"; done
}

env_build() {
    case $RBT_POSIX_ENV_DIR in /*) ;; *) env_fail "RBT_POSIX_ENV_DIR must be an absolute path" ;; esac
    [ -d "$RBT_POSIX_ENV_DIR" ] || env_fail "RBT_POSIX_ENV_DIR is not a directory: $RBT_POSIX_ENV_DIR"
    ENV_ONLY= env_shared= env_grant=rbt_env_render_present
    case $# in
        1) ;;
        2) if [ "$1" = --check-abi ]; then
               env_check_abi "$2"
               return
           fi
           [ "$2" = --shared ] || env_fail "unexpected argument: $2"
           env_shared=1 ;;
        3) [ "$2" = --standalone ] || env_fail "unexpected argument: $2"
           case $3 in
               gles_3d_demo|es2gears) ENV_ONLY=$3 ;;
               vk_3d_demo|vkcube) ENV_ONLY=$3 env_grant=any ;;
               sdk_render)
                   case ${RBTC:-} in /*) ;; *) env_fail "sdk_render requires RBTC=/abs/compiler" ;; esac
                   [ -f "$RBTC" ] && [ -x "$RBTC" ] || env_fail "RBTC is not an executable file: $RBTC"
                   ENV_ONLY=$3 env_grant=rbt_env_render ;;
               *) env_fail "unknown standalone demo: $3" ;;
           esac ;;
        *) env_fail "usage: RBT_POSIX_ENV_DIR=/abs/input build.sh /abs/newout [--shared | --standalone NAME] | --check-abi gles|vulkan|all" ;;
    esac
    case $1 in /*) OUT=${1%/} ;; *) env_fail "output must be an absolute path" ;; esac
    [ -n "$OUT" ] && [ ! -e "$OUT" ] && [ ! -L "$OUT" ] || env_fail "output must not already exist: $1"

    env_work "$(dirname -- "$OUT")"
    if [ -n "$env_shared" ]; then
        echo "==> Verifying prebuilt POSIX environment (DSO SDK only)"
        env_package
    else
        env_static
    fi
    [ -n "$ENV_ONLY" ] || env_c_probes gles_3d_demo es2gears vk_3d_demo vkcube

    env_audit publish "$ENV_OUT" "$OUT"
    echo "==> Done: $OUT"
}

if [ "${RBT_POSIX_ENV_DIR+set}" = set ]; then
    env_build "$@"
    exit 0
fi
for arg in "$@"; do
    case $arg in --shared|--standalone|--check-abi) env_fail "$arg requires RBT_POSIX_ENV_DIR" ;; esac
done

OUT=${1:-"$HERE/out"}
LIB_OUT="$OUT/lib"
INC_OUT="$OUT/include"
OBJ_PIC="$OUT/obj-pic"
OBJ_STATIC="$OUT/obj-static"
BIN_OUT="$OUT/bin"
mkdir -p "$LIB_OUT" "$INC_OUT" "$OBJ_PIC" "$OBJ_STATIC" "$BIN_OUT"

SHARED_LD="$OUT/rbt-gpu-shared.ld"
cat > "$SHARED_LD" <<'EOF'
PHDRS
{
    text PT_LOAD FLAGS(5); /* PF_R | PF_X */
    data PT_LOAD FLAGS(6); /* PF_R | PF_W */
    dynamic PT_DYNAMIC FLAGS(6);
}
SECTIONS
{
    . = 0x0 + SIZEOF_HEADERS;
    .hash          : { *(.hash) } :text
    .dynsym        : { *(.dynsym) } :text
    .dynstr        : { *(.dynstr) } :text
    .rela.dyn      : { *(.rela.dyn) *(.rela.data*) *(.rela.got*) *(.rela.rodata*) } :text
    .rela.plt      : { *(.rela.plt) } :text
    .plt           : { *(.plt) *(.plt.*) } :text
    .text          : { *(.text .text.*) } :text
    .rodata        : { *(.rodata .rodata.* .rodata.str*) } :text
    . = ALIGN(0x1000);
    .data.rel.ro   : { *(.data.rel.ro .data.rel.ro.*) } :data
    .dynamic       : { *(.dynamic) } :data :dynamic
    .got           : { *(.got) *(.got.plt) } :data
    .data          : { *(.data .data.*) } :data
    .bss           : { *(.bss .bss.*) *(COMMON) } :data
    /DISCARD/ : { *(.eh_frame*) *(.note*) *(.comment*) *(.gnu.hash*) }
}
EOF

echo "==> Compiling -fPIC objects for libGLESv2.so.2, libEGL.so.1, libvulkan.so.1"
cc_c "$PIC_CFLAGS" -c "$HERE/src/glsl_tgsi.c"   -o "$OBJ_PIC/glsl_tgsi.o"
cc_c "$PIC_CFLAGS" -c "$HERE/src/spirv_tgsi.c"  -o "$OBJ_PIC/spirv_tgsi.o"
cc_c "$PIC_CFLAGS" -c "$HERE/src/rbt_gles2.c"   -o "$OBJ_PIC/rbt_gles2.o"
cc_c "$PIC_CFLAGS" -c "$HERE/src/rbt_egl.c"     -o "$OBJ_PIC/rbt_egl.o"
cc_c "$PIC_CFLAGS" -c "$HERE/src/rbt_vulkan.c"  -o "$OBJ_PIC/rbt_vulkan.o"

echo "==> Linking shared libraries"
$LD -shared -z max-page-size=0x1000 --hash-style=sysv -Bsymbolic -soname libGLESv2.so.2 -T "$SHARED_LD" \
    -o "$LIB_OUT/libGLESv2.so.2" "$OBJ_PIC/glsl_tgsi.o" "$OBJ_PIC/rbt_gles2.o"
$LD -shared -z max-page-size=0x1000 --hash-style=sysv -Bsymbolic -soname libEGL.so.1 -T "$SHARED_LD" \
    -o "$LIB_OUT/libEGL.so.1" "$OBJ_PIC/rbt_egl.o" -L"$LIB_OUT" -l:libGLESv2.so.2
$LD -shared -z max-page-size=0x1000 --hash-style=sysv -Bsymbolic -soname libvulkan.so.1 -T "$SHARED_LD" \
    -o "$LIB_OUT/libvulkan.so.1" "$OBJ_PIC/spirv_tgsi.o" "$OBJ_PIC/rbt_vulkan.o"

ln -sfn libGLESv2.so.2 "$LIB_OUT/libGLESv2.so"
ln -sfn libEGL.so.1    "$LIB_OUT/libEGL.so"
ln -sfn libvulkan.so.1 "$LIB_OUT/libvulkan.so"
cp -r "$HERE/include/." "$INC_OUT/"

check_so() {
    so="$1"
    name=$(basename "$so")
    if readelf -lW "$so" | grep -q 'RWE'; then
        echo "FAIL: $name contains RWE PT_LOAD segment!" >&2; exit 1
    fi
    if readelf -dW "$so" | grep -q 'TEXTREL'; then
        echo "FAIL: $name contains DT_TEXTREL!" >&2; exit 1
    fi
    sc_cnt=$(objdump -d "$so" | grep -cE '\bsyscall\b' || true)
    if [ "$sc_cnt" -ne 0 ]; then
        echo "FAIL: $name contains $sc_cnt raw syscall instructions!" >&2; exit 1
    fi
    echo "PASS: $name (strict W^X, zero RWE, zero DT_TEXTREL, zero raw syscall)"
}

check_so "$LIB_OUT/libGLESv2.so.2"
check_so "$LIB_OUT/libEGL.so.1"
check_so "$LIB_OUT/libvulkan.so.1"

echo "==> Building standalone ring-3 strict-W^X demo ELFs (gles_3d_demo.elf, vk_3d_demo.elf)"
cc_c "$STATIC_CFLAGS" -c "$REPO/user/libc/rbt_crt0.c"      -o "$OBJ_STATIC/rbt_crt0.o"
cc_c "$STATIC_CFLAGS" -c "$REPO/user/dotnet-pal/rbt_pal.c" -o "$OBJ_STATIC/rbt_pal.o"
cc_c "$STATIC_CFLAGS" -c "$HERE/src/glsl_tgsi.c"           -o "$OBJ_STATIC/glsl_tgsi.o"
cc_c "$STATIC_CFLAGS" -c "$HERE/src/spirv_tgsi.c"          -o "$OBJ_STATIC/spirv_tgsi.o"
cc_c "$STATIC_CFLAGS" -c "$HERE/src/rbt_gles2.c"           -o "$OBJ_STATIC/rbt_gles2.o"
cc_c "$STATIC_CFLAGS" -c "$HERE/src/rbt_egl.c"             -o "$OBJ_STATIC/rbt_egl.o"
cc_c "$STATIC_CFLAGS" -c "$HERE/src/rbt_vulkan.c"          -o "$OBJ_STATIC/rbt_vulkan.o"
compile_demo gles_3d_demo "$OBJ_STATIC" "$STATIC_CFLAGS"
compile_demo vk_3d_demo "$OBJ_STATIC" "$STATIC_CFLAGS"

echo "==> Compiling unmodified upstream es2gears (Mesa) + vkcube (Khronos)"
compile_demo es2gears "$OBJ_STATIC" "$STATIC_CFLAGS"
compile_demo vkcube "$OBJ_STATIC" "$STATIC_CFLAGS"

# Tiny crt glue: naked _start aligns RSP to 16B per SysV ABI -> rbt_demo_entry -> rbt_pal_exit
cat > "$OUT/demo_glue.c" <<'EOF'
#include <stdint.h>
#include "rbt_pal.h"
extern int main(void);
static rbt_pal_tls_t g_main_tls;
void rbt_demo_entry(void) {
    (void)rbt_pal_init_tls(&g_main_tls);
    int rc = main();
    rbt_pal_exit((int64_t)rc);
}
__asm__(
    ".text\n"
    ".globl _start\n"
    "_start:\n"
    "  andq $-16, %rsp\n"
    "  xorq %rbp, %rbp\n"
    "  call rbt_demo_entry\n"
    "  ud2\n"
);
void *memcpy(void *d, const void *s, size_t n) {
    uint8_t *dp = (uint8_t *)d;
    const uint8_t *sp = (const uint8_t *)s;
    for (size_t i = 0; i < n; i++) dp[i] = sp[i];
    return d;
}
void *memset(void *d, int v, size_t n) {
    uint8_t *dp = (uint8_t *)d;
    for (size_t i = 0; i < n; i++) dp[i] = (uint8_t)v;
    return d;
}
EOF
cc_c "$STATIC_CFLAGS" -c "$OUT/demo_glue.c" -o "$OBJ_STATIC/demo_glue.o"

$LD -static -z max-page-size=4096 -T "$REPO/tools/rbt-posix-sdk/rbt-posix.ld" \
    -o "$BIN_OUT/gles_3d_demo.elf" \
    "$OBJ_STATIC/demo_glue.o" "$OBJ_STATIC/rbt_pal.o" "$OBJ_STATIC/glsl_tgsi.o" \
    "$OBJ_STATIC/rbt_gles2.o" "$OBJ_STATIC/rbt_egl.o" "$OBJ_STATIC/gles_3d_demo.o"

$LD -static -z max-page-size=4096 -T "$REPO/tools/rbt-posix-sdk/rbt-posix.ld" \
    -o "$BIN_OUT/vk_3d_demo.elf" \
    "$OBJ_STATIC/demo_glue.o" "$OBJ_STATIC/rbt_pal.o" "$OBJ_STATIC/spirv_tgsi.o" \
    "$OBJ_STATIC/rbt_vulkan.o" "$OBJ_STATIC/vk_3d_demo.o"

$LD -static -z max-page-size=4096 --wrap=mat4_frustum_gl -T "$REPO/tools/rbt-posix-sdk/rbt-posix.ld" \
    -o "$BIN_OUT/es2gears.elf" \
    "$OBJ_STATIC/demo_glue.o" "$OBJ_STATIC/rbt_pal.o" "$OBJ_STATIC/glsl_tgsi.o" \
    "$OBJ_STATIC/rbt_gles2.o" "$OBJ_STATIC/rbt_egl.o" \
    "$OBJ_STATIC/es2gears_upstream.o" "$OBJ_STATIC/es2gears_matrix.o" "$OBJ_STATIC/rbt_es2gears_eglut.o"

$LD -static -z max-page-size=4096 -T "$REPO/tools/rbt-posix-sdk/rbt-posix.ld" \
    -o "$BIN_OUT/vkcube.elf" \
    "$OBJ_STATIC/demo_glue.o" "$OBJ_STATIC/rbt_pal.o" "$OBJ_STATIC/spirv_tgsi.o" \
    "$OBJ_STATIC/rbt_vulkan.o" "$OBJ_STATIC/rbt_vkcube.o"

check_elf() {
    elf="$1"
    name=$(basename "$elf")
    if readelf -lW "$elf" | grep -q 'RWE'; then
        echo "FAIL: $name contains RWE PT_LOAD segment!" >&2; exit 1
    fi
    if readelf -dW "$elf" 2>/dev/null | grep -q 'TEXTREL'; then
        echo "FAIL: $name contains DT_TEXTREL!" >&2; exit 1
    fi
    echo "PASS: $name (strict W^X, zero RWE, zero DT_TEXTREL)"
}

check_elf "$BIN_OUT/gles_3d_demo.elf"
check_elf "$BIN_OUT/vk_3d_demo.elf"
check_elf "$BIN_OUT/es2gears.elf"
check_elf "$BIN_OUT/vkcube.elf"
# Verify zero raw syscall outside rbt_pal.o
for obj in glsl_tgsi.o spirv_tgsi.o rbt_gles2.o rbt_egl.o rbt_vulkan.o es2gears_upstream.o es2gears_matrix.o rbt_es2gears_eglut.o rbt_vkcube.o; do
    sc=$(objdump -d "$OBJ_STATIC/$obj" | grep -cE '\bsyscall\b' || true)
    if [ "$sc" -ne 0 ]; then
        echo "FAIL: $obj contains $sc raw syscall instructions!" >&2; exit 1
    fi
done
echo "PASS: zero raw syscall instructions outside rbt_pal.o"
echo "==> Done: $OUT"
