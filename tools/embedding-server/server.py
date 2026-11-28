#!/usr/bin/env python3
"""Minimal OpenAI-compatible embeddings server (fastembed / ONNX, CPU).

Serves the subset HybridMemoryRanker needs:
  POST /v1/embeddings  {"model": "...", "input": str | [str]}
  GET  /v1/models
  GET  /health

Env: EMBED_MODEL (default multilingual MiniLM, 384-dim), EMBED_HOST, EMBED_PORT, EMBED_THREADS.
"""
import json
import os
import sys
import threading
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer

from fastembed import TextEmbedding

MODEL = os.environ.get("EMBED_MODEL", "sentence-transformers/paraphrase-multilingual-MiniLM-L12-v2")
HOST = os.environ.get("EMBED_HOST", "127.0.0.1")
PORT = int(os.environ.get("EMBED_PORT", "8091"))
THREADS = int(os.environ.get("EMBED_THREADS", "2"))
MAX_BATCH = 256
MAX_BODY = 4 * 1024 * 1024

print(f"[embed] loading {MODEL} ...", flush=True)
_model = TextEmbedding(model_name=MODEL, threads=THREADS)
_lock = threading.Lock()  # ONNX session is shared; serialize to bound memory/CPU
DIM = len(next(iter(_model.embed(["warmup"]))))
print(f"[embed] ready dim={DIM} on http://{HOST}:{PORT}/v1", flush=True)


class Handler(BaseHTTPRequestHandler):
    protocol_version = "HTTP/1.1"

    def _send(self, code, obj):
        body = json.dumps(obj).encode()
        self.send_response(code)
        self.send_header("Content-Type", "application/json")
        self.send_header("Content-Length", str(len(body)))
        self.end_headers()
        self.wfile.write(body)

    def _read_body(self):
        """Content-Length or chunked (.NET PostAsJsonAsync streams JSON chunked). None if empty/too large."""
        if "chunked" in self.headers.get("Transfer-Encoding", "").lower():
            buf = bytearray()
            while True:
                size = int(self.rfile.readline().split(b";")[0].strip() or b"0", 16)
                if size == 0:
                    while self.rfile.readline() not in (b"\r\n", b"\n", b""):
                        pass  # trailers
                    break
                buf += self.rfile.read(size)
                self.rfile.readline()  # CRLF after chunk
                if len(buf) > MAX_BODY:
                    return None
            return bytes(buf) or None
        n = int(self.headers.get("Content-Length", "0"))
        return self.rfile.read(n) if 0 < n <= MAX_BODY else None

    def do_GET(self):
        if self.path in ("/health", "/v1/health"):
            return self._send(200, {"status": "ok", "model": MODEL, "dim": DIM})
        if self.path == "/v1/models":
            return self._send(200, {"object": "list", "data": [{"id": MODEL, "object": "model"}]})
        self._send(404, {"error": "not found"})

    def do_POST(self):
        if self.path != "/v1/embeddings":
            return self._send(404, {"error": "not found"})
        try:
            raw = self._read_body()
            if raw is None:
                return self._send(413, {"error": "bad body size"})
            req = json.loads(raw)
            inp = req.get("input")
            texts = [inp] if isinstance(inp, str) else inp
            if not isinstance(texts, list) or not texts or not all(isinstance(t, str) for t in texts):
                return self._send(400, {"error": "input must be a string or non-empty list of strings"})
            if len(texts) > MAX_BATCH:
                return self._send(400, {"error": f"batch > {MAX_BATCH}"})
            with _lock:
                vecs = [v.tolist() for v in _model.embed(texts)]
            self._send(200, {
                "object": "list",
                "model": MODEL,
                "data": [{"object": "embedding", "index": i, "embedding": v} for i, v in enumerate(vecs)],
                "usage": {"prompt_tokens": 0, "total_tokens": 0},
            })
        except Exception as e:  # noqa: BLE001
            print(f"[embed] error: {e!r}", file=sys.stderr, flush=True)
            self._send(500, {"error": str(e)})

    def log_message(self, fmt, *args):
        pass


if __name__ == "__main__":
    ThreadingHTTPServer((HOST, PORT), Handler).serve_forever()
