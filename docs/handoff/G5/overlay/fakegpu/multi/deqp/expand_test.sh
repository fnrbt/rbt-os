#!/usr/bin/env bash
# Unit test for expand.py (deqp case-list expansion: globs, fraction, skip list)
# and for lists/skip.txt (every entry matches at least one case name shape).
set -u
here=$(cd "$(dirname "$0")" && pwd)
d=$(mktemp -d -p "${TMPDIR:-$HOME/.cache}"); trap 'rm -rf "$d"' EXIT
fail=0
check() { if [[ "$2" == "$3" ]]; then echo "ok   $1"; else echo "FAIL $1: got [$2] want [$3]"; fail=1; fi; }
cat >"$d/c2" <<'L'
GROUP: dEQP-GLES2.functional
TEST: dEQP-GLES2.functional.a.x
TEST: dEQP-GLES2.functional.a.y
TEST: dEQP-GLES2.functional.b.x
L
cat >"$d/c3" <<'L'
TEST: dEQP-GLES3.functional.multisample.fbo_4_samples.x
TEST: dEQP-GLES3.functional.fbo.msaa.2_samples.rgba8
TEST: dEQP-GLES3.functional.c.z
L
run() { python3 "$here/expand.py" "$d/g" "$1" "$2" "$d/sk" "$d/c2" "$d/c3" | tr '\n' ' '; }
printf 'dEQP-GLES2.functional.a.*\ndEQP-GLES2.functional.b.x\ndEQP-GLES2.functional.a.x\n' >"$d/g"
check globs+dedup "$(run 1:0 "$d/none")" "dEQP-GLES2.functional.a.x dEQP-GLES2.functional.a.y dEQP-GLES2.functional.b.x "
check fraction "$(run 2:1 "$d/none")" "dEQP-GLES2.functional.a.y "
printf 'dEQP-GLES3.*\n' >"$d/g"
check skip-default "$(run 1:0 "$here/lists/skip.txt")" "dEQP-GLES3.functional.c.z "
check skipped-out "$(tr '\n' ' ' <"$d/sk")" "dEQP-GLES3.functional.multisample.fbo_4_samples.x dEQP-GLES3.functional.fbo.msaa.2_samples.rgba8 "
printf 'dEQP-GLES2.functional.nope\n' >"$d/g"
python3 "$here/expand.py" "$d/g" 1:0 "$d/none" "$d/sk" "$d/c2" >/dev/null 2>&1; check unknown-case-refused "$?" 1
printf 'dEQP-GLES2.zz.*\n' >"$d/g"
python3 "$here/expand.py" "$d/g" 1:0 "$d/none" "$d/sk" "$d/c2" >/dev/null 2>&1; check empty-glob-refused "$?" 1
# the ratchet (expand.py --ratchet): entry and case counts may only shrink
out=$(python3 "$here/expand.py" --ratchet "$here/lists/skip.txt" "$here/lists/skip.cases"); rc=$?
echo "$out"; check skip-ratchet "$rc" 0
# ... and a glob widened past skip.cases is refused when the case lists are known
printf 'dEQP-GLES3.functional.c.*\n' >"$d/sk_wide"
python3 "$here/expand.py" --ratchet "$d/sk_wide" "$here/lists/skip.cases" "$d/c3" >/dev/null; check ratchet-refuses-widened-glob "$?" 1
printf 'dEQP-GLES3.functional.multisample.fbo_4_samples.x\ndEQP-GLES3.functional.fbo.msaa.2_samples.rgba8\n' >"$d/snap"
python3 "$here/expand.py" --ratchet "$here/lists/skip.txt" "$d/snap" "$d/c3" >/dev/null; check ratchet-accepts-listed "$?" 0
sed -i 1d "$d/snap"
python3 "$here/expand.py" --ratchet "$here/lists/skip.txt" "$d/snap" "$d/c3" >/dev/null; check ratchet-refuses-unlisted "$?" 1
if [[ -r "${DEQP_DIR:-/nonexistent}/dEQP-GLES3-cases.txt" ]]; then
    python3 "$here/expand.py" --ratchet "$here/lists/skip.txt" "$here/lists/skip.cases" \
        "$DEQP_DIR"/dEQP-GLES2-cases.txt "$DEQP_DIR"/dEQP-GLES3-cases.txt; check ratchet-vs-deqp "$?" 0
fi
if top=$(git -C "$here" rev-parse --show-toplevel 2>/dev/null) &&
   old=$(git -C "$top" show HEAD:fakegpu/multi/deqp/lists/skip.cases 2>/dev/null); then
    new=$(comm -13 <(echo "$old" | sort) <(sort "$here/lists/skip.cases"))
    check skip-cases-no-new-vs-HEAD "$new" ""
fi
# every skip entry is a dEQP-GLES2/3 glob
bad=$(sed 's/#.*//; s/[[:space:]]*$//; /^$/d' "$here/lists/skip.txt" | grep -v '^dEQP-GLES[23]\.' || true)
check skip-entries-wellformed "$bad" ""
exit $fail
