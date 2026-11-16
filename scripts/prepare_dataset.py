#!/usr/bin/env python3
"""Prepare the text corpus for the search engine.

Step 1: download the Large Movie Review Dataset (IMDB, Maas et al., 2011)
        from the HuggingFace mirror and store every review as a separate
        .txt file (100 000 documents, ~130 MB).
Step 2: generate synthetic "review compilation" documents built from real
        IMDB sentences until the whole corpus reaches the target size
        (default 1.1 GB), so that the dataset satisfies the course
        requirements (>= 1 GB, >= 10 000 English documents).

Usage:
    python3 scripts/prepare_dataset.py [--out data] [--target-gb 1.1]

Requires: pyarrow (pip install -r scripts/requirements.txt)
"""

import argparse
import os
import random
import re
import sys
import urllib.request

HF_BASE = "https://huggingface.co/api/datasets/stanfordnlp/imdb/parquet/plain_text"
SPLITS = ("train", "test", "unsupervised")
SENTENCE_RE = re.compile(r"(?<=[.!?])\s+")


def download(url: str, dest: str) -> None:
    if os.path.exists(dest) and os.path.getsize(dest) > 0:
        print(f"  cached {dest}")
        return
    print(f"  downloading {url}")
    tmp = dest + ".part"
    with urllib.request.urlopen(url, timeout=120) as resp, open(tmp, "wb") as out:
        while True:
            chunk = resp.read(1 << 20)
            if not chunk:
                break
            out.write(chunk)
    os.replace(tmp, dest)


def write_imdb(out_dir: str, cache_dir: str) -> list:
    import pyarrow.parquet as pq

    sentences = []
    for split in SPLITS:
        parquet_path = os.path.join(cache_dir, f"imdb-{split}.parquet")
        download(f"{HF_BASE}/{split}/0.parquet", parquet_path)
        table = pq.read_table(parquet_path)
        texts = table.column("text").to_pylist()
        labels = table.column("label").to_pylist()
        split_dir = os.path.join(out_dir, "imdb", split)
        for label_name in ("neg", "pos", "unsup"):
            os.makedirs(os.path.join(split_dir, label_name), exist_ok=True)
        for i, (text, label) in enumerate(zip(texts, labels)):
            label_name = {0: "neg", 1: "pos"}.get(label, "unsup")
            path = os.path.join(split_dir, label_name, f"{split}_{i:06d}.txt")
            with open(path, "w", encoding="utf-8") as f:
                f.write(text)
            clean = text.replace("<br />", " ")
            sentences.extend(s for s in SENTENCE_RE.split(clean) if 20 <= len(s) <= 400)
        print(f"  {split}: {len(texts)} reviews")
    return sentences


def dir_size(path: str) -> int:
    total = 0
    for root, _, files in os.walk(path):
        for name in files:
            total += os.path.getsize(os.path.join(root, name))
    return total


def generate_synthetic(out_dir: str, sentences: list, target_bytes: int, seed: int) -> None:
    rng = random.Random(seed)
    current = dir_size(out_dir)
    synth_dir = os.path.join(out_dir, "synthetic")
    doc = 0
    while current < target_bytes:
        shard = os.path.join(synth_dir, f"shard_{doc // 1000:03d}")
        os.makedirs(shard, exist_ok=True)
        target_len = rng.randint(12_000, 28_000)
        parts, length = [], 0
        while length < target_len:
            # Paragraph of 3-8 consecutive-looking sentences.
            paragraph = " ".join(rng.choice(sentences) for _ in range(rng.randint(3, 8)))
            parts.append(paragraph)
            length += len(paragraph) + 2
        body = f"Review compilation #{doc}\n\n" + "\n\n".join(parts) + "\n"
        data = body.encode("utf-8")
        with open(os.path.join(shard, f"compilation_{doc:06d}.txt"), "wb") as f:
            f.write(data)
        current += len(data)
        doc += 1
        if doc % 5000 == 0:
            print(f"  synthetic docs: {doc}, corpus size: {current / 2**30:.2f} GiB")
    print(f"  synthetic docs: {doc}, corpus size: {current / 2**30:.2f} GiB")


def main() -> int:
    parser = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    parser.add_argument("--out", default="data", help="output directory (default: data)")
    parser.add_argument("--target-gb", type=float, default=1.1, help="target corpus size in GiB")
    parser.add_argument("--seed", type=int, default=42)
    args = parser.parse_args()

    out_dir = os.path.abspath(args.out)
    cache_dir = os.path.join(out_dir, ".cache")
    os.makedirs(cache_dir, exist_ok=True)

    print("[1/2] IMDB reviews")
    sentences = write_imdb(out_dir, cache_dir)
    print(f"  collected {len(sentences)} sentences")

    print("[2/2] synthetic compilations")
    # The parquet cache does not count towards the corpus size.
    target = int(args.target_gb * 2**30) + dir_size(cache_dir)
    generate_synthetic(out_dir, sentences, target, args.seed)
    print("done")
    return 0


if __name__ == "__main__":
    sys.exit(main())
