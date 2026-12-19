# Sourced by the storage, IPC and scheduler checks. The build root for a
# custom manifest is private; in a pinned run $R contains the script snapshot.
rbt_stress_efi() {
    local root=$1 work=$2 os=$3 image
    shift 3
    local -a args=()
    if [[ $os = "$root/os" && $# = 0 ]]; then
        if [[ -n ${B_PINNED:-} || -n ${B_PIN_EFI:-} ]]; then
            if [[ ${B_PIN_EFI_COMPILER:-} != rbt || ! -s ${B_PIN_EFI:-} ]]; then
                echo 'Expected an RBT EFI pin from b run' >&2
                return 1
            fi
            cp "$B_PIN_EFI" "$work/esp/EFI/BOOT/BOOTX64.EFI"
            return
        fi
    else
        python3 -I - "$root" "$work/src" "$os" "$@" <<'PY' || return
from pathlib import Path
import sys

root, source, os_dir = map(lambda p: Path(p).resolve(), sys.argv[1:4])
fixtures = sys.argv[4:]
source.mkdir()
for item in root.iterdir():
    if item.name not in {"os", ".cache"}:
        (source / item.name).symlink_to(item)
manifest = os_dir / "files.txt"
if not manifest.is_file():
    manifest = root / "os/files.txt"
files = [part for line in manifest.read_text().splitlines()
         for part in line.split("#", 1)[0].split()]
if not files:
    sys.exit(f"Empty OS manifest: {manifest}")
if "os/rbt_prelude.fs" not in files:
    files.insert(0, "os/rbt_prelude.fs")
if fixtures:
    files.insert(files.index("os/kernel.fs"), fixtures[0])
for name in files:
    p = Path(name)
    if p.parts[0] != "os":
        continue
    original = os_dir.joinpath(*p.parts[1:])
    target = source / p
    target.parent.mkdir(parents=True, exist_ok=True)
    if name == "os/kernel.fs" and fixtures:
        fixture, hook, call = fixtures
        anchor = "\n" + hook + "\n"
        text = original.read_text()
        if text.count(anchor) != 1:
            sys.exit(f"Expected one kernel hook: {hook}")
        target.write_text(text.replace(anchor, anchor + call + "\n", 1))
    else:
        target.symlink_to(original)
(source / "os/files.txt").write_text("\n".join(files) + "\n")
PY
        args=(--files-from "$work/src/os/files.txt")
    fi
    local build_root=${B_ROOT:-$root}
    if (( ${#args[@]} )); then build_root=$work/src; fi
    image=$(B_ROOT="$build_root" B_STORE="${B_STORE:-${B_ROOT:-$root}/.cache/b}" B_EFI_COMPILER=rbt \
        "$root/tools/build/b" path efi "${args[@]}" | tail -n 1) &&
        [[ -s $image ]] && cp "$image" "$work/esp/EFI/BOOT/BOOTX64.EFI"
}

# Exception reports use the bracketed native marker; kernelPanic uses PANIC:.
stress_panic='PANIC:|\[PANIC\]'
