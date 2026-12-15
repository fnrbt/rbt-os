#!/usr/bin/env python3
"""Differential fuzzer for fsc's join / short-circuit / liveness handling.

Generates random small F# functions that put if/&&/||/match/let/while in
value position (plus calls, to force spills), compiles them with fsc (JIT
runner) and with `dotnet fsi`, and compares the printed results.

usage: compiler/tools/fuzz_join.py FSC_DLL WORKDIR [rounds] [funcs_per_round] [seed]
  FUZZ_STRESS=1  generate the register-pressure variant instead (many live
                 values, nested while loops with calls, tuples across calls)
  FSC_DLL  path to fsc.dll (e.g. bin/Debug/net10.0/fsc.dll)
  WORKDIR  scratch dir (also used as TMPDIR for fsc; must not be the repo)
Exit status 1 on the first mismatch; the failing program is kept in WORKDIR.

Values stay small (no multiplication by variables), so fsi's 32-bit int and
fsc's 64-bit int agree.
"""
import os, random, subprocess, sys

VARS0 = ["a", "b", "c"]


class Gen:
    def __init__(self, rng):
        self.r = rng
        self.n = 0

    def fresh(self):
        self.n += 1
        return "t%d" % self.n

    def atom(self, vs):
        if self.r.random() < 0.7:
            return self.r.choice(vs)
        return str(self.r.randint(-3, 9))

    def cond(self, vs, d):
        k = self.r.randint(0, 5 if d > 0 else 1)
        if k == 0:
            return "(%s < %s)" % (self.expr(vs, d - 1), self.expr(vs, d - 1))
        if k == 1:
            return "(%s = %s)" % (self.expr(vs, d - 1), self.atom(vs))
        if k == 2:
            return "(%s && %s)" % (self.cond(vs, d - 1), self.cond(vs, d - 1))
        if k == 3:
            return "(%s || %s)" % (self.cond(vs, d - 1), self.cond(vs, d - 1))
        if k == 4:
            return "(%s || %s || %s)" % (self.cond(vs, d - 1), self.cond(vs, d - 1), self.cond(vs, d - 1))
        return "(not %s)" % self.cond(vs, d - 1)

    def expr(self, vs, d):
        if d <= 0:
            return self.atom(vs)
        k = self.r.randint(0, 8)
        if k == 0:
            return "(%s + %s)" % (self.expr(vs, d - 1), self.expr(vs, d - 1))
        if k == 1:
            return "(%s - %s)" % (self.expr(vs, d - 1), self.atom(vs))
        if k == 2:
            return "(if %s then %s else %s)" % (self.cond(vs, d - 1), self.expr(vs, d - 1), self.expr(vs, d - 1))
        if k == 3:
            return "(h %s)" % self.expr(vs, d - 1)
        if k == 4:
            return "(%s / 3)" % self.expr(vs, d - 1)
        if k == 5:
            return "(match (%s) %% 3 with | 0 -> %s | 1 -> %s | _ -> %s)" % (
                self.expr(vs, d - 1), self.expr(vs, d - 1), self.expr(vs, d - 1), self.expr(vs, d - 1))
        if k == 6:
            v = self.fresh()
            return "(let %s = %s in %s)" % (v, self.expr(vs, d - 1), self.expr(vs + [v], d - 1))
        if k == 7:
            v = self.fresh()
            return "(let %s = (if %s then 1 else 0) in %s + %s)" % (v, self.cond(vs, d - 1), v, self.expr(vs + [v], d - 1))
        return self.atom(vs)

    def body(self, d):
        """Function body as statements (4-space indented)."""
        lines = []
        vs = list(VARS0)
        for _ in range(self.r.randint(1, 3)):
            v = self.fresh()
            lines.append("    let %s = %s" % (v, self.expr(vs, d)))
            vs.append(v)
        if self.r.random() < 0.5:
            acc, i = self.fresh(), self.fresh()
            lines.append("    let mutable %s = 0" % acc)
            lines.append("    let mutable %s = 0" % i)
            lines.append("    while %s < %d do" % (i, self.r.randint(1, 4)))
            lines.append("        if %s then %s <- %s + %s else %s <- %s - 1" % (
                self.cond(vs, 2), acc, acc, self.expr(vs, 1), acc, acc))
            lines.append("        %s <- %s + 1" % (i, i))
            vs.append(acc)
        if self.r.random() < 0.4:
            lines.append("    if %s then printfn \"side\"" % self.cond(vs, 2))
        lines.append("    %s" % self.expr(vs, d))
        return "\n".join(lines)


    def stress_body(self):
        """Stress variant: many simultaneously live values, nested loops with
        calls (closure and direct), heap tuples kept live across calls."""
        r = self.r
        lines = []
        vs = list(VARS0)
        for _ in range(r.randint(6, 12)):
            v = self.fresh()
            if r.random() < 0.2:
                lines.append("    let %s = fst (%s, %s) + snd (%s, %s)" % (v, self.atom(vs), self.atom(vs), self.atom(vs), self.atom(vs)))
            else:
                lines.append("    let %s = %s" % (v, self.expr(vs, 1)))
            vs.append(v)
        tup = self.fresh()
        lines.append("    let %s = (%s, %s)" % (tup, r.choice(vs), r.choice(vs)))
        accs = [self.fresh() for _ in range(r.randint(1, 3))]
        for acc in accs:
            lines.append("    let mutable %s = %s" % (acc, r.choice(vs)))
        i, j = self.fresh(), self.fresh()
        lines.append("    let mutable %s = 0" % i)
        lines.append("    while %s < %d do" % (i, r.randint(1, 4)))
        lines.append("        let mutable %s = 0" % j)
        lines.append("        while %s < %d do" % (j, r.randint(1, 3)))
        inner = vs + accs + [i, j]
        for acc in accs:
            k = r.randint(0, 3)
            if k == 0:
                lines.append("            %s <- %s + h %s" % (acc, acc, r.choice(inner)))
            elif k == 1:
                lines.append("            %s <- %s + k2 %s %s" % (acc, acc, r.choice(inner), r.choice(inner)))
            elif k == 2:
                lines.append("            if %s then %s <- %s + h (fst %s) else %s <- %s - snd %s" % (
                    self.cond(inner, 1), acc, acc, tup, acc, acc, tup))
            else:
                lines.append("            %s <- (if %s then %s else h %s) - %s" % (
                    acc, self.cond(inner, 1), acc, acc, r.choice(vs)))
            lines.append("            if %s > 1000 || %s < -1000 then %s <- %s %% 97" % (acc, acc, acc, acc))
        lines.append("            %s <- %s + 1" % (j, j))
        lines.append("        %s <- %s + h 0" % (i, i))
        allv = vs + accs
        r.shuffle(allv)
        lines.append("    (%s + fst %s) %% 100003" % (" + ".join(allv), tup))
        return "\n".join(lines)


