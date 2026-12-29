#!/usr/bin/env python3
"""Regression tests for compare.py: python3 test_compare.py"""
import json
from pathlib import Path
import subprocess
import sys
import tempfile
import unittest

from compare import check_frame

W = H = 8
BLACK, RED, BLUE = (0, 0, 0, 255), (255, 0, 0, 255), (0, 0, 255, 255)
GREEN = (0, 255, 0, 255)
NEAREST = [[2, 2, *RED, *BLUE]]
COMPARE = Path(__file__).resolve().with_name("compare.py")


def image(color=RED, changes=None):
    """Clear frame with a 4x3 rectangle at (1,1), plus {(x, y): rgba} overrides."""
    pixels = {(x, y): color for y in range(1, 4) for x in range(1, 5)}
    pixels.update(changes or {})
    out = bytearray()
    for y in range(H):
        for x in range(W):
            r, g, b, a = pixels.get((x, y), BLACK)
            out += bytes((b, g, r, a))
    return bytes(out)


def flip(data):
    return b"".join(data[y * W * 4:(y + 1) * W * 4] for y in reversed(range(H)))


def spec(**overrides):
    return {"name": "rect", "width": W, "height": H, "clear": list(BLACK),
            "coverage": [12, 12], "samples": [[2, 1, *RED], [2, 6, *BLACK]], **overrides}


def check(software, virgl, **overrides):
    return check_frame(spec(**overrides), software, virgl)[0]


