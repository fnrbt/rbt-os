#!/usr/bin/env python3
"""Check replayed software/virgl presents against a manifest and each other.

Usage: compare.py FRAMES MANIFEST.json OUTDIR
Exit status: 0 = pass, 1 = rendering failure, 2 = invalid input.

A frame's optional nearest_pairs lists [x,y,r1,g1,b1,a1,r2,g2,b2,a2] for pixels
analytically known to sit on a nearest-texel discontinuity. Each backend must
match one of the two colors there; the backends may choose differently.
Samples, coverage and all unlisted pixels stay strict.
"""
from collections import Counter
import json
from pathlib import Path
import shlex
import struct
import sys
import zlib

BACKENDS = ("software", "virgl")


def is_int(value, low, high):
    return type(value) is int and low <= value <= high


def int_list(value, length, high):
    return (isinstance(value, list) and len(value) == length
            and all(is_int(v, 0, high) for v in value))


def validate_spec(spec, where="frame"):
    """Return a copy of a manifest entry with defaults, or raise ValueError."""
    def need(ok, message):
        if not ok:
            raise ValueError(f"{where}: {message}")

    need(isinstance(spec, dict), "must be an object")
    spec = {"tolerance": 2, "edge_budget": 0, "ignore_alpha": False, "nearest_pairs": [], **spec}
    need(isinstance(spec.get("name"), str) and spec["name"], "name must be a non-empty string")
    for key in ("width", "height"):
        need(is_int(spec.get(key), 1, 65535), f"{key} must be a positive integer")
    width, height = spec["width"], spec["height"]
    need(int_list(spec.get("clear"), 4, 255), "clear must be [r,g,b,a]")
    coverage = spec.get("coverage")
    need(int_list(coverage, 2, width * height) and coverage[0] <= coverage[1],
         "coverage must be an ordered [min,max] within the frame area")
    samples = spec.get("samples")
    need(isinstance(samples, list) and samples, "samples must be a non-empty list")
    for sample in samples:
        need(int_list(sample, 6, 65535) and sample[0] < width and sample[1] < height
             and max(sample[2:]) <= 255, f"bad sample {sample!r}; want in-bounds [x,y,r,g,b,a]")
    need(isinstance(spec["nearest_pairs"], list), "nearest_pairs must be a list")
    seen = set()
    for entry in spec["nearest_pairs"]:
        need(int_list(entry, 10, 65535) and entry[0] < width and entry[1] < height
             and max(entry[2:]) <= 255, f"bad nearest_pairs entry {entry!r}; "
             "want in-bounds [x,y,r1,g1,b1,a1,r2,g2,b2,a2]")
        coord = (entry[0], entry[1])
        need(coord not in seen, f"duplicate nearest_pairs coordinate {coord}")
        seen.add(coord)
    need(is_int(spec["tolerance"], 0, 255), "tolerance must be 0..255")
    need(is_int(spec["edge_budget"], 0, width * height), "edge_budget must be 0..frame area")
    need(type(spec["ignore_alpha"]) is bool, "ignore_alpha must be boolean")
    return spec


def close(a, b, tolerance):
    return (abs(a[0] - b[0]) <= tolerance and abs(a[1] - b[1]) <= tolerance
            and abs(a[2] - b[2]) <= tolerance and abs(a[3] - b[3]) <= tolerance)


def pixel(data, width, x, y):
    offset = (y * width + x) * 4
    return data[offset:offset + 4]


def rgba(bgra):
    return [bgra[2], bgra[1], bgra[0], bgra[3]]


def likely_orientation(direct, flipped):
    return "direct" if direct < flipped else "flipped" if flipped < direct else "ambiguous"


