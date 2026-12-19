#!/usr/bin/env python3
"""Differential RBT/FSI fuzzer for joins, short circuits and liveness.

Usage: fuzz_join.py WORKDIR [rounds] [funcs_per_round] [seed]
Set FUZZ_STRESS=1 for the register-pressure variant.  B_PIN_RBTC or RBTC
must name the pinned compiler.  Failing sources remain in WORKDIR.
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
            lines.append("    if %s then sideCount <- sideCount + 1" % self.cond(vs, 2))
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
    out = ["let mutable sideCount = 0",
           "let h (x: int) = x + 1",
           "let k2 (x: int) (y: int) = (x - y) / 2 + 1", ""]
    for f in range(nfuncs):
        out.append("let f%d (a: int) (b: int) (c: int) =" % f)
        out.append(g.stress_body() if stress else g.body(rng.randint(2, 4)))
        out.append("")
    inputs = [(0, 0, 0), (1, 2, 3), (-2, 5, 1), (7, -1, 4)]
    out.extend(["let main (index: int) =", "    sideCount <- 0", "    let value =", "        match index / 2 with"])
    for f in range(nfuncs):
        for j, (a, b, c) in enumerate(inputs):
            out.append("        | %d -> f%d (%d) (%d) (%d)" % (f * len(inputs) + j, f, a, b, c))
    out.extend(["        | _ -> 0", "    if index % 2 = 0 then value else sideCount"])
    for i in range(nfuncs * len(inputs) * 2):
        out.append('printfn "case %d = %%d" (main %d)' % (i, i))
    out.append("")
    return "\n".join(out)


def main():
    work = os.path.abspath(sys.argv[1])
    rounds = int(sys.argv[2]) if len(sys.argv) > 2 else 10
    nf = int(sys.argv[3]) if len(sys.argv) > 3 else 20
    seed = int(sys.argv[4]) if len(sys.argv) > 4 else 1
    if rounds < 1 or nf < 1:
        sys.exit("rounds and funcs_per_round must be positive")
    rbtc = os.environ.get("B_PIN_RBTC") or os.environ.get("RBTC")
    if not rbtc or not os.path.isabs(rbtc) or not os.access(rbtc, os.X_OK):
        sys.exit("B_PIN_RBTC or RBTC must identify an executable pinned RBT compiler")
    root = os.path.abspath(os.path.join(os.path.dirname(__file__), "../../.."))
    b = os.path.join(root, "tools/build/b")
    os.makedirs(work, exist_ok=True)
    tmp = os.path.join(work, "tmp")
    os.makedirs(tmp, exist_ok=True)
    env = dict(os.environ, TMPDIR=tmp)
    for rd in range(rounds):
        rng = random.Random(seed * 100003 + rd)
        src = program(rng, nf)
        path = os.path.join(work, "fz_%d_%d.fsx" % (seed, rd))
        open(path, "w").write(src)
        ref = subprocess.run([b, "slot", "--", "dotnet", "fsi", path], capture_output=True, text=True, env=env)
        if ref.returncode:
            sys.exit("round %d: fsi rejected %s:\n%s" % (rd, path, ref.stderr))
        expected = [line for line in ref.stdout.splitlines() if line.startswith("case ")]
        count = nf * 8
        if len(expected) != count:
            sys.exit("round %d: fsi produced %d of %d results: %s" % (rd, len(expected), count, path))
        for i, line in enumerate(expected):
            prefix = "case %d = " % i
            if not line.startswith(prefix):
                sys.exit("round %d: malformed FSI output: %s" % (rd, line))
            got = subprocess.run([b, "slot", "--", rbtc, "--run", "--arg", str(i), path],
                                 capture_output=True, text=True, env=env)
            results = [s[7:] for s in got.stdout.splitlines() if s.startswith("result ")]
            if got.returncode or results != [line[len(prefix):]]:
                sys.exit("MISMATCH round %d case %d: %s\nFSI: %s\nRBT stdout:\n%s\nRBT stderr:\n%s" %
                         (rd, i, path, line, got.stdout, got.stderr))
        os.remove(path)
        print("round %d ok (%d results)" % (rd, count), flush=True)


if __name__ == "__main__":
    main()