class CheckerTests(unittest.TestCase):
    def test_correct_pair_passes(self):
        result = check(image(), image())
        self.assertTrue(result["passed"], result["failures"])

    def test_same_wrong_color_on_both_fails(self):
        result = check(image(BLUE), image(BLUE))
        self.assertFalse(result["passed"])
        self.assertEqual(result["pair"]["different_pixels"], 0)
        for backend in result["backends"].values():
            self.assertEqual(backend["sample_errors"][0]["actual"], list(BLUE))

    def test_same_wrong_coverage_on_both_fails(self):
        wrong = image(changes={(6, 5): RED})
        result = check(wrong, wrong)
        self.assertFalse(result["passed"])
        for backend in result["backends"].values():
            self.assertEqual(backend["coverage"], 13)
            self.assertEqual(backend["sample_errors"], [])

    def test_both_flipped_fails_with_diagnostic(self):
        wrong = flip(image())
        result = check(wrong, wrong)
        self.assertFalse(result["passed"])
        self.assertEqual(result["pair"]["different_pixels"], 0)
        for backend in result["backends"].values():
            self.assertEqual(backend["orientation"],
                             {"direct_errors": 2, "flipped_errors": 0, "likely": "flipped"})

    def test_one_flipped_backend_is_identified(self):
        result = check(image(), flip(image()), edge_budget=64)
        self.assertFalse(result["passed"])
        self.assertEqual(result["pair"]["orientation"]["likely"], "flipped")
        self.assertEqual(result["pair"]["orientation"]["flipped_bad"], 0)
        self.assertEqual(result["backends"]["software"]["sample_errors"], [])
        self.assertEqual(result["backends"]["virgl"]["orientation"]["likely"], "flipped")

    def test_edge_pixel_needs_budget(self):
        shifted = image(changes={(5, 1): RED})
        for budget, passed in ((0, False), (1, True)):
            with self.subTest(budget=budget):
                result = check(image(), shifted, coverage=[12, 13], edge_budget=budget)
                self.assertEqual(result["passed"], passed, result["failures"])
                self.assertEqual(result["pair"]["edge_pixels"], 1)
                self.assertEqual(result["pair"]["interior_pixels"], 0)

    def test_budget_never_masks_non_edges(self):
        cases = {
            "hole": {(2, 2): BLACK},
            "isolated": {(6, 5): RED},
            "two-pixel shift": {(5, 1): RED, (6, 1): RED},
            "wrong interior color": {(2, 2): BLUE},
        }
        for name, changes in cases.items():
            with self.subTest(name):
                result = check(image(), image(changes=changes), coverage=[0, 64], edge_budget=64)
                self.assertFalse(result["passed"])
                self.assertEqual(result["pair"]["interior_pixels"], len(changes))
                self.assertEqual(result["pair"]["edge_pixels"], 0)

    def test_tolerance_boundary_and_channel_metrics(self):
        for delta, passed in ((2, True), (3, False)):
            with self.subTest(delta=delta):
                other = image(changes={(2, 2): (255, delta, 0, 255)})
                result = check(image(), other)
                self.assertEqual(result["passed"], passed)
                green = result["pair"]["channels"]["g"]
                self.assertEqual(green, {"max": delta, "mean": delta / 64, "different": 1,
                                         "over_tolerance": int(not passed)})
                self.assertEqual(result["pair"]["channels"]["r"]["max"], 0)

    def test_alpha_is_checked_unless_ignored(self):
        other = image((255, 0, 0, 0))
        self.assertFalse(check(image(), other)["passed"])
        self.assertTrue(check(image(), other, ignore_alpha=True)["passed"])

    def test_nearest_pair_accepts_either_color(self):
        red, blue = image(), image(changes={(2, 2): BLUE})
        for software, virgl, count in ((red, red, 0), (blue, blue, 0),
                                       (red, blue, 1), (blue, red, 1)):
            with self.subTest(software=software == red, virgl=virgl == red):
                result, heatmap = check_frame(spec(nearest_pairs=NEAREST), software, virgl)
                self.assertTrue(result["passed"], result["failures"])
                pair = result["pair"]
                self.assertEqual(pair["nearest_pixels"], count)
                self.assertEqual(pair["over_tolerance_pixels"], count)
                self.assertEqual(pair["channels"]["r"]["over_tolerance"], count)
                self.assertEqual((pair["edge_pixels"], pair["interior_pixels"]), (0, 0))
                self.assertIsNone(pair["first_divergence"])
                offset = (2 * W + 2) * 3
                self.assertEqual(bytes(heatmap[offset:offset + 3]),
                                 b"\xff\x00\xff" if count else b"\0\0\0")

    def test_nearest_pair_rejects_color_outside_both(self):
        good, wrong = image(), image(changes={(2, 2): GREEN})
        error = {"x": 2, "y": 2, "actual": list(GREEN),
                 "expected_either": [list(RED), list(BLUE)]}
        for images in ((wrong, wrong), (wrong, good), (good, wrong)):
            with self.subTest(software=images[0] == wrong, virgl=images[1] == wrong):
                result = check(*images, nearest_pairs=NEAREST, edge_budget=64)
                self.assertFalse(result["passed"])
                self.assertEqual(result["pair"]["nearest_pixels"], 0)
                for name, data in zip(("software", "virgl"), images):
                    self.assertEqual(result["backends"][name]["nearest_errors"],
                                     [error] if data == wrong else [])

    def test_nearest_pair_tolerance_boundary(self):
        legal, near_miss = (image(changes={(2, 2): (255, d, 0, 255)}) for d in (2, 3))
        self.assertTrue(check(legal, legal, nearest_pairs=NEAREST)["passed"])
        self.assertFalse(check(near_miss, near_miss, nearest_pairs=NEAREST)["passed"])
        # The backends are within tolerance of each other, but one is illegal.
        result = check(legal, near_miss, nearest_pairs=NEAREST)
        self.assertEqual(result["pair"]["over_tolerance_pixels"], 0)
        self.assertEqual(result["backends"]["software"]["nearest_errors"], [])
        self.assertEqual(len(result["backends"]["virgl"]["nearest_errors"]), 1)
        self.assertFalse(result["passed"])

    def test_nearest_pair_does_not_excuse_adjacent_pixel(self):
        other = image(changes={(2, 2): BLUE, (3, 2): BLUE})
        result = check(image(), other, nearest_pairs=NEAREST)
        self.assertFalse(result["passed"])
        pair = result["pair"]
        self.assertEqual((pair["nearest_pixels"], pair["interior_pixels"]), (1, 1))
        self.assertEqual(pair["over_tolerance_pixels"], 2)
        for key in ("first_divergence", "first_interior"):
            self.assertEqual((pair[key]["x"], pair[key]["y"]), (3, 2))

    def test_nearest_pair_and_edge_budget_are_independent(self):
        shifted = image(changes={(5, 1): RED})
        result = check(image(), shifted, coverage=[12, 13], nearest_pairs=[[5, 1, *BLACK, *RED]])
        self.assertTrue(result["passed"], result["failures"])
        self.assertEqual((result["pair"]["nearest_pixels"], result["pair"]["edge_pixels"]), (1, 0))
        # An otherwise budgeted edge still fails if a backend matches neither color.
        result = check(image(), shifted, coverage=[12, 13], edge_budget=64,
                       nearest_pairs=[[5, 1, *BLACK, *BLUE]])
        self.assertFalse(result["passed"])
        self.assertEqual(len(result["backends"]["virgl"]["nearest_errors"]), 1)

    def test_nearest_pair_keeps_samples_and_coverage_strict(self):
        result = check(image(), image(changes={(2, 2): BLUE}), nearest_pairs=NEAREST,
                       samples=[[2, 2, *RED]])
        self.assertFalse(result["passed"])
        self.assertEqual(len(result["backends"]["virgl"]["sample_errors"]), 1)
        result = check(image(), image(changes={(2, 2): BLACK}),
                       nearest_pairs=[[2, 2, *RED, *BLACK]])
        self.assertFalse(result["passed"])
        self.assertEqual(result["backends"]["virgl"]["coverage"], 11)
        self.assertEqual(result["backends"]["virgl"]["nearest_errors"], [])

    def test_nearest_pair_honors_ignore_alpha(self):
        other = image(changes={(2, 2): (0, 0, 255, 0)})
        self.assertFalse(check(image(), other, nearest_pairs=NEAREST)["passed"])
        result = check(image(), other, nearest_pairs=NEAREST, ignore_alpha=True)
        self.assertTrue(result["passed"], result["failures"])

    def test_invalid_nearest_pairs_are_rejected(self):
        cases = {
            "null": None,
            "not a list": {},
            "short entry": [[2, 2, *RED]],
            "x out of bounds": [[W, 2, *RED, *BLUE]],
            "y out of bounds": [[2, H, *RED, *BLUE]],
            "negative": [[-1, 2, *RED, *BLUE]],
            "color above byte": [[2, 2, *RED, 0, 0, 256, 255]],
            "boolean color": [[2, 2, *RED, 0, 0, True, 255]],
            "duplicate coordinate": [[2, 2, *RED, *BLUE], [2, 2, *RED, *GREEN]],
        }
        for name, pairs in cases.items():
            with self.subTest(name), self.assertRaisesRegex(ValueError, "nearest_pairs"):
                check(image(), image(), nearest_pairs=pairs)


