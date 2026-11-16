#!/usr/bin/env python3
"""Checks search results against an independent reference implementation.

The reference is a brute-force BM25 written from scratch in Python: it scans
every document of the corpus, tokenizes it with the same rules as the server
(ASCII letters/digits, lower case, apostrophes inside words dropped, same stop
words, tokens of 2..64 characters) and ranks documents with the same formula
(k1 = 1.2, b = 0.75, ties by document id). The server's top-k for each test
query must equal the reference top-k.

Usage:
    python3 bench/check_queries.py --data data --url http://localhost:8080 \
        --out bench/results/test_queries.md
"""

import argparse
import json
import math
import multiprocessing as mp
import os
import re
import urllib.request

STOP_WORDS = {
    "a", "an", "and", "are", "as", "at", "be", "been", "but", "by", "br", "for", "from",
    "had", "has", "have", "he", "her", "his", "i", "if", "in", "into", "is", "it", "its",
    "me", "my", "of", "on", "or", "our", "she", "so", "than", "that", "the", "their",
    "them", "then", "there", "these", "they", "this", "to", "was", "we", "were", "what",
    "when", "which", "who", "will", "with", "you", "your", "s", "t", "do", "does", "did",
    "not", "no", "all", "can", "just", "about", "would", "out", "up", "one",
}
TOKEN_RE = re.compile(r"[A-Za-z0-9]+(?:'[A-Za-z][A-Za-z0-9]*)*")
K1, B = 1.2, 0.75

QUERIES = [
    "space alien invasion",
    "zombie comedy",
    "haunted house",
    "detective murder mystery",
    "shark",
    "kung fu",
    "orson welles",
    "titanic iceberg",
    "xyzzyqwerty",  # no results expected
]


def tokens(text):
    for raw in TOKEN_RE.findall(text):
        t = raw.replace("'", "").lower()
        if 1 < len(t) <= 64 and t not in STOP_WORDS:
            yield t


def scan(args):
    root, paths, terms = args
    out = []
    for doc_id, rel in paths:
        with open(os.path.join(root, rel), encoding="utf-8", errors="replace") as f:
            length, tf = 0, {}
            for t in tokens(f.read()):
                length += 1
                if t in terms:
                    tf[t] = tf.get(t, 0) + 1
        out.append((doc_id, length, tf))
    return out


def list_docs(root):
    result = []
    for dirpath, dirnames, filenames in os.walk(root):
        dirnames[:] = [d for d in dirnames if not d.startswith(".")]
        for name in filenames:
            if name.endswith(".txt") and not name.startswith("."):
                result.append(os.path.relpath(os.path.join(dirpath, name), root).replace(os.sep, "/"))
    return sorted(result)


def query_terms(q):
    seen = []
    for t in tokens(q):
        if t not in seen:
            seen.append(t)
    return seen


def main():
    p = argparse.ArgumentParser()
    p.add_argument("--data", default="data")
    p.add_argument("--url", default="http://localhost:8080")
    p.add_argument("--top", type=int, default=5)
    p.add_argument("--out", default="bench/results/test_queries.md")
    args = p.parse_args()

    paths = list(enumerate(list_docs(args.data)))
    all_terms = {t for q in QUERIES for t in query_terms(q)}
    chunks = [(args.data, paths[i:i + 2000], all_terms) for i in range(0, len(paths), 2000)]
    with mp.Pool(max(1, (os.cpu_count() or 2) - 1)) as pool:
        docs = [d for part in pool.map(scan, chunks) for d in part]

    n = len(docs)
    lengths = {d: l for d, l, _ in docs}
    avg = sum(lengths.values()) / n
    df = {t: sum(1 for _, _, tf in docs if t in tf) for t in all_terms}
    names = dict(paths)

    rows, mismatches = [], 0
    for q in QUERIES:
        terms = query_terms(q)
        scores = {}
        for d, _, tf in docs:
            s = 0.0
            for t in terms:
                f = tf.get(t, 0)
                if f:
                    idf = math.log(1 + (n - df[t] + 0.5) / (df[t] + 0.5))
                    norm = K1 * (1 - B + B * lengths[d] / avg)
                    s += idf * (f * (K1 + 1)) / (f + norm)
            if s > 0:
                scores[d] = s
        expected = [names[d] for d, _ in sorted(scores.items(), key=lambda kv: (-kv[1], kv[0]))[:args.top]]

        req = urllib.request.Request(f"{args.url}/api/search", method="POST",
                                     data=json.dumps({"query": q, "mode": "keyword", "top_k": args.top}).encode(),
                                     headers={"Content-Type": "application/json"})
        with urllib.request.urlopen(req) as resp:
            actual = [r["doc_id"] for r in json.loads(resp.read())["results"]]
        ok = expected == actual
        mismatches += not ok
        rows.append((q, len(scores), expected, actual, ok))
        print(f"{'OK  ' if ok else 'DIFF'} {q!r}: matches={len(scores)} top={actual[:2]}")

    with open(args.out, "w") as f:
        f.write(f"Корпус: {n} документів; еталон — незалежний BM25 на Python; top-{args.top}.\n\n")
        f.write("| Запит | Документів зі збігом (еталон) | Очікуваний top-3 (еталон) | Фактичний top-3 (сервер) | Збіг top-5 |\n")
        f.write("|---|---|---|---|---|\n")
        for q, matches, exp, act, ok in rows:
            short = lambda xs: "<br>".join(x.split("/")[-1] for x in xs[:3]) or "—"
            f.write(f"| {q} | {matches} | {short(exp)} | {short(act)} | {'так' if ok else 'ні'} |\n")
    print(f"mismatches: {mismatches}")


if __name__ == "__main__":
    main()