def program(rng, nfuncs):
    g = Gen(rng)
    stress = os.environ.get("FUZZ_STRESS") == "1"
    out = ["let h (x: int) = x + 1",
           "let k2 (x: int) (y: int) = (x - y) / 2 + 1", ""]
    for f in range(nfuncs):
        out.append("let f%d (a: int) (b: int) (c: int) =" % f)
        out.append(g.stress_body() if stress else g.body(rng.randint(2, 4)))
        out.append("")
    inputs = [(0, 0, 0), (1, 2, 3), (-2, 5, 1), (7, -1, 4)]
    for f in range(nfuncs):
        for (a, b, c) in inputs:
            out.append('printfn "f%d %d %d %d = %%d" (f%d (%d) (%d) (%d))' % (f, a, b, c, f, a, b, c))
    out.append("")
    return "\n".join(out)


def result_lines(text):
    return [l for l in text.splitlines() if (l.startswith("f") and " = " in l) or l == "side"]


def main():
    fsc, work = sys.argv[1], sys.argv[2]
    rounds = int(sys.argv[3]) if len(sys.argv) > 3 else 10
    nf = int(sys.argv[4]) if len(sys.argv) > 4 else 20
    seed = int(sys.argv[5]) if len(sys.argv) > 5 else 1
    os.makedirs(work, exist_ok=True)
    tmp = os.path.join(work, "tmp")
    os.makedirs(tmp, exist_ok=True)
    env = dict(os.environ, TMPDIR=tmp)
    for rd in range(rounds):
        rng = random.Random(seed * 100003 + rd)
        src = program(rng, nf)
        path = os.path.join(work, "fz_%d_%d.fsx" % (seed, rd))
        open(path, "w").write(src)
        ref = subprocess.run(["dotnet", "fsi", path], capture_output=True, text=True, env=env, timeout=300)
        if ref.returncode != 0:
            print("round %d: fsi rejected program (generator bug), skipping:\n%s" % (rd, ref.stderr[-400:]))
            continue
        got = subprocess.run(["dotnet", fsc, path], capture_output=True, text=True, env=env, timeout=300)
        a, b = result_lines(ref.stdout), result_lines(got.stdout)
        if got.returncode != 0 or a != b:
            print("MISMATCH round %d (rc=%d): %s" % (rd, got.returncode, path))
            for x, y in zip(a, b):
                if x != y:
                    print("  fsi: %s\n  fsc: %s" % (x, y))
                    break
            if len(a) != len(b):
                print("  fsi lines=%d fsc lines=%d; fsc stderr tail:\n%s" % (len(a), len(b), got.stderr[-600:]))
            sys.exit(1)
        os.remove(path)
        print("round %d ok (%d results)" % (rd, len(a)), flush=True)


if __name__ == "__main__":
    main()
