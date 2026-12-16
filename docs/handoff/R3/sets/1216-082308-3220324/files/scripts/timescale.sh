# scripts/timescale.sh -- source it, then `ts_scale VAR...`: multiplies each numeric
# VAR (host-side timeouts, seconds) by B_TIME_SCALE, the load factor `b run` exports
# (1-min load / CPUs, 1.0..4.0), so a loaded host stretches the deadline instead of
# failing a slow-but-correct run.  Each value is scaled once across nested harnesses
# (B_TS_DONE_<VAR> remembers the scaled value).  Guest-side timeouts are not touched.
ts_scale() {
    local s="${B_TIME_SCALE:-1}" v n m
    [[ "$s" =~ ^[0-9]+(\.[0-9]+)?$ ]] || return 0
    for v in "$@"; do
        n="${!v:-}"
        [[ "$n" =~ ^[0-9]+$ ]] || continue
        m="B_TS_DONE_$v"
        [[ "${!m:-}" == "$n" ]] && continue
        n=$(awk -v t="$n" -v s="$s" 'BEGIN { printf "%d", t * s + 0.5 }')
        printf -v "$v" '%s' "$n"
        export "$m=$n"
    done
    return 0
}
