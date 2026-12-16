"""Local stand-in for the GitHub API and release downloads, used by test-updater.sh.

Serves files from a fixture folder:
  GET /api/repos/<owner>/<repo>/releases/latest -> <root>/api/latest.json (404 if missing)
  GET /api/repos/<owner>/<repo>/releases        -> <root>/api/releases.json ([] if missing)
  GET /dl/<owner>/<repo>/releases/download/<tag>/<asset> -> <root>/assets/<tag>/<asset>
Listens on 127.0.0.1 only and writes the chosen port to the given file.
"""
import http.server
import os
import sys
import urllib.parse

ROOT = os.path.abspath(sys.argv[1])
PORT_FILE = sys.argv[2]


class Handler(http.server.BaseHTTPRequestHandler):
    def log_message(self, fmt, *args):
        with open(os.path.join(ROOT, "requests.log"), "a", encoding="utf-8") as f:
            f.write(self.path + "\n")

    def send_file(self, path, default=None):
        if os.path.isfile(path):
            with open(path, "rb") as f:
                body = f.read()
        elif default is not None:
            body = default
        else:
            self.send_error(404)
            return
        self.send_response(200)
        self.send_header("Content-Length", str(len(body)))
        self.end_headers()
        self.wfile.write(body)

    def do_GET(self):
        parts = urllib.parse.urlparse(self.path).path.strip("/").split("/")
        if len(parts) == 5 and parts[0] == "api" and parts[1] == "repos" and parts[4] == "releases":
            return self.send_file(os.path.join(ROOT, "api", "releases.json"), b"[]")
        if len(parts) == 6 and parts[0] == "api" and parts[4] == "releases" and parts[5] == "latest":
            return self.send_file(os.path.join(ROOT, "api", "latest.json"))
        if len(parts) == 7 and parts[0] == "dl" and parts[3] == "releases" and parts[4] == "download":
            tag, asset = parts[5], parts[6]
            if "/" in tag or ".." in tag or "/" in asset or ".." in asset:
                self.send_error(400)
                return
            return self.send_file(os.path.join(ROOT, "assets", tag, asset))
        self.send_error(404)


server = http.server.ThreadingHTTPServer(("127.0.0.1", 0), Handler)
with open(PORT_FILE + ".tmp", "w", encoding="utf-8") as f:
    f.write(str(server.server_address[1]))
os.replace(PORT_FILE + ".tmp", PORT_FILE)
server.serve_forever()
