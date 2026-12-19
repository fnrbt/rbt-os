# Source this in the harness that enforces a host wall-clock deadline.
# Wrappers pass the base budget unchanged so each consumer scales it once.
ts_scale() {
    local scale="${B_TIME_SCALE:-1}" var seconds
    [[ "$scale" =~ ^[0-9]+(\.[0-9]+)?$ ]] || return 0
    [[ "$scale" =~ ^1(\.0+)?$ ]] && return 0
    for var in "$@"; do
        seconds="${!var:-}"
        [[ "$seconds" =~ ^[0-9]+$ ]] || continue
        seconds=$(LC_ALL=C awk -v t="$seconds" -v s="$scale" 'BEGIN { printf "%d", t * s + 0.5 }')
        printf -v "$var" '%s' "$seconds"
    done
    return 0
}
