#!/usr/bin/env python3
"""Exact, zero-tolerance frame comparison against a stock WineD3D reference.

Usage: exact.py REF_DIR [RBT_DIR OUTPUT_DIR]

The reference is stock WineD3D, not native Windows.
With only REF_DIR, reference PNGs are rendered into it. When comparing, REF_DIR is
never written to, and RBT_DIR/index.tsv (from the target replay) is required, with
tab-separated decimals: frame (from 0), command id, prefix byte count, width, height.
Exit status: 0 identical, 1 any difference, missing/bad frame or bad target index,
2 bad usage or reference index.
"""
import hashlib
import json
import operator
import re
import struct
import sys
import zlib
from collections import Counter
from pathlib import Path

REFERENCE = "stock WineD3D reference (not native Windows)"
FORMATS = {21: "A8R8G8B8", 22: "X8R8G8B8"}
REQUIRED_BACKENDS = ("software", "virgl")
OFFSETS = {"r": 2, "g": 1, "b": 0, "a": 3}  # byte offsets within BGRA
MAX_EXAMPLES = 16
# Unchanged is black; one LSB is already 64; saturates at a delta of 13.
AMPLIFY = bytes([0] + [min(255, 64 + 16 * (d - 1)) for d in range(1, 256)])


class FrameError(Exception):
    pass


def read_index(ref_dir):
    path = ref_dir / "index.tsv"
    frames = {}
    for number, line in enumerate(path.read_text().splitlines(), 1):
        if not line.strip():
            continue
        try:
            index, width, height, fmt = (int(field, 10) for field in line.split("\t"))
        except ValueError:
            raise ValueError(f"{path}:{number}: expected 4 tab-separated decimals: {line!r}")
        if index < 0 or width <= 0 or height <= 0:
            raise ValueError(f"{path}:{number}: invalid index or size: {line!r}")
        if fmt not in FORMATS:
            raise ValueError(f"{path}:{number}: unsupported format {fmt}")
        if index in frames:
            raise ValueError(f"{path}:{number}: duplicate frame {index}")
        frames[index] = (width, height, fmt)
    if not frames:
        raise ValueError(f"{path}: no frames")
    return dict(sorted(frames.items()))


def read_target_index(rbt_dir):
    """Return [(width, height)] by frame from the target replay's index.tsv."""
    path = rbt_dir / "index.tsv"
    sizes = []
    for number, line in enumerate(path.read_text().splitlines(), 1):
        fields = line.split("\t")
        if len(fields) != 5 or not all(re.fullmatch(r"[0-9]+", f) for f in fields):
            raise ValueError(f"{path}:{number}: expected 5 tab-separated decimals: {line!r}")
        index, _command, _prefix_bytes, width, height = map(int, fields)
        if index != len(sizes):
            raise ValueError(f"{path}:{number}: frame {index}, expected {len(sizes)}")
        if width == 0 or height == 0:
            raise ValueError(f"{path}:{number}: invalid size {width}x{height}")
        sizes.append((width, height))
    if not sizes:
        raise ValueError(f"{path}: no frames")
    return sizes


def load(path, width, height):
    """Return (raw bytes, sha256), requiring a tightly packed file."""
    try:
        data = path.read_bytes()
    except OSError as error:
        raise FrameError(f"{path.name}: {error.strerror or error}")
    expected = width * height * 4
    if len(data) != expected:
        raise FrameError(
            f"{path.name}: {len(data)} bytes, expected {expected} for {width}x{height}")
    return data, hashlib.sha256(data).hexdigest()


