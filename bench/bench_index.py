#!/usr/bin/env python3
"""Index build time vs number of threads.

For every (segments, threads) pair: one warm-up build (not recorded), then
--repeats measured builds via POST /api/index. Results are appended to a CSV.

Usage:
    python3 bench/bench_index.py --url http://localhost:8080 \
        --threads 1,2,4,6,8,10,12,16 --segments 1,64 --repeats 3 \
        --label docker --out bench/results/index_docker.csv
"""

import argparse
import csv
import json
import os
import platform
import statistics
import time
import urllib.request


def post(url: str, body: dict) -> dict:
    req = urllib.request.Request(url, data=json.dumps(body).encode(), method="POST",
                                 headers={"Content-Type": "application/json"})
    with urllib.request.urlopen(req, timeout=3600) as resp:
        return json.loads(resp.read())


def main() -> None:
    p = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    p.add_argument("--url", default="http://localhost:8080")
    p.add_argument("--threads", default="1,2,4,6,8,10,12,16")
    p.add_argument("--segments", default="64")
    p.add_argument("--repeats", type=int, default=3)
    p.add_argument("--label", default="run")
    p.add_argument("--out", default="bench/results/index.csv")
    args = p.parse_args()

    threads = [int(x) for x in args.threads.split(",")]
    segments = [int(x) for x in args.segments.split(",")]
    os.makedirs(os.path.dirname(args.out) or ".", exist_ok=True)
    new_file = not os.path.exists(args.out)

    with open(args.out, "a", newline="") as f:
        writer = csv.writer(f)
        if new_file:
            writer.writerow(["label", "segments", "threads", "repeat", "time_ms",
                             "list_files_ms", "indexing_ms", "freeze_ms", "documents"])
        print(f"host: {platform.platform()}, cpus: {os.cpu_count()}")
        for seg in segments:
            for t in threads:
                post(f"{args.url}/api/index", {"threads": t, "segments": seg})  # warm-up
                times = []
                for r in range(args.repeats):
                    res = post(f"{args.url}/api/index", {"threads": t, "segments": seg})
                    ph = res["phases_ms"]
                    writer.writerow([args.label, seg, t, r, res["time_ms"], ph["list_files"],
                                     ph["indexing"], ph["freeze"], res["documents_indexed"]])
                    f.flush()
                    times.append(res["time_ms"])
                print(f"segments={seg:5d} threads={t:3d}  median={statistics.median(times):8.0f} ms  "
                      f"min={min(times)} max={max(times)}", flush=True)
                time.sleep(1)


if __name__ == "__main__":
    main()
