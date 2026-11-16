#!/bin/sh
# Runs the whole benchmark suite. Prerequisites:
#   * docker compose up (server on :8080 with Ollama)
#   * optionally a native Release server on :8090 for the native index runs:
#       DATA_DIR=./data AUTO_INDEX=false SERVER_URLS=http://127.0.0.1:8090 \
#         dotnet server/bin/Release/net10.0/SearchServer.dll
set -e
cd "$(dirname "$0")/.."
OUT=bench/results
mkdir -p "$OUT"

if curl -sf http://127.0.0.1:8090/api/health >/dev/null; then
  python3 bench/bench_index.py --url http://127.0.0.1:8090 --threads 1,2,4,6,8,10,12,16 \
    --segments 1,64 --repeats 3 --label native --out "$OUT/index_native.csv"
fi

python3 bench/bench_index.py --url http://localhost:8080 --threads 1,2,4,8,10,16 \
  --segments 64 --repeats 3 --label docker --out "$OUT/index_docker.csv"

python3 bench/bench_throughput.py --url http://localhost:8080 --clients 1,2,4,8,16,32,64 \
  --duration 10 --mode keyword --label docker --out "$OUT/throughput_docker.csv"

python3 bench/bench_throughput.py --url http://localhost:8080 --clients 1,2,4,8 \
  --duration 30 --warmup 5 --mode expanded --label docker --out "$OUT/throughput_expanded.csv"
