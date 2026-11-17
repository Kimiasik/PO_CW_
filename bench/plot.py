#!/usr/bin/env python3
"""Builds charts and a summary table from bench/results/*.csv.

Usage: .venv/bin/python bench/plot.py [--results bench/results] [--out docs/img]
Requires matplotlib (pip install -r scripts/requirements.txt).
"""

import argparse
import csv
import os
import statistics
from collections import defaultdict

import matplotlib

matplotlib.use("Agg")
import matplotlib.pyplot as plt  # noqa: E402

# Categorical slots 1-3 of the reference palette (validated all-pairs), gray for references.
BLUE, ORANGE, AQUA, VIOLET = "#2a78d6", "#eb6834", "#1baf7a", "#6250d6"
GRAY, INK, MUTED, GRID = "#8a8985", "#0b0b0b", "#52514e", "#e6e5e1"

plt.rcParams.update({
    "figure.dpi": 150,
    "savefig.dpi": 200,
    "font.size": 10,
    "axes.edgecolor": GRID,
    "axes.labelcolor": MUTED,
    "axes.titlecolor": INK,
    "axes.titlesize": 11,
    "axes.titleweight": "bold",
    "axes.grid": True,
    "grid.color": GRID,
    "grid.linewidth": 0.8,
    "xtick.color": MUTED,
    "ytick.color": MUTED,
    "legend.frameon": False,
    "lines.linewidth": 2,
    "lines.markersize": 6,
    "axes.spines.top": False,
    "axes.spines.right": False,
})


def read_csv(path):
    if not os.path.exists(path):
        return []
    with open(path, newline="") as f:
        return list(csv.DictReader(f))


def index_series(rows, segments):
    """threads -> (median, min, max, phases medians)."""
    by_threads = defaultdict(list)
    for r in rows:
        if int(r["segments"]) == segments:
            by_threads[int(r["threads"])].append(r)
    result = {}
    for t, rs in sorted(by_threads.items()):
        times = [int(r["time_ms"]) for r in rs]
        result[t] = {
            "median": statistics.median(times),
            "min": min(times),
            "max": max(times),
            "list": statistics.median(int(r["list_files_ms"]) for r in rs),
            "indexing": statistics.median(int(r["indexing_ms"]) for r in rs),
            "freeze": statistics.median(int(r["freeze_ms"]) for r in rs),
        }
    return result


def plot_time(series, out):
    fig, ax = plt.subplots(figsize=(7, 4.2))
    for label, data, color, marker in series:
        if not data:
            continue
        xs = list(data)
        ys = [data[t]["median"] / 1000 for t in xs]
        err = [[(data[t]["median"] - data[t]["min"]) / 1000 for t in xs],
               [(data[t]["max"] - data[t]["median"]) / 1000 for t in xs]]
        ax.errorbar(xs, ys, yerr=err, color=color, marker=marker, capsize=3, label=label)
        ax.annotate(f"{ys[-1]:.1f} с", (xs[-1], ys[-1]), textcoords="offset points", xytext=(6, 0),
                    va="center", color=MUTED, fontsize=9)
    ax.set_xlabel("Кількість потоків p")
    ax.set_ylabel("Час побудови T(p), с")
    ax.set_title("Час побудови індексу залежно від кількості потоків")
    ax.set_ylim(bottom=0)
    ax.set_xticks(sorted({t for _, d, _, _ in series for t in d}))
    ax.legend(loc="upper right")
    fig.tight_layout()
    fig.savefig(out)
    plt.close(fig)


def plot_speedup(series, out):
    fig, (ax1, ax2) = plt.subplots(1, 2, figsize=(10, 4.2))
    max_t = max(t for _, d, _, _ in series for t in d)
    ax1.plot([1, max_t], [1, max_t], color=GRAY, linestyle="--", linewidth=1.2, label="ідеальне S(p) = p")
    top_speedup = 1.0
    for label, data, color, marker in series:
        if not data or 1 not in data:
            continue
        xs = list(data)
        t1 = data[1]["median"]
        s = [t1 / data[t]["median"] for t in xs]
        e = [s[i] / xs[i] for i in range(len(xs))]
        ax1.plot(xs, s, color=color, marker=marker, label=label)
        best = max(range(len(s)), key=lambda i: s[i])
        top_speedup = max(top_speedup, s[best])
        ax2.plot(xs, e, color=color, marker=marker, label=label)
    ax1.set_xlabel("Кількість потоків p")
    ax1.set_ylabel("Прискорення S(p) = T(1) / T(p)")
    ax1.set_title("Прискорення")
    ax1.set_ylim(0, max(4.0, top_speedup * 1.6))  # the ideal line is clipped, real curves stay readable
    ax1.legend(loc="upper left", fontsize=9)
    ax2.set_xlabel("Кількість потоків p")
    ax2.set_ylabel("Ефективність E(p) = S(p) / p")
    ax2.set_title("Ефективність")
    ax2.set_ylim(0, 1.1)
    ax2.legend(loc="upper right", fontsize=9)
    fig.tight_layout()
    fig.savefig(out)
    plt.close(fig)


