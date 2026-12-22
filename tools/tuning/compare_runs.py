#!/usr/bin/env python3
"""Compare two AgentTuner measure outputs and emit CSV + charts.

Usage: python3 compare_runs.py <baseline.txt> <optimized.txt> <outdir>
Expects the tuner's `measure` stdout (lines like:
    name@speed  score=  2.053  rise=2.32s  over= 0.00°  settle=2.67s  ss= 0.27° ...).
Outputs:
    <outdir>/compare.csv          per-trial scores, deltas, and raw metrics
    <outdir>/score_bars.png       grouped bar chart of per-trial scores
    <outdir>/steady_err.png       per-trial steady-state error comparison
    <outdir>/summary.txt          TOTAL + worst regressions/improvements
"""
import re
import sys
import csv
import os

METRIC_RE = re.compile(
    r"(?P<trial>[\w-]+@\d+)\s+score=\s*(?P<score>[\d.]+)\s+"
    r"rise=\s*(?P<rise>[^\s]+)\s+over=\s*(?P<over>[\d.]+)°\s+"
    r"settle=\s*(?P<settle>[^\s]+)\s+ss=\s*(?P<ss>[\d.]+)°\s+"
    r"ring=\s*(?P<ring>[\d.]+)°\s+G=\s*(?P<g>[\d.]+)")


GATE_RE = re.compile(
    r"(?P<trial>[\w-]+@\d+)\s+score=\s*(?P<score>[\d.]+)\s+gate=")


def parse(path):
    d = {}
    with open(path) as f:
        for line in f:
            m = METRIC_RE.search(line) or GATE_RE.search(line)
            if m:
                trial = m.group("trial")
                # keep the LAST occurrence (measure prints each trial once,
                # but autotune logs echo earlier runs)
                d[trial] = m.groupdict()
    return d


def num(s):
    s = s.rstrip("s")
    if s in ("∞", "inf", "Inf"):
        return float("inf")
    return float(s)


def main():
    base_path, opt_path, outdir = sys.argv[1], sys.argv[2], sys.argv[3]
    os.makedirs(outdir, exist_ok=True)
    base, opt = parse(base_path), parse(opt_path)

    trials = sorted(set(base) & set(opt),
                    key=lambda t: (t.split("@")[0], int(t.split("@")[1])))

    rows = []
    for t in trials:
        b, o = base[t], opt[t]
        def gv(d, k):
            return num(d[k]) if k in d and d[k] else float("nan")
        rows.append({
            "trial": t,
            "score_base": float(b["score"]), "score_opt": float(o["score"]),
            "score_delta": float(o["score"]) - float(b["score"]),
            "ss_base": gv(b, "ss"), "ss_opt": gv(o, "ss"),
            "over_base": gv(b, "over"), "over_opt": gv(o, "over"),
            "ring_base": gv(b, "ring"), "ring_opt": gv(o, "ring"),
            "g_base": gv(b, "g"), "g_opt": gv(o, "g"),
            "rise_base": gv(b, "rise"), "rise_opt": gv(o, "rise"),
        })

    with open(os.path.join(outdir, "compare.csv"), "w", newline="") as f:
        w = csv.DictWriter(f, fieldnames=list(rows[0].keys()))
        w.writeheader()
        w.writerows(rows)

    # summary
    tot_b = sum(r["score_base"] for r in rows)
    tot_o = sum(r["score_opt"] for r in rows)
    div = [r["trial"] for r in rows if r["score_opt"] >= 999 or r["score_base"] >= 999]
    with open(os.path.join(outdir, "summary.txt"), "w") as f:
        f.write(f"baseline TOTAL = {tot_b:.3f}\noptimized TOTAL = {tot_o:.3f}\n"
                f"delta = {tot_o - tot_b:+.3f}\ntrials = {len(rows)}\n"
                f"diverged trials = {div}\n\n")
        f.write("improvements (score delta < -0.05):\n")
        for r in sorted(rows, key=lambda r: r["score_delta"]):
            if r["score_delta"] < -0.05:
                f.write(f"  {r['trial']:20} {r['score_base']:8.3f} -> {r['score_opt']:8.3f} "
                        f"({r['score_delta']:+.3f})\n")
        f.write("\nregressions (score delta > +0.05):\n")
        for r in sorted(rows, key=lambda r: -r["score_delta"]):
            if r["score_delta"] > 0.05:
                f.write(f"  {r['trial']:20} {r['score_base']:8.3f} -> {r['score_opt']:8.3f} "
                        f"({r['score_delta']:+.3f})\n")

    # charts
    try:
        import matplotlib
        matplotlib.use("Agg")
        import matplotlib.pyplot as plt
        import numpy as np

        labels = [r["trial"] for r in rows]
        sb = [r["score_base"] for r in rows]
        so = [r["score_opt"] for r in rows]
        x = np.arange(len(trials))
        fig, ax = plt.subplots(figsize=(max(10, len(trials) * 0.45), 5))
        ax.bar(x - 0.2, sb, 0.4, label="baseline", color="#888")
        ax.bar(x + 0.2, so, 0.4, label="optimized", color="#2a7")
        ax.set_xticks(x)
        ax.set_xticklabels(labels, rotation=90, fontsize=7)
        ax.set_ylabel("score (lower = better)")
        ax.set_title(f"AgentTuner per-trial scores  (TOTAL {tot_b:.1f} -> {tot_o:.1f})")
        ax.legend()
        fig.tight_layout()
        fig.savefig(os.path.join(outdir, "score_bars.png"), dpi=130)
        plt.close(fig)

        fig, ax = plt.subplots(figsize=(max(10, len(trials) * 0.45), 5))
        ssb = [min(r["ss_base"], 30) if r["ss_base"] == r["ss_base"] else 0 for r in rows]
        sso = [min(r["ss_opt"], 30) if r["ss_opt"] == r["ss_opt"] else 0 for r in rows]
        ax.bar(x - 0.2, ssb, 0.4, label="baseline ss", color="#888")
        ax.bar(x + 0.2, sso, 0.4, label="optimized ss", color="#2a7")
        ax.set_xticks(x)
        ax.set_xticklabels(labels, rotation=90, fontsize=7)
        ax.set_ylabel("steady-state error (deg, clamped 30)")
        ax.set_title("Steady-state tracking error")
        ax.legend()
        fig.tight_layout()
        fig.savefig(os.path.join(outdir, "steady_err.png"), dpi=130)
        plt.close(fig)
        print("charts written")
    except ImportError:
        print("matplotlib unavailable, skipping charts")

    print(f"baseline TOTAL = {tot_b:.3f}\noptimized TOTAL = {tot_o:.3f}\ndelta = {tot_o - tot_b:+.3f}")


if __name__ == "__main__":
    main()
