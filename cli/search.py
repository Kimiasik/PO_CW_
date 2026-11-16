#!/usr/bin/env python3
"""Command-line client of the parallel search server.

Examples:
    ./search "space alien invasion"            keyword search
    ./search -e "space alien invasion"         with LLM query expansion
    ./search -k 3 --json "zombie comedy"       raw JSON, top 3
    ./search --index 8                         rebuild the index with 8 threads
    ./search --stats                           index statistics
    ./search --health                          server / Ollama status

Exit codes: 0 - success (also "no results"), 1 - server error or unreachable,
2 - invalid arguments.
"""

import argparse
import json
import os
import shutil
import sys
import textwrap
import urllib.error
import urllib.request

DEFAULT_URL = os.environ.get("SEARCH_SERVER_URL", "http://localhost:8080")

BOLD = "\033[1m"
DIM = "\033[2m"
CYAN = "\033[36m"
RESET = "\033[0m"


class ServerError(Exception):
    pass


def request(base_url: str, method: str, path: str, body=None, timeout: float = 600):
    data = None if body is None else json.dumps(body).encode("utf-8")
    req = urllib.request.Request(
        base_url.rstrip("/") + path,
        data=data,
        method=method,
        headers={"Content-Type": "application/json"},
    )
    try:
        with urllib.request.urlopen(req, timeout=timeout) as resp:
            return json.loads(resp.read().decode("utf-8"))
    except urllib.error.HTTPError as e:
        try:
            err = json.loads(e.read().decode("utf-8"))["error"]
            raise ServerError(f"{err['code']}: {err['message']} (HTTP {e.code})") from None
        except (ValueError, KeyError):
            raise ServerError(f"HTTP {e.code}") from None
    except (urllib.error.URLError, OSError) as e:
        raise ServerError(f"search server is unavailable at {base_url} ({e})") from None


def colors_enabled() -> bool:
    return sys.stdout.isatty() and os.environ.get("NO_COLOR") is None


def paint(text: str, style: str) -> str:
    return f"{style}{text}{RESET}" if colors_enabled() else text


def print_results(result: dict, query: str) -> None:
    width = min(shutil.get_terminal_size((100, 20)).columns, 110)
    results = result.get("results", [])
    header = f'{len(results)} result(s) for "{query}" in {result.get("time_ms")} ms'
    print(paint(header, DIM))
    if "expanded_terms" in result:
        terms = ", ".join(result["expanded_terms"]) or "-"
        llm = "LLM" if result.get("llm_used") else "fallback, LLM unavailable"
        print(paint(f"expanded terms ({llm}): {terms}", DIM))
    if not results:
        print("No documents found.")
        return
    for i, hit in enumerate(results, 1):
        print()
        print(f"{paint(f'{i:>2}.', BOLD)} {paint(hit['doc_id'], CYAN)}  {paint('score ' + format(hit['score'], '.4f'), DIM)}")
        for line in textwrap.wrap(hit["snippet"], width=width - 4):
            print("    " + line)


def main(argv=None) -> int:
    parser = argparse.ArgumentParser(
        prog="search",
        description="CLI client of the parallel search server",
        formatter_class=argparse.RawDescriptionHelpFormatter,
        epilog=__doc__.split("\n\n", 1)[1],
    )
    parser.add_argument("query", nargs="*", help="search query")
    parser.add_argument("-e", "--expand", action="store_true", help="expand the query with the LLM (mode=expanded)")
    parser.add_argument("-k", "--top", type=int, default=10, help="number of results (default 10)")
    parser.add_argument("--json", action="store_true", help="print the raw JSON response")
    parser.add_argument("--url", default=DEFAULT_URL, help=f"server URL (default {DEFAULT_URL}, env SEARCH_SERVER_URL)")
    group = parser.add_mutually_exclusive_group()
    group.add_argument("--index", type=int, metavar="THREADS", help="rebuild the index with THREADS threads")
    group.add_argument("--stats", action="store_true", help="show index statistics")
    group.add_argument("--health", action="store_true", help="show server health")
    args = parser.parse_args(argv)

    try:
        if args.health:
            print(json.dumps(request(args.url, "GET", "/api/health"), indent=2))
            return 0
        if args.stats:
            print(json.dumps(request(args.url, "GET", "/api/stats"), indent=2))
            return 0
        if args.index is not None:
            if args.index < 1:
                parser.print_usage(sys.stderr)
                print("error: THREADS must be >= 1", file=sys.stderr)
                return 2
            print(json.dumps(request(args.url, "POST", "/api/index", {"threads": args.index}), indent=2))
            return 0

        query = " ".join(args.query).strip()
        if not query:
            parser.print_usage(sys.stderr)
            print("error: query must not be empty", file=sys.stderr)
            return 2
        if not 1 <= args.top <= 100:
            print("error: --top must be in [1, 100]", file=sys.stderr)
            return 2

        body = {"query": query, "mode": "expanded" if args.expand else "keyword", "top_k": args.top}
        result = request(args.url, "POST", "/api/search", body)
        if args.json:
            print(json.dumps(result, indent=2, ensure_ascii=False))
        else:
            print_results(result, query)
        return 0
    except ServerError as e:
        print(f"error: {e}", file=sys.stderr)
        return 1


if __name__ == "__main__":
    sys.exit(main())
