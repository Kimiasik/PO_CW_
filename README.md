# Паралельна пошукова система з інтеграцією LLM

Контейнеризований пошуковий сервер на **C# / .NET 10** з власними паралельними компонентами:

- **власний пул потоків** (`FixedThreadPool`) з обмеженою чергою та зворотним тиском;
- **власний потокобезпечний інвертований індекс** (`ConcurrentInvertedIndex`): хеш-таблиця з ланцюжками, розділена на сегменти з окремими замками (lock striping);
- **паралельна побудова індексу**: перелік файлів, токенізація/вставка і фіналізація виконуються пулом із заданою кількістю потоків;
- **розширення запиту через LLM** (Ollama `/api/generate`) з послідовною чергою запитів і резервним режимом;
- **REST API**, **WebSocket-стрімінг** етапів пайплайну, **CLI** та **Web UI**;
- **бенчмарки** масштабованості та пропускної здатності з графіками.

```
Клієнти (Web UI, CLI, curl) ──HTTP / WebSocket──▶ search-server (ASP.NET Core, :8080)
                                                     │  IndexManager ─▶ FixedThreadPool ─▶ ConcurrentInvertedIndex
                                                     │  SearchService (BM25, snippet)
                                                     └─ QueryExpansionService ──HTTP──▶ ollama (qwen2.5:1.5b)
```

## Вимоги

