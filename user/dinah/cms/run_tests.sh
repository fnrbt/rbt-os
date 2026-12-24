#!/usr/bin/env bash
set -euo pipefail

here=$(CDPATH='' cd -- "$(dirname -- "$0")" && pwd)
dinah=${DINAH:-/home/dave/Dev/dinah/dinah}
dinah_root=$(CDPATH='' cd -- "$(dirname -- "$dinah")" && pwd)
tmp=$(mktemp -d)
trap 'rm -rf "$tmp"' EXIT

echo "=== 1. Dinah CMS Unit Tests (Racket host) ==="
"$dinah" run "$here/test_cms.dinah" \
  --stdout \
  --unit httpUnit "$here/http.dinah" \
  --unit routerUnit "$here/router.dinah" \
  --unit markdownUnit "$here/markdown.dinah" \
  --unit viewsUnit "$here/views.dinah" \
  --unit cmsUnit "$here/cms.dinah" \
  --unit serverUnit "$here/server.dinah"

echo ""
echo "=== 2. Build rbt-os Native Artifacts (build.sh) ==="
"$here/build.sh" "$tmp/rbt-out"
ls -la "$tmp/rbt-out"

echo ""
echo "=== 3. Live Loopback TCP Integration Test (native Dinah stage + curl) ==="
stage=${DINAH_STAGE:-}
if [ -z "$stage" ]; then
  stage="$tmp/dinah-stage"
  echo "(building temporary native Dinah x64 stage in $stage ...)"
  "$dinah_root/native/build-compiler.sh" "$stage" >/dev/null
fi

post_list=$(cd "$here/content/posts" && for f in *.md; do printf '%s\n' "${f%.md}"; done | sort)
"$stage/run" "$here/host_server.dinah" \
  --network net \
  --stdout \
  --read-directory mediaDir "$here/content" \
  --text port "0" \
  --text bundleText "$post_list" \
  --unit httpUnit "$here/http.dinah" \
  --unit routerUnit "$here/router.dinah" \
  --unit markdownUnit "$here/markdown.dinah" \
  --unit viewsUnit "$here/views.dinah" \
  --unit cmsUnit "$here/cms.dinah" \
  --unit serverUnit "$here/server.dinah" > "$tmp/server.log" 2>&1 &
srv_pid=$!
cleanup_all() {
  if kill -0 "$srv_pid" 2>/dev/null; then
    kill "$srv_pid" 2>/dev/null || true
    wait "$srv_pid" 2>/dev/null || true
  fi
  rm -rf "$tmp"
}
trap cleanup_all EXIT

ready_line=""
for _ in $(seq 1 100); do
  if [ -s "$tmp/server.log" ]; then
    ready_line=$(head -n 1 "$tmp/server.log")
    case "$ready_line" in READY*) break ;; esac
  fi
  sleep 0.05
done
case "$ready_line" in
  READY\ http://127.0.0.1:*) base=${ready_line#READY } ;;
  *) echo "Server failed to start; log:" >&2; cat "$tmp/server.log" >&2; exit 1 ;;
esac
echo "Loopback server up at $base"

check_curl() {
  local label=$1
  shift
  echo "--- curl: $label ---"
  curl -sS -i "$@"
  echo ""
}

idx_out=$(curl -sS -i "$base/")
echo "$idx_out" | head -n 15
grep -q "HTTP/1.1 200 OK" <<< "$idx_out"
grep -q "Server: rbt-os/Dinah" <<< "$idx_out"
grep -q "Powered by rbt-os / Dinah" <<< "$idx_out"
grep -q "/rss.xml" <<< "$idx_out"
echo "PASS: GET /"

post_out=$(curl -sS -i "$base/posts/hello-rbt-os")
echo "$post_out" | head -n 10
grep -q "HTTP/1.1 200 OK" <<< "$post_out"
grep -q "Hello from rbt-os and Dinah" <<< "$post_out"
echo "PASS: GET /posts/hello-rbt-os"

rss_out=$(curl -sS -i "$base/rss.xml")
echo "$rss_out" | head -n 12
grep -q "HTTP/1.1 200 OK" <<< "$rss_out"
grep -q "application/rss+xml" <<< "$rss_out"
grep -q "<rss version=\"2.0\">" <<< "$rss_out"
echo "PASS: GET /rss.xml"

svg_out=$(curl -sS -i "$base/media/badge.svg")
echo "$svg_out" | head -n 12
grep -q "HTTP/1.1 200 OK" <<< "$svg_out"
grep -q "image/svg+xml" <<< "$svg_out"
etag=$(printf '%s\n' "$svg_out" | tr -d '\r' | awk '/^ETag:/ {print $2}')
[ -n "$etag" ]
echo "PASS: GET /media/badge.svg (ETag=$etag)"

inm_out=$(curl -sS -i -H "If-None-Match: $etag" "$base/media/badge.svg")
echo "$inm_out" | head -n 10
grep -q "HTTP/1.1 304 Not Modified" <<< "$inm_out"
echo "PASS: If-None-Match -> 304"

range_out=$(curl -sS -i -H "Range: bytes=0-15" "$base/media/badge.svg")
echo "$range_out" | head -n 12
grep -q "HTTP/1.1 206 Partial Content" <<< "$range_out"
grep -q "Content-Range: bytes 0-15/" <<< "$range_out"
echo "PASS: Range bytes=0-15 -> 206"

png_status=$(curl -sS -o "$tmp/got.png" -w '%{http_code} %{content_type}' "$base/media/pixel.png")
echo "GET /media/pixel.png -> $png_status"
[ "$png_status" = "200 image/png" ]
cmp "$here/content/media/pixel.png" "$tmp/got.png"
echo "PASS: GET /media/pixel.png byte-identical"

trav_status=$(curl -sS --path-as-is -o /dev/null -w '%{http_code}' "$base/media/../secret")
echo "GET /media/../secret -> $trav_status"
[ "$trav_status" = "400" ] || [ "$trav_status" = "404" ]
echo "PASS: path traversal rejected ($trav_status)"

pct_trav_status=$(curl -sS --path-as-is -o /dev/null -w '%{http_code}' "$base/media/%2e%2e/secret")
echo "GET /media/%2e%2e/secret -> $pct_trav_status"
[ "$pct_trav_status" = "400" ] || [ "$pct_trav_status" = "404" ]
echo "PASS: percent-encoded path traversal rejected ($pct_trav_status)"

hz_out=$(curl -sS -i "$base/healthz")
echo "$hz_out"
grep -q "HTTP/1.1 200 OK" <<< "$hz_out"
grep -q '"ok":true' <<< "$hz_out"
grep -q '"posts":3' <<< "$hz_out"
echo "PASS: GET /healthz"

head_out=$(curl -sS -I "$base/media/pixel.png")
echo "$head_out" | head -n 12
grep -q "HTTP/1.1 200 OK" <<< "$head_out"
grep -q "Content-Length: 69" <<< "$head_out"
echo "PASS: HEAD /media/pixel.png"

echo ""
echo "ALL DINAH CMS TESTS PASSED"
