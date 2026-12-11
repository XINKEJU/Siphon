"""回归脚本用的静态文件服务器：带 HTTP Range 支持。

Python 自带的 `http.server` 不返回 Accept-Ranges，也不处理 Range——
G10 的 remote-zip-list 依赖 Range 读 ZIP 中央目录，用自带服务器会直接失败
（"服务器不支持 HTTP Range"）。这里补上最小实现，其余行为与静态服务器一致。

用法：
    python range_server.py <port> <root-dir>
"""

import os
import sys
import urllib.parse
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer


def parse_range(header, size):
    """返回 (start, end)；无法解析时返回 None。"""
    if not header or not header.lower().startswith("bytes="):
        return None

    spec = header[6:].split(",")[0].strip()
    first, _, last = spec.partition("-")
    try:
        if first:
            start = int(first)
            end = int(last) if last else size - 1
        else:
            if not last:
                return None
            start = max(0, size - int(last))
            end = size - 1
    except ValueError:
        return None

    if start >= size:
        return (-1, -1)
    return (start, min(end, size - 1))


def make_handler(root):
    class Handler(BaseHTTPRequestHandler):
        protocol_version = "HTTP/1.1"

        def _serve(self, head_only=False):
            relative = urllib.parse.unquote(self.path.split("?")[0]).lstrip("/")
            full = os.path.normpath(os.path.join(root, relative))
            if not full.startswith(os.path.normpath(root)) or not os.path.isfile(full):
                self.send_response(404)
                self.send_header("Content-Length", "0")
                self.end_headers()
                return

            size = os.path.getsize(full)
            span = parse_range(self.headers.get("Range"), size)

            if span == (-1, -1):
                self.send_response(416)
                self.send_header("Content-Range", f"bytes */{size}")
                self.send_header("Content-Length", "0")
                self.end_headers()
                return

            if span is None:
                status, start, end = 200, 0, size - 1
            else:
                status, start, end = 206, span[0], span[1]

            length = max(0, end - start + 1)
            self.send_response(status)
            self.send_header("Accept-Ranges", "bytes")
            self.send_header("Content-Type", "application/octet-stream")
            self.send_header("Content-Length", str(length))
            if status == 206:
                self.send_header("Content-Range", f"bytes {start}-{end}/{size}")
            self.end_headers()

            if head_only or length == 0:
                return

            with open(full, "rb") as handle:
                handle.seek(start)
                remaining = length
                while remaining > 0:
                    chunk = handle.read(min(65536, remaining))
                    if not chunk:
                        break
                    self.wfile.write(chunk)
                    remaining -= len(chunk)

        def do_GET(self):  # noqa: N802
            self._serve()

        def do_HEAD(self):  # noqa: N802
            self._serve(head_only=True)

        def log_message(self, *args):
            pass

    return Handler


def main():
    if len(sys.argv) < 3:
        print(__doc__)
        return 2

    port = int(sys.argv[1])
    root = sys.argv[2]
    server = ThreadingHTTPServer(("0.0.0.0", port), make_handler(root))
    print(f"range server listening on 0.0.0.0:{port} root={root}", flush=True)
    try:
        server.serve_forever()
    except KeyboardInterrupt:
        pass
    return 0


if __name__ == "__main__":
    sys.exit(main())