def is_coverage_edge(software, virgl, width, height, x, y, clear, tolerance):
    """True only if a covered/clear boundary moved across this single pixel.

    Both backends must agree on both opposite neighbors: one has the software
    color, the other the virgl color. Holes, interior errors and wider shifts
    therefore never qualify.
    """
    s, v = pixel(software, width, x, y), pixel(virgl, width, x, y)
    if close(s, clear, tolerance) == close(v, clear, tolerance):
        return False
    for dx, dy in ((1, 0), (-1, 0), (0, 1), (0, -1)):
        ax, ay, bx, by = x + dx, y + dy, x - dx, y - dy
        if not (0 <= ax < width and 0 <= bx < width and 0 <= ay < height and 0 <= by < height):
            continue
        if all(close(pixel(image, width, ax, ay), v, tolerance)
               and close(pixel(image, width, bx, by), s, tolerance)
               for image in (software, virgl)):
            return True
    return False


def check_backend(spec, data, clear):
    width, height, tolerance = spec["width"], spec["height"], spec["tolerance"]
    coverage = 0
    with memoryview(data) as view, view.cast("I") as pixels:
        for start in range(0, width * height, width):
            for color, count in Counter(pixels[start:start + width]).items():
                if not close(color.to_bytes(4, sys.byteorder), clear, tolerance):
                    coverage += count
    errors, flipped_errors = [], 0
    for x, y, r, g, b, a in spec["samples"]:
        want = (b, g, r, 255 if spec["ignore_alpha"] else a)
        got = pixel(data, width, x, y)
        if not close(got, want, tolerance):
            errors.append({"x": x, "y": y, "expected": rgba(want), "actual": rgba(got)})
        flipped_errors += not close(pixel(data, width, x, height - 1 - y), want, tolerance)
    nearest_errors = []
    for x, y, r1, g1, b1, a1, r2, g2, b2, a2 in spec["nearest_pairs"]:
        if spec["ignore_alpha"]:
            a1 = a2 = 255
        got = pixel(data, width, x, y)
        if not (close(got, (b1, g1, r1, a1), tolerance) or close(got, (b2, g2, r2, a2), tolerance)):
            nearest_errors.append({"x": x, "y": y, "actual": rgba(got),
                                   "expected_either": [[r1, g1, b1, a1], [r2, g2, b2, a2]]})
    return {
        "coverage": coverage,
        "sample_errors": errors,
        "nearest_errors": nearest_errors,
        "orientation": {"direct_errors": len(errors), "flipped_errors": flipped_errors,
                        "likely": likely_orientation(len(errors), flipped_errors)},
    }


def check_pair(spec, software, virgl, clear, nearest_ok):
    """Compare the backends; nearest_ok is the set of (x, y) where both are legal."""
    width, height, tolerance = spec["width"], spec["height"], spec["tolerance"]
    stride, area = width * 4, width * height
    histograms = [[0] * 256 for _ in range(4)]
    heatmap = bytearray(area * 3)
    differing = edges = interior = nearest = 0
    first = first_interior = None
    for y in range(height):
        start = y * stride
        s_row, v_row = software[start:start + stride], virgl[start:start + stride]
        if s_row == v_row:
            continue
        for x in range(width):
            s, v = s_row[x * 4:x * 4 + 4], v_row[x * 4:x * 4 + 4]
            if s == v:
                continue
            differing += 1
            delta = 0
            for channel in range(4):
                d = abs(s[channel] - v[channel])
                histograms[channel][d] += 1
                if d > delta:
                    delta = d
            out = (y * width + x) * 3
            if delta <= tolerance:
                heatmap[out + 2] = 64  # blue: within tolerance
                continue
            if (x, y) in nearest_ok:
                nearest += 1
                heatmap[out] = heatmap[out + 2] = max(96, delta)  # magenta: legal nearest choice
                continue
            edge = is_coverage_edge(software, virgl, width, height, x, y, clear, tolerance)
            heatmap[out + (1 if edge else 0)] = max(96, delta)  # green: edge, red: interior
            if edge:
                edges += 1
            else:
                interior += 1
            if first is None or (not edge and first_interior is None):
                record = {"x": x, "y": y, "class": "edge" if edge else "interior",
                          "software": rgba(s), "virgl": rgba(v)}
                first = first or record
                if not edge:
                    first_interior = record

    channels = {}
    for name, index in (("r", 2), ("g", 1), ("b", 0), ("a", 3)):
        # Bin 0 is incomplete because equal pixels are skipped; it is never used.
        bins = histograms[index]
        channels[name] = {
            "max": max((d for d in range(1, 256) if bins[d]), default=0),
            "mean": sum(d * n for d, n in enumerate(bins)) / area,
            "different": sum(bins[1:]),
            "over_tolerance": sum(bins[tolerance + 1:]),
        }
    if spec["ignore_alpha"]:
        channels["a"] = None

    direct, flipped = edges + interior, None
    if direct:
        flipped = 0
        for y in range(height):
            s_start, v_start = y * stride, (height - 1 - y) * stride
            s_row = software[s_start:s_start + stride]
            v_row = virgl[v_start:v_start + stride]
            if s_row != v_row:
                flipped += sum(not close(s_row[i:i + 4], v_row[i:i + 4], tolerance)
                               for i in range(0, stride, 4))
    return {
        "different_pixels": differing,
        "over_tolerance_pixels": direct + nearest,
        "edge_pixels": edges,
        "interior_pixels": interior,
        "nearest_pixels": nearest,
        "channels": channels,
        "first_divergence": first,
        "first_interior": first_interior,
        "orientation": {"direct_bad": direct, "flipped_bad": flipped,
                        "likely": likely_orientation(direct, flipped) if direct else "direct"},
    }, heatmap


