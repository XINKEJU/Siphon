"""回归脚本专用的「需要认证的正向代理」。

用途：验证 G01（代理认证真的发出 Proxy-Authorization）、G03（curl `--proxy`）、
G14（每任务代理覆盖全局）——这三项只有在对端真的索要凭据时才能证伪。

用法：
    python auth_proxy.py <port> <log-path> <user:pass>

行为：
    * 缺少或不匹配的 Proxy-Authorization -> 407 + Proxy-Authenticate: Basic；
    * 匹配 -> 用 urllib 转发一次 GET/HEAD，原样回写状态码、头与响应体；
    * 每次请求向 log-path 追加一行：AUTH_OK <url> / DENY_407 <收到的头>。

只实现明文 HTTP 转发（脚本里的目标都是 http://127.0.0.1），不实现 CONNECT。
"""

import base64
import sys
import urllib.request
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer

HOP = {
    "proxy-authorization",
    "proxy-connection",
    "connection",
    "keep-alive",
    "te",
    "trailer",
    "transfer-encoding",
    "upgrade",
    "host",
    "content-length",
}


def log(path, line):
    try:
        with open(path, "a", encoding="utf-8") as handle:
            handle.write(line + "\n")
    except OSError:
        pass


def make_handler(expected, log_path):
    class Handler(BaseHTTPRequestHandler):
        protocol_version = "HTTP/1.1"

        def _deny(self):
            log(log_path, "DENY_407 " + str(self.headers.get("Proxy-Authorization")))
            self.send_response(407)
            self.send_header("Proxy-Authenticate", 'Basic realm="siphon-regression"')
            self.send_header("Content-Length", "0")
            self.end_headers()

        def _forward(self):
            if self.headers.get("Proxy-Authorization") != expected:
                self._deny()
                return

            try:
                headers = {
                    key: value
                    for key, value in self.headers.items()
                    if key.lower() not in HOP
                }
                request = urllib.request.Request(self.path, headers=headers, method=self.command)
                with urllib.request.urlopen(request, timeout=30) as response:
                    body = response.read()
                    self.send_response(response.status)
                    for key, value in response.headers.items():
                        if key.lower() not in HOP:
                            self.send_header(key, value)
                    self.send_header("Content-Length", str(len(body)))
                    self.end_headers()
                    if self.command != "HEAD":
                        self.wfile.write(body)
                log(log_path, "AUTH_OK " + self.path)
            except Exception as error:  # noqa: BLE001 - 代理要把失败如实转成 502
                log(log_path, "UPSTREAM_ERROR " + repr(error))
                self.send_response(502)
                self.send_header("Content-Length", "0")
                self.end_headers()

        def do_GET(self):  # noqa: N802 - BaseHTTPRequestHandler 约定
            self._forward()

        def do_HEAD(self):  # noqa: N802
            self._forward()

        def log_message(self, *args):
            pass

    return Handler


def main():
    if len(sys.argv) < 4:
        print(__doc__)
        return 2

    port = int(sys.argv[1])
    log_path = sys.argv[2]
    user_pass = sys.argv[3]
    expected = "Basic " + base64.b64encode(user_pass.encode("utf-8")).decode("ascii")

    server = ThreadingHTTPServer(("127.0.0.1", port), make_handler(expected, log_path))
    print(f"auth proxy listening on 127.0.0.1:{port}", flush=True)
    try:
        server.serve_forever()
    except KeyboardInterrupt:
        pass
    return 0


if __name__ == "__main__":
    sys.exit(main())
