"""A minimal stand-in for the TorBox API and CDN, enough for the end-to-end test."""
import http.server, json, os, re, urllib.parse

KEY = "e2e-key-0000000000000000"
STATE = "/data/state.json"
ADDED = []
MEDIA = "/data/media"
# While this file exists, every connection breaks after the first part.
FLAKY = "/data/flaky"


class Handler(http.server.BaseHTTPRequestHandler):
    protocol_version = "HTTP/1.1"

    def log_message(self, *args):
        pass

    def send_json(self, data, status=200, detail="ok"):
        body = json.dumps({"success": status == 200, "detail": detail, "data": data}).encode()
        self.send_response(status)
        self.send_header("Content-Type", "application/json")
        self.send_header("Content-Length", str(len(body)))
        self.end_headers()
        if self.command != "HEAD":
            self.wfile.write(body)

    def downloads(self):
        with open(STATE) as handle:
            return json.load(handle) + ADDED

    def do_POST(self):
        body = self.rfile.read(int(self.headers.get("Content-Length", 0)))
        if self.headers.get("Authorization") != "Bearer " + KEY:
            return self.send_json(None, 401, "The provided token is invalid.")
        kinds = {"/v1/api/torrents/createtorrent": "torrent", "/v1/api/usenet/createusenetdownload": "usenet", "/v1/api/webdl/createwebdownload": "webdl"}
        kind = kinds.get(urllib.parse.urlsplit(self.path).path)
        if kind is None or not body:
            return self.send_json(None, 404, "Not found.")
        ADDED.append({"id": 900 + len(ADDED), "download_type": kind, "name": "Added " + kind, "download_state": "downloading",
                      "progress": 0.4, "size": 1000000, "download_present": False, "files": []})
        return self.send_json({})

    def do_HEAD(self):
        self.do_GET()

    def do_GET(self):
        url = urllib.parse.urlsplit(self.path)
        query = dict(urllib.parse.parse_qsl(url.query))
        if url.path.startswith("/cdn/"):
            return self.send_file(os.path.join(MEDIA, os.path.basename(url.path)))
        if self.headers.get("Authorization") != "Bearer " + KEY:
            return self.send_json(None, 401, "The provided token is invalid.")
        if url.path == "/v1/api/user/me":
            return self.send_json({"plan": 2, "email": "e2e@example.invalid"})
        if url.path == "/v1/api/downloads/mylist":
            return self.send_json(self.downloads() if query.get("offset", "0") == "0" else [])
        match = re.fullmatch(r"/v1/api/(torrents|usenet|webdl)/requestdl", url.path)
        if match and query.get("token") == KEY:
            wanted = int(query.get("torrent_id") or query.get("usenet_id") or query.get("web_id"))
            for item in self.downloads():
                for entry in item["files"]:
                    if item["id"] == wanted and entry["id"] == int(query["file_id"]):
                        return self.send_json("http://fake:8000/cdn/" + entry["blob"])
        return self.send_json(None, 404, "Not found.")

    def send_file(self, path):
        size = os.path.getsize(path)
        start, end = 0, size - 1
        requested = re.fullmatch(r"bytes=(\d*)-(\d*)", self.headers.get("Range", ""))
        if requested:
            first, last = requested.groups()
            if first:
                start, end = int(first), int(last) if last else size - 1
            else:
                start = size - int(last)
            end = min(end, size - 1)
        self.send_response(206 if requested else 200)
        self.send_header("Content-Type", "application/octet-stream")
        self.send_header("Accept-Ranges", "bytes")
        self.send_header("Content-Length", str(end - start + 1))
        if requested:
            self.send_header("Content-Range", "bytes %d-%d/%d" % (start, end, size))
        self.end_headers()
        if self.command == "HEAD":
            return
        with open(path, "rb") as handle:
            handle.seek(start)
            left = end - start + 1
            keep = left - 600000 if os.path.exists(FLAKY) else 0
            try:
                while left:
                    if left <= keep:
                        self.close_connection = True
                        return
                    block = handle.read(min(left, 65536))
                    self.wfile.write(block)
                    left -= len(block)
            except (BrokenPipeError, ConnectionResetError):
                pass


http.server.ThreadingHTTPServer(("0.0.0.0", 8000), Handler).serve_forever()
