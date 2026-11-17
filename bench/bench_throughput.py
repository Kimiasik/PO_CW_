#!/usr/bin/env python3
"""Search throughput (requests/s) vs number of concurrent clients.

Every client is a separate OS process (so the Python GIL does not limit the
load generator) with one keep-alive HTTP connection that sends POST
/api/search in a closed loop for --duration seconds, cycling through a fixed
list of queries. Latencies of all requests are collected to compute p50/p95/p99.

Usage:
    python3 bench/bench_throughput.py --url http://localhost:8080 \
        --clients 1,2,4,8,16,32,64 --duration 10 --mode keyword \
        --label docker --out bench/results/throughput_docker.csv
"""

import argparse
import csv
import http.client
import json
import multiprocessing as mp
import os
import statistics
import time
import urllib.parse

QUERIES = [
    "space alien invasion", "zombie comedy", "haunted house horror", "romantic wedding",
    "detective murder mystery", "western cowboy desert", "robot future war", "musical dance",
    "world war soldier", "shark ocean", "high school teacher", "dragon castle king",
    "vampire love story", "car chase action", "animated family film", "boxing champion",
    "time travel paradox", "serial killer thriller", "pirate treasure island", "superhero villain",
    "best acting performance", "terrible script boring", "special effects budget", "funny dialogue",
    "beautiful cinematography", "documentary history", "christmas holiday", "prison escape",
    "alien abduction", "ghost story", "martial arts kung fu", "spy secret agent",
    "nuclear disaster", "jungle adventure", "courtroom drama lawyer", "baseball team",
    "mafia gangster", "space station astronaut", "werewolf full moon", "submarine navy",
]


def client(args):
    url, mode, top_k, deadline, offset = args
    parsed = urllib.parse.urlparse(url)
    conn = http.client.HTTPConnection(parsed.hostname, parsed.port or 80, timeout=120)
    latencies, errors, i = [], 0, offset
    headers = {"Content-Type": "application/json"}
    # Deadlines are wall-clock (time.time) because they cross process boundaries:
    # perf_counter() on macOS/Python 3.9 counts from the start of each process.
    while time.time() < deadline:
        body = json.dumps({"query": QUERIES[i % len(QUERIES)], "mode": mode, "top_k": top_k})
        i += 1
        start = time.perf_counter()
        try:
            conn.request("POST", "/api/search", body, headers)
            resp = conn.getresponse()
            resp.read()
            if resp.status == 200:
                latencies.append((time.perf_counter() - start) * 1000)
            else:
                errors += 1
        except (OSError, http.client.HTTPException):
            errors += 1
            conn.close()
            conn = http.client.HTTPConnection(parsed.hostname, parsed.port or 80, timeout=120)
    conn.close()
    return latencies, errors


def percentile(values, q):
    if not values:
        return 0.0
    values = sorted(values)
    k = min(len(values) - 1, max(0, round(q / 100 * (len(values) - 1))))
    return values[k]


def main() -> None:
    p = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    p.add_argument("--url", default="http://localhost:8080")
    p.add_argument("--clients", default="1,2,4,8,16,32,64")
    p.add_argument("--duration", type=float, default=10)
    p.add_argument("--warmup", type=float, default=2)
    p.add_argument("--mode", default="keyword", choices=["keyword", "expanded"])
    p.add_argument("--top-k", type=int, default=10)
    p.add_argument("--label", default="run")
    p.add_argument("--out", default="bench/results/throughput.csv")
    args = p.parse_args()

    os.makedirs(os.path.dirname(args.out) or ".", exist_ok=True)
    new_file = not os.path.exists(args.out)
    ctx = mp.get_context("spawn")

    with open(args.out, "a", newline="") as f:
        writer = csv.writer(f)
        if new_file:
            writer.writerow(["label", "mode", "clients", "duration_s", "requests", "errors",
                             "rps", "p50_ms", "p95_ms", "p99_ms", "mean_ms"])
        for n in [int(x) for x in args.clients.split(",")]:
            with ctx.Pool(n) as pool:
                # warm-up (results discarded), then the measured run
                deadline = time.time() + args.warmup
                pool.map(client, [(args.url, args.mode, args.top_k, deadline, i * 7) for i in range(n)])
                start = time.time()
                deadline = start + args.duration
                parts = pool.map(client, [(args.url, args.mode, args.top_k, deadline, i * 7) for i in range(n)])
                elapsed = time.time() - start
            lat = [x for part, _ in parts for x in part]
            errors = sum(e for _, e in parts)
            rps = len(lat) / elapsed
            row = [args.label, args.mode, n, round(elapsed, 2), len(lat), errors, round(rps, 1),
                   round(percentile(lat, 50), 2), round(percentile(lat, 95), 2), round(percentile(lat, 99), 2),
                   round(statistics.mean(lat), 2) if lat else 0]
            writer.writerow(row)
            f.flush()
            print(f"clients={n:3d}  rps={rps:8.1f}  p50={row[7]:7.2f} ms  p95={row[8]:7.2f} ms  "
                  f"p99={row[9]:7.2f} ms  errors={errors}", flush=True)


if __name__ == "__main__":
    main()
