"""Local stand-in for the part of the GitHub API stonk-status-publish uses, for
test-status-publish.sh and test-systemd.sh.

  GET   /repos/<owner>/<repo>/git/ref/heads/<branch>   -> {"object": {"sha": <head>}}
  GET   /repos/<owner>/<repo>/git/commits/<sha>        -> {"tree": {"sha": <tree>}}
  POST  /repos/<owner>/<repo>/git/trees                -> 201 {"sha": <new tree>}
  POST  /repos/<owner>/<repo>/git/commits              -> 201 {"sha": <new commit>}
  PATCH /repos/<owner>/<repo>/git/refs/heads/<branch>  -> 200 (needs "force": true)

Every request must carry "Authorization: Bearer <FAKE_GH_TOKEN>" (else 401).
State lives in <root>: requests.log (one "METHOD path" per request),
published/<file> (the last file put in a tree, as sent), commits.jsonl (each
commit's parents), head (the branch's commit). A file <root>/fail naming a step
(ref, commit-read, tree, commit, move) makes that step answer 500.
Listens on 127.0.0.1 only and writes the chosen port to the given file.
"""
import hashlib
import http.server
import json
import os
import sys

ROOT = os.path.abspath(sys.argv[1])
PORT_FILE = sys.argv[2]
TOKEN = os.environ["FAKE_GH_TOKEN"]
os.makedirs(os.path.join(ROOT, "published"), exist_ok=True)


def sha(text):
    return hashlib.sha1(text.encode("utf-8")).hexdigest()


def read(name, default=""):
    path = os.path.join(ROOT, name)
    if not os.path.exists(path):
        return default
    with open(path, encoding="utf-8") as f:
        return f.read().strip()


def write(name, text):
    with open(os.path.join(ROOT, name), "w", encoding="utf-8", newline="") as f:
        f.write(text)


if not read("head"):
    write("head", sha("initial commit with a README"))


class Handler(http.server.BaseHTTPRequestHandler):
    def log_message(self, fmt, *args):
        pass

    def reply(self, code, body):
        data = json.dumps(body).encode("utf-8")
        self.send_response(code)
        self.send_header("Content-Type", "application/json")
        self.send_header("Content-Length", str(len(data)))
        self.end_headers()
        self.wfile.write(data)

    def handle_any(self, method):
        with open(os.path.join(ROOT, "requests.log"), "a", encoding="utf-8") as f:
            f.write(f"{method} {self.path}\n")
        length = int(self.headers.get("Content-Length") or 0)
        body = self.rfile.read(length).decode("utf-8") if length else ""
        if self.headers.get("Authorization") != f"Bearer {TOKEN}":
            return self.reply(401, {"message": "Bad credentials"})
        parts = self.path.strip("/").split("/")
        if len(parts) < 5 or parts[0] != "repos" or parts[3] != "git":
            return self.reply(404, {"message": "Not Found"})
        rest = parts[4:]
        fail = read("fail")

        def failing(step):
            return fail == step

        if method == "GET" and rest[:2] == ["ref", "heads"]:
            if failing("ref"):
                return self.reply(500, {"message": "Server Error"})
            return self.reply(200, {"object": {"sha": read("head")}})
        if method == "GET" and rest[0] == "commits":
            if failing("commit-read"):
                return self.reply(500, {"message": "Server Error"})
            return self.reply(200, {"sha": rest[1], "tree": {"sha": sha("tree of " + rest[1])}})
        if method == "POST" and rest == ["trees"]:
            if failing("tree"):
                return self.reply(500, {"message": "Server Error"})
            tree = json.loads(body)
            for entry in tree["tree"]:
                write(os.path.join("published", entry["path"]), entry["content"])
            write("last-tree.json", json.dumps({"base_tree": tree.get("base_tree"), "paths": [e["path"] for e in tree["tree"]]}))
            return self.reply(201, {"sha": sha(body)})
        if method == "POST" and rest == ["commits"]:
            if failing("commit"):
                return self.reply(500, {"message": "Server Error"})
            commit = json.loads(body)
            with open(os.path.join(ROOT, "commits.jsonl"), "a", encoding="utf-8") as f:
                f.write(json.dumps({"parents": commit.get("parents"), "tree": commit.get("tree")}) + "\n")
            return self.reply(201, {"sha": sha(body)})
        if method == "PATCH" and rest[:2] == ["refs", "heads"]:
            if failing("move"):
                return self.reply(422, {"message": "Update is not a fast forward"})
            ref = json.loads(body)
            if ref.get("force") is not True:
                return self.reply(422, {"message": "Update is not a fast forward"})
            write("head", ref["sha"])
            return self.reply(200, {"object": {"sha": ref["sha"]}})
        return self.reply(404, {"message": "Not Found"})

    def do_GET(self):
        self.handle_any("GET")

    def do_POST(self):
        self.handle_any("POST")

    def do_PATCH(self):
        self.handle_any("PATCH")


server = http.server.ThreadingHTTPServer(("127.0.0.1", 0), Handler)
with open(PORT_FILE + ".tmp", "w", encoding="utf-8") as f:
    f.write(str(server.server_address[1]))
os.replace(PORT_FILE + ".tmp", PORT_FILE)
server.serve_forever()
