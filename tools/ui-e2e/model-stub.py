#!/usr/bin/env python3
"""Deterministic OpenAI-compatible endpoint for the developer UI E2E (not shipped).

The real-UI runner only needs an endpoint that speaks /v1/models, /v1/chat/completions and
/v1/embeddings. On a developer machine without a local inference runtime, this stub lets the
whole UI pipeline run: the content is fixed, so it verifies wiring and degradation paths, not
model quality. Chat replies are shaped for the meeting-summary, daily-report, evidence-QA and
range-report prompts; embeddings use a hashed character n-gram vector so a query like
「数据库迁移」 still ranks matching evidence first.

Usage:
    python3 tools/ui-e2e/model-stub.py --port 18571

Then point the E2E at a schema-3 models.json whose baseUrl is http://127.0.0.1:<port>:
    AIASSISTANT_MODELS_CONFIG=/path/to/e2e-models.json \
      dotnet run --project tools/AiAssistant.Diagnostics.Host -c Debug -- --ui-e2e
"""
from __future__ import annotations

import argparse
import json
import math
import re
import sys
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer

DIMENSIONS = 256


def embed(text: str) -> list[float]:
    """Hashed character unigram+bigram embedding; deterministic within one Python process."""
    vector = [0.0] * DIMENSIONS
    cleaned = re.sub(r"\s+", "", text)
    grams = list(cleaned)
    grams += [cleaned[index : index + 2] for index in range(len(cleaned) - 1)]
    for gram in grams:
        hashed = hash(gram)
        vector[abs(hashed) % DIMENSIONS] += 1.0 if hashed >= 0 else -1.0
    norm = math.sqrt(sum(value * value for value in vector)) or 1.0
    return [value / norm for value in vector]


def chat_reply(system: str, user: str) -> str:
    if "会议纪要助手" in system:
        ids = re.findall(r"\[E(\d+)\]", user)
        picks = ids[:4] or ["1", "2", "3"]
        return "\n".join(
            [
                f"决策：数据库迁移范围已经确认。[E{picks[0]}]",
                f"待办：周五安排回滚方案演练。[E{picks[min(1, len(picks) - 1)]}]",
                f"讨论：灰度先覆盖内部账号，再逐步放量。[E{picks[min(2, len(picks) - 1)]}]",
                f"待办：迁移完成后补一轮索引重建。[E{picks[min(3, len(picks) - 1)]}]",
            ]
        )

    if "只输出一个合法 JSON 对象" in system or "日报生成器" in system:
        ids = re.findall(r"\[E(\d+)\]", user)
        first = ids[0] if ids else "1"
        second = ids[1] if len(ids) > 1 else first
        return json.dumps(
            {
                "overview": f"今天主要在 Rider 中推进数据库迁移，完成了 repository 层实现与单元测试，并评审了索引计划。[E{first}]",
                "highlights": [
                    f"完成数据库迁移 repository 层实现。[E{first}]",
                    f"补齐数据库迁移单元测试。[E{second}]",
                ],
                "projects": [
                    {
                        "name": "数据库迁移",
                        "summary": f"repository 层与测试已推进。[E{first}]",
                        "durationMinutes": 90,
                    }
                ],
                "actions": [f"继续完成索引迁移并回归验证。[E{second}]"],
                "timeline": [],
                "standup": {
                    "yesterday": "实现迁移 repository 层",
                    "today": "补齐索引迁移与回归",
                    "blockers": [],
                },
            },
            ensure_ascii=False,
        )

    if "项目归因器" in system:
        return '{"attributions": []}'

    if "证据问答器" in system:
        ids = re.findall(r"\[E(\d+)\]", user)
        cite = f"[E{ids[0] if ids else '1'}]"
        return f"今天完成了数据库迁移的 repository 层实现与单元测试，并评审了索引计划。{cite}"

    if "精炼器" in system:
        return "整理数据库迁移相关工作。"

    if "周报助手" in system:
        return (
            "本周主要推进数据库迁移，repository 层实现与单元测试已完成，索引方案也已评审。\n\n"
            "协作沟通集中在团队同步与方案确认，整体节奏平稳，上下文切换较少，深度工作时段稳定。"
        )

    return "已根据本地记录完成处理。"


class Handler(BaseHTTPRequestHandler):
    protocol_version = "HTTP/1.1"

    def log_message(self, format: str, *args: object) -> None:  # noqa: A002 - stdlib signature
        pass

    def _json(self, payload: object, status: int = 200) -> None:
        body = json.dumps(payload, ensure_ascii=False).encode("utf-8")
        self.send_response(status)
        self.send_header("Content-Type", "application/json; charset=utf-8")
        self.send_header("Content-Length", str(len(body)))
        self.end_headers()
        self.wfile.write(body)

    def _read_body(self) -> bytes:
        # .NET's PostAsJsonAsync may stream the request with chunked transfer encoding.
        if "chunked" in self.headers.get("Transfer-Encoding", "").lower():
            chunks: list[bytes] = []
            while True:
                size = int(self.rfile.readline().split(b";")[0].strip() or b"0", 16)
                if size == 0:
                    while self.rfile.readline() not in (b"\r\n", b"\n", b""):
                        pass
                    break
                chunks.append(self.rfile.read(size))
                self.rfile.read(2)
            return b"".join(chunks)
        return self.rfile.read(int(self.headers.get("Content-Length", "0")))

    def do_GET(self) -> None:  # noqa: N802 - stdlib signature
        if self.path.startswith("/v1/models"):
            self._json(
                {
                    "object": "list",
                    "data": [
                        {"id": "e2e-chat", "object": "model"},
                        {"id": "e2e-embed", "object": "model"},
                    ],
                }
            )
        elif self.path.startswith("/health"):
            self._json({"ok": True})
        else:
            self._json({"error": "not found"}, 404)

    def do_POST(self) -> None:  # noqa: N802 - stdlib signature
        try:
            payload = json.loads(self._read_body() or b"{}")
        except (json.JSONDecodeError, ValueError):
            self._json({"error": "bad json"}, 400)
            return

        if self.path.startswith("/v1/chat/completions"):
            messages = payload.get("messages", [])
            system = "\n".join(
                message.get("content", "") for message in messages if message.get("role") == "system"
            )
            user = "\n".join(
                message.get("content", "") for message in messages if message.get("role") != "system"
            )
            self._json(
                {
                    "id": "chatcmpl-e2e",
                    "object": "chat.completion",
                    "model": payload.get("model", "e2e-chat"),
                    "choices": [
                        {
                            "index": 0,
                            "message": {"role": "assistant", "content": chat_reply(system, user)},
                            "finish_reason": "stop",
                        }
                    ],
                }
            )
        elif self.path.startswith("/v1/embeddings"):
            inputs = payload.get("input", [])
            if isinstance(inputs, str):
                inputs = [inputs]
            self._json(
                {
                    "object": "list",
                    "model": payload.get("model", "e2e-embed"),
                    "data": [
                        {"object": "embedding", "index": index, "embedding": embed(text)}
                        for index, text in enumerate(inputs)
                    ],
                }
            )
        else:
            self._json({"error": "not found"}, 404)


def main() -> int:
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--port", type=int, default=18571, help="loopback port (default: 18571)")
    args = parser.parse_args()
    if not 1 <= args.port <= 65535:
        parser.error("--port must be 1..65535")
    server = ThreadingHTTPServer(("127.0.0.1", args.port), Handler)
    print(f"model-stub: listening on http://127.0.0.1:{args.port}", file=sys.stderr, flush=True)
    try:
        server.serve_forever()
    except KeyboardInterrupt:
        pass
    finally:
        server.server_close()
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