def check_frame(spec, software, virgl):
    """Check two top-down BGRA images; return (metrics, RGB heatmap)."""
    spec = validate_spec(spec)
    area = spec["width"] * spec["height"]
    images = [bytearray(software), bytearray(virgl)]
    r, g, b, a = spec["clear"]
    clear = (b, g, r, 255 if spec["ignore_alpha"] else a)
    for name, data in zip(BACKENDS, images):
        if len(data) != area * 4:
            raise ValueError(f"{name}: {len(data)} bytes, expected {area * 4}")
        if spec["ignore_alpha"]:
            data[3::4] = b"\xff" * area

    failures, backends = [], {}
    low, high = spec["coverage"]
    for name, data in zip(BACKENDS, images):
        result = backends[name] = check_backend(spec, data, clear)
        if not low <= result["coverage"] <= high:
            failures.append(f"{name} coverage {result['coverage']} outside {low}..{high}")
        errors = result["sample_errors"]
        if errors:
            e = errors[0]
            hint = " (looks flipped)" if result["orientation"]["likely"] == "flipped" else ""
            failures.append(f"{name} {len(errors)}/{len(spec['samples'])} samples wrong, first "
                            f"({e['x']},{e['y']}) want {e['expected']} got {e['actual']}{hint}")
        errors = result["nearest_errors"]
        if errors:
            e = errors[0]
            one, two = e["expected_either"]
            failures.append(f"{name} {len(errors)}/{len(spec['nearest_pairs'])} nearest pairs wrong, "
                            f"first ({e['x']},{e['y']}) want {one} or {two} got {e['actual']}")
    nearest_ok = {(entry[0], entry[1]) for entry in spec["nearest_pairs"]}
    for result in backends.values():
        nearest_ok.difference_update((e["x"], e["y"]) for e in result["nearest_errors"])
    pair, heatmap = check_pair(spec, *images, clear, nearest_ok)
    hint = " (looks flipped)" if pair["orientation"]["likely"] == "flipped" else ""
    if pair["interior_pixels"]:
        p = pair["first_interior"]
        failures.append(f"pair {pair['interior_pixels']} non-edge pixels differ, first "
                        f"({p['x']},{p['y']}) software {p['software']} virgl {p['virgl']}{hint}")
    if pair["edge_pixels"] > spec["edge_budget"]:
        failures.append(f"pair {pair['edge_pixels']} edge pixels exceed "
                        f"budget {spec['edge_budget']}{hint}")
    return {"passed": not failures, "failures": failures,
            "ignore_alpha": spec["ignore_alpha"], "tolerance": spec["tolerance"],
            "edge_budget": spec["edge_budget"], "backends": backends, "pair": pair}, heatmap