def plot_phases(data, title, out):
    xs = list(data)
    labels = [str(t) for t in xs]
    lists = [data[t]["list"] / 1000 for t in xs]
    idx = [data[t]["indexing"] / 1000 for t in xs]
    frz = [data[t]["freeze"] / 1000 for t in xs]
    fig, ax = plt.subplots(figsize=(7, 4.2))
    ax.bar(labels, lists, color=ORANGE, label="перелік файлів", edgecolor="white", linewidth=1)
    ax.bar(labels, idx, bottom=lists, color=BLUE, label="читання + токенізація + вставка",
           edgecolor="white", linewidth=1)
    bottoms = [a + b for a, b in zip(lists, idx)]
    ax.bar(labels, frz, bottom=bottoms, color=AQUA, label="freeze (сортування постингів)",
           edgecolor="white", linewidth=1)
    ax.set_xlabel("Кількість потоків p")
    ax.set_ylabel("Час, с (медіана)")
    ax.set_title(title)
    ax.legend(loc="upper right")
    ax.grid(axis="x", visible=False)
    fig.tight_layout()
    fig.savefig(out)
    plt.close(fig)


def plot_throughput(rows, out):
    rows = sorted(rows, key=lambda r: int(r["clients"]))
    xs = [int(r["clients"]) for r in rows]
    fig, (ax1, ax2) = plt.subplots(1, 2, figsize=(10, 4.2))
    rps = [float(r["rps"]) for r in rows]
    ax1.plot(xs, rps, color=BLUE, marker="o")
    for x, y in zip(xs, rps):
        ax1.annotate(f"{y:.0f}", (x, y), textcoords="offset points", xytext=(0, 7), ha="center",
                     color=MUTED, fontsize=8)
    ax1.set_xscale("log", base=2)
    ax1.set_xticks(xs, [str(x) for x in xs])
    ax1.set_xlabel("Кількість одночасних клієнтів K")
    ax1.set_ylabel("Пропускна здатність, запитів/с")
    ax1.set_title("Throughput (mode = keyword)")
    ax1.set_ylim(0, max(rps) * 1.15)
    for key, color, marker, label in (("p50_ms", BLUE, "o", "p50"), ("p95_ms", ORANGE, "s", "p95"),
                                      ("p99_ms", AQUA, "^", "p99")):
        ax2.plot(xs, [float(r[key]) for r in rows], color=color, marker=marker, label=label)
    ax2.set_xscale("log", base=2)
    ax2.set_xticks(xs, [str(x) for x in xs])
    ax2.set_xlabel("Кількість одночасних клієнтів K")
    ax2.set_ylabel("Затримка, мс")
    ax2.set_title("Затримка запиту")
    ax2.set_ylim(bottom=0)
    ax2.legend(loc="upper left")
    fig.tight_layout()
    fig.savefig(out)
    plt.close(fig)


def plot_expanded(rows, out):
    rows = sorted(rows, key=lambda r: int(r["clients"]))
    xs = [int(r["clients"]) for r in rows]
    fig, (ax1, ax2) = plt.subplots(1, 2, figsize=(10, 4.2))
    rps = [float(r["rps"]) for r in rows]
    ax1.plot(xs, rps, color=ORANGE, marker="s")
    for x, y in zip(xs, rps):
        ax1.annotate(f"{y:.2f}", (x, y), textcoords="offset points", xytext=(0, 7), ha="center",
                     color=MUTED, fontsize=8)
    ax1.set_xticks(xs)
    ax1.set_xlabel("Кількість одночасних клієнтів K")
    ax1.set_ylabel("Пропускна здатність, запитів/с")
    ax1.set_title("Throughput (mode = expanded, LLM)")
    ax1.set_ylim(0, max(rps) * 1.4 if rps else 1)
    ax2.plot(xs, [float(r["p50_ms"]) / 1000 for r in rows], color=BLUE, marker="o", label="p50")
    ax2.plot(xs, [float(r["p95_ms"]) / 1000 for r in rows], color=ORANGE, marker="s", label="p95")
    ax2.set_xticks(xs)
    ax2.set_xlabel("Кількість одночасних клієнтів K")
    ax2.set_ylabel("Затримка, с")
    ax2.set_title("Затримка (черга до Ollama)")
    ax2.set_ylim(bottom=0)
    ax2.legend(loc="upper left")
    fig.tight_layout()
    fig.savefig(out)
    plt.close(fig)


