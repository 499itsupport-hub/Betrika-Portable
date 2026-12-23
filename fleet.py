"""Small single-host Fleet v3 example. All state belongs on temporary storage."""
import hashlib
import json
import os
import re
import secrets
import sqlite3
import sys
import threading
import time
from contextlib import contextmanager, closing
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
from urllib.parse import unquote

DB = "/tmp/fleet.sqlite"
LIMIT = 10 * 1024 * 1024
slots = threading.BoundedSemaphore(8)


def check(ok):
    if not ok:
        raise ValueError("Invalid request or session")


def digest(data):
    return hashlib.sha256(data).hexdigest()


def filename(name):
    check(re.fullmatch(r"[\w .()-]{1,100}", name) and not name.startswith(".")
          and not name.endswith((" ", "."))
          and not re.match(r"(?i)^(CON|PRN|AUX|NUL|COM[1-9]|LPT[1-9])(\.|$)", name))
    return name


@contextmanager
def transaction():
    with closing(sqlite3.connect(DB, timeout=8)) as db, db:
        db.row_factory = sqlite3.Row
        db.execute("BEGIN IMMEDIATE")
        db.execute("""CREATE TABLE IF NOT EXISTS sessions(
            id TEXT PRIMARY KEY, token TEXT UNIQUE, code TEXT UNIQUE, name TEXT,
            state TEXT, expires INTEGER, seen INTEGER, diag TEXT,
            upload_name TEXT, upload BLOB, offer_id TEXT, offer_name TEXT, offer BLOB)""")
        now = int(time.time())
        db.execute("DELETE FROM sessions WHERE expires<=? OR seen<=?", (now, now-90))
        yield db, now


def device(route, auth, raw, name=""):
    check(re.fullmatch("Bearer [0-9a-f]{64}", auth))
    token = digest(auth[7:].encode())
    data = {} if route == "file/upload" else json.loads(raw)
    check(isinstance(data, dict) and len(raw) <= LIMIT)
    with transaction() as (db, now):
        if route == "register":
            host = data.get("name", "")
            check(data.get("version") == 3 and re.fullmatch(r"[\w-]{1,63}", host))
            check(db.execute("SELECT COUNT(*) FROM sessions").fetchone()[0] < 64)
            sid = secrets.token_hex(16)
            code = f"{secrets.randbelow(10**8):08d}"
            db.execute("INSERT INTO sessions(id,token,code,name,state,expires,seen) VALUES(?,?,?,?,'pending',?,?)",
                       (sid, token, code, host, now+300, now))
            return dict(id=sid, code=code, state="pending")
        row = db.execute("SELECT * FROM sessions WHERE token=?", (token,)).fetchone()
        check(row)
        sid = row["id"]
        if route == "poll":
            db.execute("UPDATE sessions SET seen=? WHERE id=?", (now, sid))
            return dict(state=row["state"])
        check(row["state"] == "approved")
        if route == "diagnostic":
            check(set(data) == {"os", "version", "last_boot"})
            check(all(isinstance(v, str) and v.isprintable() and 0 < len(v) <= 128 for v in data.values()))
            db.execute("UPDATE sessions SET diag=? WHERE id=?", (json.dumps(data), sid))
        elif route == "file/upload":
            check(row["upload"] is None)
            db.execute("UPDATE sessions SET upload_name=?,upload=? WHERE id=?", (filename(name), raw, sid))
        elif route == "file/meta":
            b = row["offer"]
            return dict(file=None if b is None else dict(
                id=row["offer_id"], name=row["offer_name"], size=len(b), sha256=digest(b)))
        elif route in ("file/download", "file/ack"):
            check(row["offer_id"] and data.get("id") == row["offer_id"])
            if route == "file/download":
                return row["offer"]
            db.execute("UPDATE sessions SET offer=NULL,offer_id=NULL,offer_name=NULL WHERE id=?", (sid,))
        else:
            raise ValueError
        return {}


def admin(cmd, sid="", *args, payload=None):
    with transaction() as (db, now):
        if cmd == "list":
            return [dict(r) for r in db.execute("SELECT id,name,state,seen FROM sessions")]
        row = db.execute("SELECT * FROM sessions WHERE id=?", (sid,)).fetchone()
        check(row)
        if cmd == "approve":
            check(row["state"] == "pending" and args == (row["name"], row["code"]))
            check(db.execute("SELECT COUNT(*) FROM sessions WHERE state='approved'").fetchone()[0] < 4)
            db.execute("UPDATE sessions SET state='approved',code=NULL,expires=? WHERE id=?", (now+3600, sid))
        elif cmd == "revoke":
            db.execute("DELETE FROM sessions WHERE id=?", (sid,))
        else:
            check(row["state"] == "approved")
            if cmd == "diagnostics":
                return json.loads(row["diag"] or "null")
            if cmd == "files":
                return dict(upload=row["upload_name"], offer=row["offer_name"])
            if cmd == "offer":
                check(row["offer"] is None and len(payload) <= LIMIT and len(args) == 1)
                db.execute("UPDATE sessions SET offer_id=?,offer_name=?,offer=? WHERE id=?",
                           (secrets.token_hex(16), filename(args[0]), payload, sid))
            elif cmd == "collect":
                check(row["upload"] is not None)
                return row["upload"]
            else:
                raise ValueError
        return {"ok": True}


class Handler(BaseHTTPRequestHandler):
    timeout = 15
    protocol_version = 'HTTP/1.1'

    def log_message(self, *args):
        pass

    def respond(self, obj, status=200):
        self.close_connection = True
        binary = isinstance(obj, bytes)
        body = obj if binary else json.dumps(obj).encode()
        self.send_response(status)
        self.send_header("Content-Type", "application/octet-stream" if binary else "application/json")
        self.send_header("Content-Length", str(len(body)))
        self.send_header("Connection", "close")
        self.send_header("Cache-Control", "no-store")
        self.end_headers()
        self.wfile.write(body)

    def do_GET(self):
        self.respond({"ok": True}, 200) if self.path == "/healthz" else self.respond({}, 404)

    def do_POST(self):
        if not slots.acquire(False):
            return self.respond({}, 503)
        try:
            prefix = "/v1/device/"
            check(self.path.startswith(prefix) and "Transfer-Encoding" not in self.headers)
            route = self.path[len(prefix):]
            length = int(self.headers.get("Content-Length", "-1"))
            check(0 <= length <= (LIMIT if route == "file/upload" else 8192))
            raw = self.rfile.read(length)
            check(len(raw) == length)
            result = device(route, self.headers.get("Authorization", ""), raw,
                            unquote(self.headers.get("X-File-Name", "")))
        except (ValueError, TypeError, sqlite3.Error, RecursionError):
            return self.respond({}, 403)
        finally:
            slots.release()
        self.respond(result)


def cleanup():
    while True:
        time.sleep(30)
        with transaction():
            pass


if __name__ == "__main__":
    os.umask(0o077)
    if sys.argv[1:] == ["serve"]:
        threading.Thread(target=cleanup, daemon=True).start()
        ThreadingHTTPServer(("0.0.0.0", 8080), Handler).serve_forever()
    else:
        blob = sys.stdin.buffer.read(LIMIT+1) if sys.argv[1] == "offer" else None
        result = admin(*sys.argv[1:], payload=blob)
        if isinstance(result, bytes):
            sys.stdout.buffer.write(result)
        else:
            print(json.dumps(result, indent=2))
