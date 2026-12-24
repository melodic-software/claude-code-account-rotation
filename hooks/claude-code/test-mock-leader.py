import argparse
import http.server
import json
import pathlib
import sys


def parse_args(argv: list[str]) -> argparse.Namespace:
    parser = argparse.ArgumentParser(
        description="Loopback mock rotation leader for hook tests"
    )
    parser.add_argument("req_path", type=pathlib.Path)
    parser.add_argument("port_path", type=pathlib.Path)
    parser.add_argument("--status-file", type=pathlib.Path, default=None)
    parser.add_argument("--dashboard-file", type=pathlib.Path, default=None)
    parser.add_argument("--max-requests", type=int, default=None)
    return parser.parse_args(argv)


def parse_body(body_raw: str) -> object:
    if not body_raw:
        return {}
    try:
        return json.loads(body_raw)
    except ValueError:
        return body_raw


def make_handler(
    req_path: pathlib.Path,
    status_file: pathlib.Path | None,
    dashboard_file: pathlib.Path | None,
) -> type[http.server.BaseHTTPRequestHandler]:
    class Handler(http.server.BaseHTTPRequestHandler):
        def _record_request(self, body_raw: str = "") -> None:
            record = {
                "method": self.command,
                "path": self.path,
                "authorization": self.headers.get("Authorization", ""),
                "custom_header": self.headers.get("X-Claude-Code-Account-Rotation", ""),
                "body": parse_body(body_raw),
            }
            with req_path.open("w", encoding="utf-8") as fh:
                json.dump(record, fh)

        def _serve_json_file(self, target: pathlib.Path | None) -> None:
            self._record_request()
            if target is not None and target.is_file():
                payload = target.read_bytes()
                self.send_response(200)
                self.send_header("Content-Type", "application/json")
                self.send_header("Content-Length", str(len(payload)))
                self.end_headers()
                self.wfile.write(payload)
                return
            self.send_response(404)
            self.end_headers()

        def do_GET(self) -> None:
            if self.path == "/api/status":
                self._serve_json_file(status_file)
                return
            if self.path == "/api/dashboard":
                self._serve_json_file(dashboard_file)
                return
            self._record_request()
            self.send_response(404)
            self.end_headers()

        def do_POST(self) -> None:
            length = int(self.headers.get("Content-Length", "0"))
            body = self.rfile.read(length).decode("utf-8", errors="replace")
            self._record_request(body)
            self.send_response(202)
            self.end_headers()

        def log_message(self, format: str, *args: object) -> None:
            _ = (format, args)

    return Handler


def main() -> int:
    min_positional_args = 3
    if len(sys.argv) < min_positional_args:
        return 2

    args = parse_args(sys.argv[1:])
    has_endpoints = args.status_file is not None or args.dashboard_file is not None
    max_requests: int = (
        args.max_requests
        if args.max_requests is not None
        else (0 if has_endpoints else 1)
    )
    handler = make_handler(args.req_path, args.status_file, args.dashboard_file)

    try:
        server = http.server.HTTPServer(("127.0.0.1", 0), handler)
    except OSError:
        return 1

    with args.port_path.open("w", encoding="utf-8") as fh:
        fh.write(str(server.server_address[1]))

    try:
        if max_requests <= 0:
            server.serve_forever()
        else:
            for _ in range(max_requests):
                server.handle_request()
    except KeyboardInterrupt:
        pass
    finally:
        server.server_close()
    return 0


if __name__ == "__main__":
    sys.exit(main())