| Інструмент | Для чого |
|---|---|
| Docker Desktop / Docker Engine з Compose v2 | запуск системи |
| Python 3.9+ | CLI-клієнт, підготовка датасету, бенчмарки |
| .NET SDK 10 (необов'язково) | збирання й тести без Docker |

## Швидкий старт

```bash
# 1. Датасет (≈1.1 ГіБ, 151 505 документів англійською):
#    100 000 рецензій IMDB (Maas et al., 2011) + синтетичні компіляції з їхніх речень
python3 -m venv .venv && .venv/bin/pip install -r scripts/requirements.txt
.venv/bin/python scripts/prepare_dataset.py --out data

# 2. Запуск усієї системи однією командою
docker compose up --build
```

Після старту:

- Web UI — <http://localhost:8080>
- `GET http://localhost:8080/api/health` → `{"status":"ok","ollama":true}`. Поки модель
  завантажується, тут буде `false`.
- Індекс будується автоматично у фоні (`AUTO_INDEX=true`). Стан можна перевірити через `GET /api/stats`.

Сервіси `docker-compose.yml`:

| Сервіс | Образ | Призначення |
|---|---|---|
| `search-server` | збирається з `server/Dockerfile` | пошуковий сервер, порт 8080, датасет змонтовано в `/data` (лише читання) |
| `ollama` | `ollama/ollama` | LLM-сервіс, моделі зберігаються в томі `ollama-models` |
| `ollama-pull` | `ollama/ollama` | одноразове завантаження моделі `qwen2.5:1.5b` |

### Використання Ollama, встановленої на хості

На macOS Ollama в Docker працює лише на CPU, а на хості — на GPU (Metal). Щоб сервер
звертався до хостової Ollama, створіть `.env` (див. `.env.example`):

```bash
OLLAMA_URL=http://host.docker.internal:11434
OLLAMA_MODEL=qwen3:8b        # будь-яка модель з `ollama list`
```

## REST API

| Ендпоінт | Запит | Відповідь |
|---|---|---|
| `GET /api/health` | — | `{"status":"ok","ollama":true\|false}` |
| `POST /api/index` | `{"threads":4}` (необов'язково `"segments":64`) | `{"status":"ok","documents_indexed":151505,"time_ms":9467,"threads":4,"segments":64,"terms":201324,"phases_ms":{...}}` |
| `POST /api/search` | `{"query":"text","mode":"keyword"}` (`mode`: `keyword` \| `expanded`, необов'язково `top_k`) | `{"results":[{"doc_id":"...","score":13.31,"snippet":"..."}],"time_ms":14}` |
| `GET /api/stats` | — | `{"documents":151505,"index_build_time_ms":9467,"threads_used":8,"state":"ready",...}` |

Помилки мають єдиний формат `{"error":{"code":"...","message":"..."}}`:

| Код | HTTP | Коли |
|---|---|---|
| `invalid_json` | 400 | тіло не є JSON-об'єктом |
| `invalid_query` | 400 | порожній або задовгий запит |
| `invalid_mode` | 400 | режим не `keyword`/`expanded` |
| `invalid_threads`, `invalid_segments`, `invalid_top_k` | 400 | параметр поза допустимим діапазоном |
| `index_not_ready` | 409 | індекс ще не побудовано |
| `index_build_in_progress` | 409 | інша побудова вже триває |
| `dataset_unavailable` | 500 | немає каталогу датасету |

Приклади:

```bash
curl -s localhost:8080/api/health
curl -s -X POST localhost:8080/api/index -d '{"threads": 8}'
curl -s -X POST localhost:8080/api/search -d '{"query": "space alien invasion", "mode": "keyword"}'
curl -s -X POST localhost:8080/api/search -d '{"query": "haunted house", "mode": "expanded", "top_k": 5}'
curl -s localhost:8080/api/stats
```

### WebSocket `/ws/search`

Клієнт надсилає `{"query":"search text"}` (необов'язково `"expand": false`, `"top_k": 10`).
Сервер відповідає окремим повідомленням на кожен етап:

```json
{"stage":"query_expansion","data":{"original":"...","expanded_terms":["..."],"llm_used":true,"time_ms":1427}}
{"stage":"keyword_search","data":{"results":[...],"time_ms":12}}
{"stage":"done"}
```

Помилка надсилається як `{"stage":"error","data":{"code":"...","message":"..."}}`.
З'єднання лишається відкритим для наступних запитів.

## CLI-клієнт

```bash
./search "space alien invasion"          # пошук за ключовими словами
./search -e "haunted house"              # з розширенням запиту через LLM
./search -k 3 --json "zombie comedy"     # 3 результати, сирий JSON
./search --index 8                       # перебудувати індекс у 8 потоків
./search --stats                         # статистика
./search --url http://host:8080 "query"  # інший сервер (або змінна SEARCH_SERVER_URL)
```

Коди завершення: `0` — успіх (зокрема «нічого не знайдено»), `1` — помилка сервера або
сервер недоступний, `2` — некоректні аргументи.

## Конфігурація (змінні середовища сервера)

| Змінна | За замовчуванням | Опис |
|---|---|---|
| `DATA_DIR` | `/data` | каталог з `.txt`-документами (рекурсивно) |
| `SERVER_URLS` | `http://0.0.0.0:8080` | адреса Kestrel |
| `AUTO_INDEX` | `true` | будувати індекс під час старту |
| `DEFAULT_INDEX_THREADS` | `0` | потоки, якщо `threads` не задано; `0` — кількість CPU |
| `MAX_INDEX_THREADS` | `64` | верхня межа `threads` |
| `INDEX_SEGMENTS` | `64` | кількість сегментів (замків) індексу, степінь двійки |
| `OLLAMA_URL` | `http://ollama:11434` | адреса Ollama |
| `OLLAMA_MODEL` | `qwen2.5:1.5b` | модель для розширення запиту |
| `OLLAMA_TIMEOUT_MS` | `30000` | тайм-аут розширення (з урахуванням черги) |
| `OLLAMA_QUEUE_CAPACITY` | `64` | місткість черги до LLM; при переповненні — резервний режим |
| `SEARCH_TOP_K` | `10` | кількість результатів за замовчуванням |
| `MAX_QUERY_LENGTH` | `500` | максимальна довжина запиту |

## Збирання й тести без Docker

```bash
dotnet test ParallelSearch.slnx                 # 47 тестів: пул, індекс, побудова vs еталон, API, WebSocket
cd server && dotnet build -c Release
DATA_DIR=../data SERVER_URLS=http://127.0.0.1:8090 dotnet bin/Release/net10.0/SearchServer.dll
```

## Дослідження масштабованості

```bash
./bench/run_all.sh                               # усі вимірювання -> bench/results/*.csv
.venv/bin/python bench/plot.py                   # графіки -> docs/img/*.png, таблиці -> bench/results/summary.md
```

- `bench/bench_index.py` — час побудови індексу для різної кількості потоків і сегментів (прогрів + повтори);
- `bench/bench_throughput.py` — пропускна здатність і затримки p50/p95/p99 для K одночасних клієнтів
  (кожен клієнт — окремий процес з keep-alive з'єднанням).

Результати та аналіз наведено в пояснювальній записці.

## Структура репозиторію

```
server/                 пошуковий сервер (ASP.NET Core)
  Concurrency/          FixedThreadPool — власний пул потоків
  Indexing/             Tokenizer, PostingList, ConcurrentInvertedIndex, IndexBuilder, IndexManager
  Search/               SearchService — BM25, top-k, snippet
  Llm/                  OllamaClient, QueryExpansionService (черга + fallback)
  Api/                  REST-ендпоінти, WebSocket, SearchPipeline
  wwwroot/              Web UI (HTML + CSS + JS без збирання)
tests/                  xUnit-тести
cli/search.py, search   CLI-клієнт
bench/                  бенчмарки та побудова графіків
scripts/                підготовка датасету
docs/uml/               PlantUML-діаграми (use case, class, sequence, deployment)
docs/img/               графіки та відрендерені діаграми
docs/report.md          пояснювальна записка
```

## Git

Історія комітів ведеться за [Conventional Commits](https://www.conventionalcommits.org/):
`feat`, `fix`, `test`, `docs`, `build`, `chore`, `perf`, `refactor`.
