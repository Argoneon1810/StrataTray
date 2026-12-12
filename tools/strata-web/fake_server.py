"""시험용 흉내 서버. Strata와 GPU 없이 /v1 대화를 시험한다.

    python fake_server.py [--port 0]     첫 줄에 "PORT 번호"를 찍는다(0이면 빈 포트)

마지막 사용자 글에 든 표시로 답을 고른다.
    [401] [403] [404] [409] [413] [500] [502]  그 상태와 오류 문구
    [drop]      조각 셋을 보내고 연결을 끊는다
    [drop0]     머리만 보내고 연결을 끊는다
    [slow]      조각 40개를 0.25초 간격으로
    그 밖       조각 6개를 0.3초 간격으로
GET /log 는 받은 요청의 기록을, GET /v1/models 는 모델 이름을 준다.
"""
import argparse
import http.server
import json
import sys
import threading
import time

ERRORS = {401: "missing or wrong API key", 403: "forbidden", 404: "not found", 409: "no model is running",
          413: "the request is too large", 500: "engine error", 502: "bad gateway"}
LOG, LOCK = [], threading.Lock()


def last_user(messages):
    content = next((m["content"] for m in reversed(messages) if m.get("role") == "user"), "")
    parts = content if isinstance(content, list) else [{"type": "text", "text": content}]
    return " ".join(p.get("text", "") for p in parts), [p.get("type") for p in parts]


class Handler(http.server.BaseHTTPRequestHandler):
    protocol_version = "HTTP/1.1"

    def log_message(self, *args):
        pass

    def send_json(self, status, value):
        data = json.dumps(value).encode()
        self.send_response(status)
        self.send_header("Content-Type", "application/json")
        self.send_header("Content-Length", str(len(data)))
        self.end_headers()
        self.wfile.write(data)

    def do_GET(self):
        if self.path == "/log":
            with LOCK:
                self.send_json(200, list(LOG))
        elif self.path == "/v1/models":
            self.send_json(200, {"object": "list", "data": [{"id": "fake-model"}]})
        else:
            self.send_json(404, {"error": {"message": ERRORS[404]}})

    def do_POST(self):
        raw = self.rfile.read(int(self.headers.get("Content-Length", 0)))
        if self.path != "/v1/chat/completions":
            self.send_json(404, {"error": {"message": ERRORS[404]}})
            return
        body = json.loads(raw)
        text, parts = last_user(body.get("messages", []))
        entry = {"path": self.path, "headers": dict(self.headers), "bytes": len(raw), "text": text, "parts": parts,
                 "keys": sorted(body), "outcome": "open"}
        with LOCK:
            LOG.append(entry)
        for status, message in ERRORS.items():
            if f"[{status}]" in text:
                entry["outcome"] = str(status)
                self.send_json(status, {"error": {"message": message}})
                return
        self.stream(entry, text)

    def stream(self, entry, text):
        # 길이도 끝도 chunked로 표시해, 도중 끊김을 클라이언트가 정상 끝과 구분할 수 있게 한다
        self.send_response(200)
        self.send_header("Content-Type", "text/event-stream")
        self.send_header("Transfer-Encoding", "chunked")
        self.send_header("Connection", "close")
        self.end_headers()
        self.close_connection = True
        count, gap = (40, .25) if "[slow]" in text else (6, .3)
        try:
            if "[drop0]" in text:
                entry["outcome"] = "dropped"
                return
            self.event({"choices": [{"delta": {"reasoning_content": "thinking "}}]})
            for i in range(count):
                if "[drop]" in text and i == 3:
                    entry["outcome"] = "dropped"
                    return
                self.event({"choices": [{"delta": {"content": f"w{i} "}}]})
                time.sleep(gap)
            self.event({"choices": [{"delta": {}}], "usage": {"completion_tokens": count}})
            self.chunk(b"data: [DONE]\n\n")
            self.wfile.write(b"0\r\n\r\n")
            self.wfile.flush()
            entry["outcome"] = "finished"
        except OSError:
            entry["outcome"] = "client gone"

    def event(self, value):
        self.chunk(b"data: " + json.dumps(value).encode() + b"\n\n")

    def chunk(self, data):
        self.wfile.write(f"{len(data):x}\r\n".encode() + data + b"\r\n")
        self.wfile.flush()


def main():
    parser = argparse.ArgumentParser()
    parser.add_argument("--port", type=int, default=0)
    server = http.server.ThreadingHTTPServer(("127.0.0.1", parser.parse_args().port), Handler)
    server.daemon_threads = True
    print("PORT", server.server_port, flush=True)
    try:
        server.serve_forever()
    except KeyboardInterrupt:
        sys.exit(0)


if __name__ == "__main__":
    main()