def write_png(path, width, height, rgb):
    def chunk(kind, data):
        return (struct.pack(">I", len(data)) + kind + data
                + struct.pack(">I", zlib.crc32(kind + data)))

    packer = zlib.compressobj(1)
    body = bytearray()
    for start in range(0, width * height * 3, width * 3):
        body += packer.compress(b"\0" + rgb[start:start + width * 3])
    body += packer.flush()
    path.write_bytes(b"\x89PNG\r\n\x1a\n"
                     + chunk(b"IHDR", struct.pack(">IIBBBBB", width, height, 8, 2, 0, 0, 0))
                     + chunk(b"IDAT", bytes(body)) + chunk(b"IEND", b""))


def bgra_to_rgb(data):
    rgb = bytearray(len(data) // 4 * 3)
    for channel in range(3):
        rgb[channel::3] = data[2 - channel::4]
    return rgb


def read_index(path, frames_size):
    rows = []
    last_serial = last_end = 0
    for number, line in enumerate(path.read_text().splitlines()):
        try:
            index, serial, end, width, height = map(int, line.split("\t"))
        except ValueError:
            raise ValueError(f"{path}:{number + 1}: expected 5 tab-separated integers") from None
        if (index != number or serial <= last_serial or not last_end < end <= frames_size
                or width < 1 or height < 1):
            raise ValueError(f"{path}:{number + 1}: inconsistent present record {line!r}")
        rows.append((serial, end, width, height))
        last_serial, last_end = serial, end
    return rows


def run_frame(outdir, index, spec, row):
    """Check present `index`; either spec or row may be None on a count mismatch."""
    result = {"index": index, "name": spec["name"] if spec else None, "passed": False}
    if row is None:
        return {**result, "failures": ["present missing from replay"]}
    serial, end, width, height = row
    result.update(serial=serial, end_offset=end, width=width, height=height)
    images = []
    try:
        for name in BACKENDS:
            path = outdir / f"{index}.{name}.bgra"
            size = path.stat().st_size
            if size != width * height * 4:
                raise ValueError(f"{path.name}: {size} bytes, expected {width * height * 4}")
            data = path.read_bytes()
            write_png(outdir / f"{index}.{name}.png", width, height, bgra_to_rgb(data))
            images.append(data)
    except (OSError, ValueError) as error:
        return {**result, "failures": [str(error)]}
    if spec is None:
        return {**result, "failures": ["present has no manifest entry"]}
    if (width, height) != (spec["width"], spec["height"]):
        return {**result, "failures": [
            f"size {width}x{height}, expected {spec['width']}x{spec['height']}"]}
    metrics, heatmap = check_frame(spec, *images)
    write_png(outdir / f"{index}.heatmap.png", width, height, heatmap)
    return {**result, **metrics}


def first_divergence(frame):
    """Locate the first bad frame's failure, including when both backends agree."""
    found = {"frame": frame["index"], "name": frame["name"], "failure": frame["failures"][0]}
    if "pair" in frame:
        found["pair"] = frame["pair"]["first_divergence"]
        found["samples"] = {name: next(iter(frame["backends"][name]["sample_errors"]), None)
                            for name in BACKENDS}
        found["nearest"] = {name: next(iter(frame["backends"][name]["nearest_errors"]), None)
                            for name in BACKENDS}
    return found


def write_prefix(source, target, length):
    with source.open("rb") as src, target.open("wb") as dst:
        while length:
            block = src.read(min(length, 1 << 20))
            if not block:
                raise ValueError(f"{source}: truncated while writing reproduction prefix")
            dst.write(block)
            length -= len(block)


def run(frames_path, manifest_path, outdir):
    frames_path, manifest_path, outdir = map(Path, (frames_path, manifest_path, outdir))
    prefix, prefix_manifest = outdir / "prefix.frames", outdir / "prefix.json"
    metrics_path = outdir / "metrics.json"

    def is_input(path):
        return path.exists() and (path.samefile(frames_path) or path.samefile(manifest_path))

    if is_input(metrics_path):
        raise ValueError("inputs would be overwritten; use a different OUTDIR")
    # Never leave a previous run's verdict or reproduction behind, but keep one being rerun.
    metrics_path.unlink(missing_ok=True)
    stale = [path for path in (prefix, prefix_manifest) if not is_input(path)]
    for path in stale:
        path.unlink(missing_ok=True)
    rerunning_prefix = len(stale) < 2

    manifest = json.loads(manifest_path.read_text())
    entries = manifest.get("frames") if isinstance(manifest, dict) else None
    if not isinstance(entries, list) or not entries:
        raise ValueError("manifest: frames must be a non-empty list")
    specs = [validate_spec(entry, f"manifest frame {i}") for i, entry in enumerate(entries)]
    frames_size = frames_path.stat().st_size
    rows = read_index(outdir / "index.tsv", frames_size)
    renderer = (outdir / "renderer.txt").read_text().strip()
    if not renderer:
        raise ValueError("renderer.txt is empty")

    print(f"renderer: {renderer}")
    results = []
    for i in range(max(len(specs), len(rows))):
        result = run_frame(outdir, i, specs[i] if i < len(specs) else None,
                           rows[i] if i < len(rows) else None)
        results.append(result)
        detail = ""
        if "pair" in result:
            pair = result["pair"]
            peak = max(c["max"] for c in pair["channels"].values() if c)
            detail = (f" max={peak} edge={pair['edge_pixels']}/{result['edge_budget']}"
                      f" interior={pair['interior_pixels']} nearest={pair['nearest_pixels']}")
        print(f"{'PASS' if result['passed'] else 'FAIL'} {i} {result['name'] or '?'}{detail}")
        for failure in result["failures"]:
            print(f"  {failure}")

    bad = next((r for r in results if not r["passed"]), None)
    metrics = {"passed": bad is None, "renderer": renderer, "expected_presents": len(specs),
               "actual_presents": len(rows), "first_divergence": None,
               "reproduction": None, "frames": results}
    if bad:
        i = bad["index"]
        if rerunning_prefix:
            # An input occupies a prefix path, so the inputs themselves are the reproduction.
            prefix, prefix_manifest, length = frames_path, manifest_path, frames_size
        else:
            length = rows[i][1] if i < len(rows) else frames_size
            try:
                write_prefix(frames_path, prefix, length)
                prefix_manifest.write_text(
                    json.dumps({**manifest, "frames": entries[:i + 1]}, indent=2) + "\n")
            except (OSError, ValueError):
                prefix.unlink(missing_ok=True)
                prefix_manifest.unlink(missing_ok=True)
                raise
        command = (f"bash scripts/d3d_diff/run.sh {shlex.quote(str(prefix.resolve()))} "
                   f"{shlex.quote(str(prefix_manifest.resolve()))} \"$(mktemp -d)\"")
        metrics["first_divergence"] = first_divergence(bad)
        metrics["reproduction"] = {"frame": i, "prefix_bytes": length, "command": command}
        print(f"first bad frame {i}, prefix {length} bytes; from the repo root:\n  {command}")
    metrics_path.write_text(json.dumps(metrics, indent=2) + "\n")
    print(f"{sum(r['passed'] for r in results)}/{len(results)} passed; {metrics_path}")
    return 1 if bad else 0


def main(argv=None):
    args = sys.argv[1:] if argv is None else argv
    if len(args) != 3:
        print("usage: compare.py FRAMES MANIFEST.json OUTDIR", file=sys.stderr)
        return 2
    try:
        return run(*args)
    except (OSError, ValueError) as error:
        print(f"compare.py: {error}", file=sys.stderr)
        return 2


if __name__ == "__main__":
    sys.exit(main())