def summary_table(name, data):
    if not data or 1 not in data:
        return ""
    t1 = data[1]["median"]
    lines = [f"### {name}", "",
             "| p | T(p), мс (медіана) | min | max | S(p) | E(p) | e (Карп–Флетт) |",
             "|---|---|---|---|---|---|---|"]
    for p, d in data.items():
        s = t1 / d["median"]
        e = s / p
        kf = "—" if p == 1 else f"{((1 / s) - (1 / p)) / (1 - 1 / p):.3f}"
        lines.append(f"| {p} | {d['median']:.0f} | {d['min']} | {d['max']} | {s:.2f} | {e:.2f} | {kf} |")
    return "\n".join(lines) + "\n"


def main():
    p = argparse.ArgumentParser()
    p.add_argument("--results", default="bench/results")
    p.add_argument("--out", default="docs/img")
    args = p.parse_args()
    os.makedirs(args.out, exist_ok=True)

    native = read_csv(os.path.join(args.results, "index_native.csv"))
    docker = read_csv(os.path.join(args.results, "index_docker.csv"))
    volume = read_csv(os.path.join(args.results, "index_docker_volume.csv"))
    n64, n1, d64 = index_series(native, 64), index_series(native, 1), index_series(docker, 64)
    dv = index_series(volume, 64)

    series = [("нативно, 64 сегменти", n64, BLUE, "o"),
              ("нативно, 1 сегмент (глобальний замок)", n1, ORANGE, "s"),
              ("Docker, bind mount з хоста", d64, AQUA, "^"),
              ("Docker, датасет у томі VM", dv, VIOLET, "D")]
    series = [s for s in series if s[1]]
    if series:
        plot_time(series, os.path.join(args.out, "index_time.png"))
        plot_speedup(series, os.path.join(args.out, "index_speedup.png"))
    if n64:
        plot_phases(n64, "Фази побудови індексу (нативно, 64 сегменти)", os.path.join(args.out, "index_phases.png"))
    if d64:
        plot_phases(d64, "Фази побудови індексу (Docker, bind mount)", os.path.join(args.out, "index_phases_docker.png"))
    if dv:
        plot_phases(dv, "Фази побудови індексу (Docker, том у VM)", os.path.join(args.out, "index_phases_volume.png"))

    thr = read_csv(os.path.join(args.results, "throughput_docker.csv"))
    if thr:
        plot_throughput(thr, os.path.join(args.out, "throughput.png"))
    exp = read_csv(os.path.join(args.results, "throughput_expanded.csv"))
    if exp:
        plot_expanded(exp, os.path.join(args.out, "throughput_expanded.png"))

    with open(os.path.join(args.results, "summary.md"), "w") as f:
        for name, data in (("Нативно, 64 сегменти", n64), ("Нативно, 1 сегмент", n1), ("Docker, bind mount, 64 сегменти", d64),
                           ("Docker, том у VM, 64 сегменти", dv)):
            f.write(summary_table(name, data) + "\n")
        if thr:
            f.write("### Throughput (keyword, Docker)\n\n| K | запитів/с | p50, мс | p95, мс | p99, мс | помилок |\n|---|---|---|---|---|---|\n")
            for r in sorted(thr, key=lambda r: int(r["clients"])):
                f.write(f"| {r['clients']} | {r['rps']} | {r['p50_ms']} | {r['p95_ms']} | {r['p99_ms']} | {r['errors']} |\n")
        if exp:
            f.write("\n### Throughput (expanded, Docker)\n\n| K | запитів/с | p50, мс | p95, мс | помилок |\n|---|---|---|---|---|\n")
            for r in sorted(exp, key=lambda r: int(r["clients"])):
                f.write(f"| {r['clients']} | {r['rps']} | {r['p50_ms']} | {r['p95_ms']} | {r['errors']} |\n")
    print(open(os.path.join(args.results, "summary.md")).read())


if __name__ == "__main__":
    main()
