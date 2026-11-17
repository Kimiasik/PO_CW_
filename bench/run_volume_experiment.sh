#!/bin/sh
# Experiment: is the Docker index build limited by the host bind mount?
# Copies the dataset into a Docker named volume (stored inside the Docker VM)
# and measures the build on a second server container that reads from it.
set -e
cd "$(dirname "$0")/.."
docker volume create po_cw_dataset >/dev/null
if [ -z "$(docker run --rm -v po_cw_dataset:/dst alpine:3.20 ls /dst)" ]; then
  docker run --rm -v po_cw_dataset:/dst -v "$PWD/data":/src:ro alpine:3.20 cp -a /src/. /dst/
fi
docker rm -f po_cw_volume_server >/dev/null 2>&1 || true
docker run -d --name po_cw_volume_server -p 8091:8080 -e AUTO_INDEX=false \
  -e OLLAMA_URL=http://127.0.0.1:9 -v po_cw_dataset:/data:ro po_cw-search-server >/dev/null
sleep 3
python3 bench/bench_index.py --url http://localhost:8091 --threads 1,2,4,8,10,16 \
  --segments 64 --repeats 3 --label docker-volume --out bench/results/index_docker_volume.csv
docker rm -f po_cw_volume_server >/dev/null
