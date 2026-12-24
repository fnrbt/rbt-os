#!/bin/sh
set -eu
[ "$#" = 1 ] || { echo 'usage: build.sh OUTDIR' >&2; exit 2; }
here=$(CDPATH='' cd -- "$(dirname -- "$0")" && pwd)
mkdir -p -- "$1"
out=$(CDPATH='' cd -- "$1" && pwd)

# Locate Dinah compiler (works from both main repo and git worktrees).
if [ -n "${DINAH:-}" ]; then
  dinah=$DINAH
elif [ -x "$here/../../../../dinah/dinah" ]; then
  dinah="$here/../../../../dinah/dinah"
elif [ -x "/home/dave/Dev/dinah/dinah" ]; then
  dinah="/home/dave/Dev/dinah/dinah"
else
  echo 'dinah compiler not found; set DINAH=/path/to/dinah' >&2
  exit 1
fi
case $dinah in /*) ;; */*) dinah=$PWD/$dinah ;; esac

stage=$(mktemp -d "$out/.dinah-cms.XXXXXX")
trap 'rm -rf -- "$stage"' EXIT

cd "$here"

# Assemble a single self-contained unit from the modular CMS units so
# native-unit --target rbt-os compiles the exact same source files tested on host.
{
  printf 'require machine\n\n'
  printf 'fun httpUnit(env) {\n'
  cat http.dinah
  printf '\n}\n\n'
  printf 'fun routerUnit(env) {\n'
  cat router.dinah
  printf '\n}\n\n'
  printf 'fun markdownUnit(env) {\n'
  cat markdown.dinah
  printf '\n}\n\n'
  printf 'fun viewsUnit(env) {\n'
  cat views.dinah
  printf '\n}\n\n'
  printf 'fun cmsUnit(env) {\n'
  cat cms.dinah
  printf '\n}\n\n'
  printf 'fun serverUnit(env) {\n'
  cat server.dinah
  printf '\n}\n\n'
  sed '1{/^require /d;}' rbt_cms.dinah
} > "$stage/rbt_cms_bundle.dinah"

# Build rbt-os Dinah VM and CMS native unit package.
"$dinah" native-vm --target rbt-os "$stage/dinah.elf"
"$dinah" native-unit --target rbt-os "$stage/rbt_cms_bundle.dinah" "$stage/cms.dnu"

# Pack read-only content directory into deterministic RDCMS001 binary bundle.
python3 - "$here/content" "$stage/content.bundle" <<'PY'
import pathlib, struct, sys

root = pathlib.Path(sys.argv[1])
out_path = pathlib.Path(sys.argv[2])
entries = []

posts_dir = root / "posts"
if posts_dir.is_dir():
    for p in sorted(posts_dir.glob("*.md")):
        slug = p.stem
        entries.append((b"P", slug.encode("utf-8"), p.read_bytes()))

media_dir = root / "media"
if media_dir.is_dir():
    for p in sorted(x for x in media_dir.rglob("*") if x.is_file()):
        rel = p.relative_to(media_dir).as_posix()
        entries.append((b"M", rel.encode("utf-8"), p.read_bytes()))

buf = bytearray(b"RDCMS001")
buf += struct.pack("<I", len(entries))
for kind, path_b, data_b in entries:
    buf += kind
    buf += struct.pack("<H", len(path_b))
    buf += path_b
    buf += struct.pack("<I", len(data_b))
    buf += data_b

out_path.write_bytes(buf)
print(f"packed {len(entries)} entries -> {out_path.name} ({len(buf)} bytes)")
PY

mv -f -- "$stage/dinah.elf" "$stage/cms.dnu" "$stage/content.bundle" "$out/"
echo "built dinah.elf, cms.dnu, content.bundle in $out"
