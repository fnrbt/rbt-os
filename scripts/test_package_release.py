#!/usr/bin/env python3
"""Black-box package-release test over localhost HTTP. Run: python3 scripts/test_package_release.py"""
import os
import re
import subprocess
import tempfile
import threading
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
from pathlib import Path

REPO = Path(__file__).resolve().parent.parent
TOOL = REPO / "tools/package-release"
DLL = TOOL / "bin/Debug/net10.0/package-release.dll"
TARGET = "test-x64"
ENV = {**os.environ, "NO_PROXY": "127.0.0.1", "no_proxy": "127.0.0.1"}
MANIFEST = ["/manifest", "/manifest.sig"]


def check(ok, message):  # Unlike assert, survives python -O.
    if not ok:
        raise SystemExit(f"FAIL: {message}")


def run(*args, ok=True):
    p = subprocess.run([str(a) for a in args], cwd=REPO, env=ENV, text=True,
                       capture_output=True, timeout=600)
    detail = f"{' '.join(map(str, args))}\nexit={p.returncode}\n{p.stdout}{p.stderr}"
    check((p.returncode == 0) == ok, detail)
    if not ok:
        check(p.stderr.strip() and "Unhandled exception" not in p.stderr,
              f"expected a clean error on stderr: {detail}")
    return p.stdout if ok else p.stderr


def cli(*args, ok=True):
    return run("dotnet", DLL, *args, ok=ok)


def flip(body):
    mid = len(body) // 2
    return body[:mid] + bytes([body[mid] ^ 1]) + body[mid + 1:]