def write_png(path, width, height, planes):
    """Write 8-bit RGB (3 planes) or RGBA (4 planes)."""
    channels = len(planes)
    pixels = bytearray(width * height * channels)
    for offset, plane in enumerate(planes):
        pixels[offset::channels] = plane
    stride = width * channels
    rows = b"".join(
        b"\0" + pixels[start:start + stride] for start in range(0, len(pixels), stride))

    def chunk(kind, body):
        return (struct.pack(">I", len(body)) + kind + body
                + struct.pack(">I", zlib.crc32(kind + body)))

    header = struct.pack(">IIBBBBB", width, height, 8, 6 if channels == 4 else 2, 0, 0, 0)
    path.write_bytes(b"\x89PNG\r\n\x1a\n" + chunk(b"IHDR", header)
                     + chunk(b"IDAT", zlib.compress(rows, 6)) + chunk(b"IEND", b""))


def channel_names(fmt):
    return "rgba" if fmt == 21 else "rgb"


def planes_of(data, fmt):
    return {name: data[OFFSETS[name]::4] for name in channel_names(fmt)}


def comparable(data, fmt):
    """Zero the undefined X byte, for X8R8G8B8 only."""
    if fmt == 22:
        data = bytearray(data)
        data[3::4] = bytes(len(data) // 4)
    return memoryview(data).cast("I")


def channel_stats(ref, rbt):
    """Statistics of the signed difference rbt - ref for one channel."""
    signed = Counter()
    histogram = [0] * 256  # rbt value count - ref value count
    for (a, b), count in Counter(zip(ref, rbt)).items():
        signed[b - a] += count
        histogram[a] -= count
        histogram[b] += count
    total = len(ref)
    nonzero = total - signed[0]
    delta_sum = sum(d * n for d, n in signed.items())
    abs_sum = sum(abs(d) * n for d, n in signed.items())
    peak = max(range(256), key=lambda value: abs(histogram[value]))
    mode = min(((-n, abs(d), d) for d, n in signed.items() if d and n), default=None)
    return {
        "mismatched": nonzero,
        "positive": sum(n for d, n in signed.items() if d > 0),
        "negative": sum(n for d, n in signed.items() if d < 0),
        "min": min(d for d, n in signed.items() if n),
        "max": max(d for d, n in signed.items() if n),
        "max_abs": max(abs(d) for d, n in signed.items() if n),
        "sum": delta_sum,
        "mean": delta_sum / total,
        "mean_abs": abs_sum / total,
        "mean_over_mismatched": delta_sum / nonzero if nonzero else 0.0,
        "most_common_nonzero_delta":
            {"delta": mode[2], "count": -mode[0]} if mode else None,
        "signed_delta_histogram": {str(d): signed[d] for d in sorted(signed) if signed[d]},
        "value_histogram_peak_delta": {"value": peak, "count_delta": histogram[peak]},
    }


def compare(ref, rbt, width, height, fmt):
    ref_planes, rbt_planes = planes_of(ref, fmt), planes_of(rbt, fmt)
    pairs = zip(comparable(ref, fmt), comparable(rbt, fmt))
    bad = [i for i, (a, b) in enumerate(pairs) if a != b]
    channels = {name: channel_stats(ref_planes[name], rbt_planes[name])
                for name in ref_planes}
    peak_channel = max(
        channels, key=lambda c: abs(channels[c]["value_histogram_peak_delta"]["count_delta"]))

    examples = []
    for i in bad[:MAX_EXAMPLES]:
        a = {name: plane[i] for name, plane in ref_planes.items()}
        b = {name: plane[i] for name, plane in rbt_planes.items()}
        examples.append({"x": i % width, "y": i // width, "ref": a, "rbt": b,
                         "delta": {name: b[name] - a[name] for name in a}})

    bbox = None
    columns = {i % width for i in bad}
    if bad:
        # Mismatches are in row-major order; bounds are inclusive.
        bbox = {"x0": min(columns), "y0": bad[0] // width,
                "x1": max(columns), "y1": bad[-1] // width}

    diff = {name: bytes(map(abs, map(operator.sub, ref_planes[name], rbt_planes[name])))
            .translate(AMPLIFY) for name in ref_planes}
    if "a" in diff:
        # Show alpha differences as gray so that no mismatch is ever black.
        alpha = diff.pop("a")
        diff = {name: bytes(map(max, plane, alpha)) for name, plane in diff.items()}

    return {
        "mismatched_pixels": len(bad),
        "total_pixels": width * height,
        "max_channel_delta": max(stats["max_abs"] for stats in channels.values()),
        "histogram_peak_delta": {
            "channel": peak_channel,
            **channels[peak_channel]["value_histogram_peak_delta"]},
        "bbox_inclusive": bbox,
        "distinct_x_count": len(columns),
        "channels_rbt_minus_ref": channels,
        "first_examples": examples,
    }, [diff[name] for name in "rgb"]


def color(value):
    return "#" + "".join(f"{value[name]:02x}" for name in value)


def print_result(label, result):
    if result["mismatched_pixels"] == 0:
        print(f"{label}: EXACT 0/{result['total_pixels']} mismatched")
        return
    peak = result["histogram_peak_delta"]
    box = result["bbox_inclusive"]
    print(f"{label}: DIFF {result['mismatched_pixels']}/{result['total_pixels']} mismatched"
          f" max={result['max_channel_delta']}"
          f" histpeak={peak['channel']}[{peak['value']}]{peak['count_delta']:+d}"
          f" bbox=({box['x0']},{box['y0']})-({box['x1']},{box['y1']})"
          f" distinct_x={result['distinct_x_count']}")
    print("  rbt-ref " + " ".join(
        f"{name}:[{s['min']:+d},{s['max']:+d}] mean={s['mean']:+.4f} n={s['mismatched']}"
        for name, s in result["channels_rbt_minus_ref"].items()))
    print("  first " + " ".join(
        f"({e['x']},{e['y']}) {color(e['ref'])}->{color(e['rbt'])}"
        for e in result["first_examples"][:4]))


def main(argv):
    if len(argv) not in (2, 4):
        print("usage: exact.py REF_DIR [RBT_DIR OUTPUT_DIR]", file=sys.stderr)
        return 2
    ref_dir = Path(argv[1])
    comparing = len(argv) == 4
    if comparing:
        rbt_dir, out_dir = Path(argv[2]), Path(argv[3])
        if out_dir.resolve().is_relative_to(ref_dir.resolve()):
            print(f"error: OUTPUT_DIR {out_dir} must be outside REF_DIR {ref_dir}",
                  file=sys.stderr)
            return 2
    try:
        frames = read_index(ref_dir)
    except (OSError, ValueError) as error:
        print(f"error: {error}", file=sys.stderr)
        return 2

    errors = []

    def fail(message):
        errors.append(message)
        print(f"ERROR {message}")

    print(f"reference: {REFERENCE}")
    for path in sorted(ref_dir.iterdir()):
        match = re.fullmatch(r"([0-9]+)\.bgra", path.name)
        if match and (int(match[1]) not in frames or match[1] != str(int(match[1]))):
            fail(f"reference: {path.name} is not in index.tsv")

    references = {}
    for index, (width, height, fmt) in frames.items():
        try:
            data, digest = load(ref_dir / f"{index}.bgra", width, height)
        except FrameError as error:
            references[index] = {"error": str(error)}
            fail(f"reference: {error}")
            continue
        if not comparing:
            planes = planes_of(data, fmt)
            write_png(ref_dir / f"{index}.png", width, height,
                      [planes[name] for name in channel_names(fmt)])
        references[index] = {"sha256": digest}
    if not comparing:
        written = sum("sha256" in entry for entry in references.values())
        print(f"wrote {written}/{len(frames)} reference PNGs")
        return 1 if errors else 0

    out_dir.mkdir(parents=True, exist_ok=True)
    target_sizes = None
    target_errors = {}  # frame -> why it must not be compared
    try:
        target_sizes = read_target_index(rbt_dir)
    except (OSError, ValueError) as error:
        fail(f"target index: {error}")
        target_errors = dict.fromkeys(frames, "no usable target index.tsv")
    else:
        if len(target_sizes) != len(frames):
            fail(f"target index: {len(target_sizes)} frames, reference has {len(frames)}")
        for index in range(len(target_sizes)):
            if index not in frames:
                fail(f"target index: frame {index} has no reference frame")
        for index, (width, height, _) in frames.items():
            if index >= len(target_sizes):
                target_errors[index] = f"frame {index} is missing from target index.tsv"
            elif target_sizes[index] != (width, height):
                actual = "{}x{}".format(*target_sizes[index])
                target_errors[index] = (
                    f"frame {index} is {actual}, reference is {width}x{height}")
            else:
                continue
            fail(f"target index: {target_errors[index]}")

    found = {name: set() for name in REQUIRED_BACKENDS}
    try:
        names = sorted(path.name for path in rbt_dir.iterdir())
    except OSError as error:
        names = []
        fail(f"rbt: {error}")
    for name in names:
        match = re.fullmatch(r"([0-9]+)\.([^.]+)\.bgra", name)
        if match:
            index = int(match[1])
            found.setdefault(match[2], set()).add(index)
            if index not in frames or match[1] != str(index):
                fail(f"{match[2]}: {name} has no reference frame")

    different = False
    backends = {}
    for backend, indices in found.items():
        if len(indices) != len(frames):
            fail(f"{backend}: {len(indices)} images, reference has {len(frames)}")
        results = []
        for index, (width, height, fmt) in frames.items():
            entry = {"frame": index, "width": width, "height": height,
                     "format": FORMATS[fmt], "x_byte_ignored": fmt == 22,
                     "reference_sha256": references[index].get("sha256"),
                     "rbt_sha256": None, "diff_png": None}
            results.append(entry)
            label = f"{backend} frame {index}"
            try:
                if index in target_errors:
                    raise FrameError(f"not compared: {target_errors[index]}")
                rbt, entry["rbt_sha256"] = load(
                    rbt_dir / f"{index}.{backend}.bgra", width, height)
                if "error" in references[index]:
                    raise FrameError(f"no usable reference: {references[index]['error']}")
                # Reload instead of holding every reference frame in memory.
                ref, digest = load(ref_dir / f"{index}.bgra", width, height)
                if digest != entry["reference_sha256"]:
                    raise FrameError(f"{index}.bgra: reference changed during the run")
            except FrameError as error:
                entry.update(status="error", error=str(error))
                fail(f"{label}: {error}")
                continue
            result, diff = compare(ref, rbt, width, height, fmt)
            entry["diff_png"] = f"{index}.{backend}.diff.png"
            write_png(out_dir / entry["diff_png"], width, height, diff)
            mismatch = result["mismatched_pixels"] != 0
            different |= mismatch
            entry.update(status="different" if mismatch else "exact", **result)
            print_result(label, entry)
        backends[backend] = {"image_count": len(indices), "frames": results}

    passed = not errors and not different
    report = {
        "reference": REFERENCE,
        "reference_is_native_windows": False,
        "tolerance": 0,
        "delta_sign": "rbt - reference",
        "sha256_scope": "raw .bgra file, including undefined X bytes",
        "diff_png_scale": "0 if unchanged, else min(255, 64 + 16 * (abs_delta - 1)); "
                          "alpha delta shown as gray",
        "pass": passed,
        "reference_image_count": len(frames),
        "target_index_frame_count": None if target_sizes is None else len(target_sizes),
        "errors": errors,
        "backends": backends,
    }
    (out_dir / "metrics.json").write_text(json.dumps(report, indent=2) + "\n")
    print(f"{'PASS' if passed else 'FAIL'} vs {REFERENCE}: {out_dir / 'metrics.json'}")
    return 0 if passed else 1


if __name__ == "__main__":
    sys.exit(main(sys.argv))