class CliTests(unittest.TestCase):
    def setUp(self):
        temp = tempfile.TemporaryDirectory()
        self.addCleanup(temp.cleanup)
        self.root = Path(temp.name)
        self.out = self.root / "out"
        self.out.mkdir()

    def run_cli(self, presents, specs):
        frames, manifest = self.root / "in.frames", self.root / "in.json"
        frames.write_bytes(bytes(range(100)))
        manifest.write_text(json.dumps({"frames": specs}))
        (self.out / "renderer.txt").write_text("test renderer\n")
        (self.out / "index.tsv").write_text("".join(
            f"{i}\t{i + 1}\t{(i + 1) * 10}\t{W}\t{H}\n" for i in range(len(presents))))
        for i, pair in enumerate(presents):
            for name, data in zip(("software", "virgl"), pair):
                (self.out / f"{i}.{name}.bgra").write_bytes(data)
        return subprocess.run([sys.executable, str(COMPARE), str(frames), str(manifest),
                               str(self.out)], capture_output=True, text=True)

    def metrics(self):
        return json.loads((self.out / "metrics.json").read_text())

    def test_identical_wrong_frame_writes_reproduction(self):
        good, wrong = image(), flip(image())
        proc = self.run_cli([(good, good), (wrong, wrong), (good, good)],
                            [spec(name=name) for name in "abc"])
        self.assertEqual(proc.returncode, 1, proc.stderr)
        self.assertIn("looks flipped", proc.stdout)
        metrics = self.metrics()
        self.assertEqual(metrics["renderer"], "test renderer")
        self.assertEqual([f["passed"] for f in metrics["frames"]], [True, False, True])
        self.assertEqual(metrics["first_divergence"]["frame"], 1)
        self.assertIsNotNone(metrics["first_divergence"]["samples"]["software"])
        self.assertEqual((self.out / "prefix.frames").read_bytes(), bytes(range(20)))
        prefix = json.loads((self.out / "prefix.json").read_text())
        self.assertEqual([f["name"] for f in prefix["frames"]], ["a", "b"])
        for kind in ("software", "virgl", "heatmap"):
            self.assertTrue((self.out / f"1.{kind}.png").read_bytes().startswith(b"\x89PNG"))

    def test_nearest_pairs_are_reported_and_kept_in_prefix(self):
        wrong = image(changes={(2, 2): GREEN})
        specs = [spec(name=name, nearest_pairs=NEAREST) for name in "abc"]
        proc = self.run_cli([(image(), image(changes={(2, 2): BLUE})), (wrong, wrong),
                             (image(), image())], specs)
        self.assertEqual(proc.returncode, 1, proc.stderr)
        self.assertIn("nearest=1", proc.stdout)
        metrics = self.metrics()
        self.assertEqual([f["passed"] for f in metrics["frames"]], [True, False, True])
        self.assertEqual(metrics["frames"][0]["pair"]["nearest_pixels"], 1)
        divergence = metrics["first_divergence"]
        self.assertEqual(divergence["frame"], 1)
        self.assertIn("(2,2)", divergence["failure"])
        error = {"x": 2, "y": 2, "actual": list(GREEN),
                 "expected_either": [list(RED), list(BLUE)]}
        self.assertEqual(divergence["nearest"], {"software": error, "virgl": error})
        prefix = json.loads((self.out / "prefix.json").read_text())
        self.assertEqual(prefix["frames"], specs[:2])

    def test_pass_clears_stale_reproduction(self):
        (self.out / "prefix.frames").write_bytes(b"stale")
        proc = self.run_cli([(image(), image())], [spec()])
        self.assertEqual(proc.returncode, 0, proc.stdout + proc.stderr)
        self.assertTrue(self.metrics()["passed"])
        self.assertFalse((self.out / "prefix.frames").exists())

    def test_present_count_mismatch_fails(self):
        pair = (image(), image())
        for presents, specs in (([pair], [spec(), spec()]), ([pair, pair], [spec()])):
            with self.subTest(presents=len(presents), specs=len(specs)):
                proc = self.run_cli(presents, specs)
                self.assertEqual(proc.returncode, 1, proc.stderr)
                self.assertEqual(self.metrics()["first_divergence"]["frame"], 1)

    def test_manifest_without_samples_is_rejected(self):
        proc = self.run_cli([(image(), image())], [spec(samples=[])])
        self.assertEqual(proc.returncode, 2)
        self.assertIn("samples", proc.stderr)


if __name__ == "__main__":
    unittest.main()