class Handler(BaseHTTPRequestHandler):
    def do_GET(self):
        s = self.server
        # Held until the body is logged, so a finished client cannot outrun the log.
        with s.lock:
            path = s.root / self.path[1:]
            known = re.fullmatch(r"/(manifest(\.sig)?|objects/[0-9a-fA-F]+)", self.path)
            if not known or not path.is_file():
                s.log.append((self.path, 0))
                self.send_error(404)
                return
            body = path.read_bytes()
            fault = s.faults.get(self.path)
            sent = flip(body) if fault == "flip" else body
            if fault == "truncate":
                sent = body[:len(body) // 2]
            self.send_response(200)
            self.send_header("Content-Length", str(len(body)))
            self.end_headers()
            count = 0
            try:
                count = self.wfile.write(sent)
            except ConnectionError:
                pass
            s.log.append((self.path, count))

    def log_message(self, *_):
        pass


def status(image):
    out = cli("status", image, TARGET)
    high = re.findall(r"\bhighwater=(\d+)", out)
    check(len(high) == 1, f"bad status output: {out}")
    refs = re.findall(r"([\w.-]+):([\w.-]+):([0-9a-fA-F]{32,})\b", out)
    return int(high[0]), sorted(refs)


def test(tmp, server):
    image, url = tmp / "packages.img", f"http://127.0.0.1:{server.server_port}"
    for key in ("good", "wrong"):
        run("openssl", "genpkey", "-algorithm", "ED25519", "-out", tmp / f"{key}.pem")
    public = tmp / "public.pem"
    run("openssl", "pkey", "-in", tmp / "good.pem", "-pubout", "-out", public)

    def publish(name, generation, version, key="good", target=TARGET):
        """Publish the real DLL plus a small file whose content depends on version."""
        small = tmp / f"small-{version}"
        small.write_bytes(f"rbt small package v{version}\n".encode() * 300)
        root, packages = tmp / name, [("tool", "1", DLL), ("small", str(version), small)]
        cli("publish", root, tmp / f"{key}.pem", target, generation,
            *(f"{n}:{v}:{f}" for n, v, f in packages))
        check((root / "manifest.sig").stat().st_size == 64, "signature is not 64 raw bytes")
        # Objects are encoded Packages blobs: metadata plus the original payload verbatim.
        blobs = {p.name: p.read_bytes() for p in (root / "objects").iterdir()}
        check(all(re.fullmatch(r"[0-9a-f]{64}", d) for d in blobs),
              f"{name}: object names are not 64 lowercase hex: {sorted(blobs)}")
        refs = []
        for n, v, f in packages:
            payload = f.read_bytes()
            found = [d for d, blob in blobs.items() if payload in blob]
            check(len(found) == 1, f"{name}: {n}:{v} payload is in {len(found)} objects, not 1")
            refs.append((n, v, found[0]))
        check(sorted(d for _, _, d in refs) == sorted(blobs),
              f"{name}: objects and packages are not 1:1: {refs} vs {sorted(blobs)}")
        return root, sorted(refs)

    def fetch(root, ok=True, faults=None):
        with server.lock:
            server.root, server.faults, server.log = root, faults or {}, []
        out = cli("pull", image, public, TARGET, url, ok=ok)
        with server.lock:
            return out, list(server.log)

    def pull(label, release, generation, downloaded):
        root, refs = release
        out, log = fetch(root)
        objects = [f"/objects/{d}" for n, _, d in refs if n in downloaded]
        check(sorted(p for p, _ in log) == sorted(MANIFEST + objects),
              f"{label}: unexpected requests {log}")
        for path, count in log:
            check(count == (root / path[1:]).stat().st_size, f"{label}: short body for {path}")
        meta = sum(n for p, n in log if p in MANIFEST)
        blob = sum(n for p, n in log if p not in MANIFEST)
        got = {k: int(v) for k, v in re.findall(r"\b(\w+)=(\d+)", out)}
        want = dict(generation=generation, downloaded=len(downloaded),
                    reused=len(refs) - len(downloaded), objectBytes=blob, manifestBytes=meta)
        check(got == want, f"{label}: CLI reported {got}, server observed {want}")
        check(status(image) == (generation, refs), f"{label}: wrong state after remount")
        print(f"PASS {label}: manifest+sig={meta} bytes, objects={blob} bytes")

    def reject(label, root, state, faults=None, objects=(), reason=""):
        """Refused pull: exact object traffic (path, bytes), and state survives remount."""
        err, log = fetch(root, ok=False, faults=faults)
        check(reason in err, f"{label}: expected {reason}, got: {err}")
        check("/manifest" in dict(log), f"{label}: manifest never requested: {log}")
        check([e for e in log if e[0] not in MANIFEST] == list(objects),
              f"{label}: unexpected object requests {log}")
        check(status(image) == state, f"{label}: active refs or highwater changed")
        print(f"PASS {label}: rejected, state preserved")

    g1, g2, g3 = publish("g1", 1, 1), publish("g2", 2, 2), publish("g3", 3, 2)
    pull("fresh install", g1, 1, {"tool", "small"})
    disk = image.stat()
    check(disk.st_blocks * 512 < disk.st_size, "image is not sparse")
    pull("one changed package", g2, 2, {"small"})
    pull("unchanged new generation", g3, 3, set())

    state = (3, g3[1])
    reject("same-generation replay", g3[0], state)
    reject("stale replay", g1[0], state)

    # Every candidate below contains a new object, so premature fetching is visible.
    g4 = publish("g4", 4, 4)
    reject("wrong key", publish("forged", 4, 4, key="wrong")[0], state)
    reject("wrong target", publish("other", 4, 4, target="other-x64")[0], state)
    reject("tampered manifest", g4[0], state, {"/manifest": "flip"})
    reject("tampered signature", g4[0], state, {"/manifest.sig": "flip"})

    # Validly signed but non-canonical: only the manifest parser can refuse this.
    manifest, signature = g4[0] / "manifest", g4[0] / "manifest.sig"
    originals = [(f, f.read_bytes()) for f in (manifest, signature)]
    manifest.write_bytes(originals[0][1] + b"\0")
    run("openssl", "pkeyutl", "-sign", "-rawin", "-inkey", tmp / "good.pem",
        "-in", manifest, "-out", signature)
    reject("signed trailing byte", g4[0], state, reason="InvalidManifest")
    for f, body in originals:
        f.write_bytes(body)

    digest = next(d for n, _, d in g4[1] if n == "small")
    path, size = f"/objects/{digest}", (g4[0] / "objects" / digest).stat().st_size
    reject("same-length corrupt object", g4[0], state, {path: "flip"}, [(path, size)])
    reject("interrupted transfer", g4[0], state, {path: "truncate"}, [(path, size // 2)])
    pull("retry after interruption", g4, 4, {"small"})

    check(g3[1] != g4[1], "rollback needs distinct refs")
    cli("rollback", image, TARGET)
    state = (4, g3[1])
    check(status(image) == state, "rollback must restore generation 3 refs and keep highwater 4")
    print("PASS rollback: previous refs active, highwater=4")
    reject("replay of rolled-back generation", g4[0], state)
    reject("replay of restored generation", g3[0], state)
    pull("update after rollback", publish("g5", 5, 5), 5, {"small"})


def main():
    run("dotnet", "build", TOOL / "package-release.fsproj")
    check(DLL.is_file(), f"build did not produce {DLL}")
    with tempfile.TemporaryDirectory(prefix="rbt-package-release-") as tmp, \
            ThreadingHTTPServer(("127.0.0.1", 0), Handler) as server:
        server.daemon_threads = True
        server.lock, server.root, server.faults, server.log = threading.Lock(), Path(tmp), {}, []
        threading.Thread(target=server.serve_forever, daemon=True).start()
        try:
            test(Path(tmp), server)
        finally:
            server.shutdown()
    print("package release: all checks passed")


if __name__ == "__main__":
    main()
