import http.client
import json
import secrets
import tempfile
import threading
import unittest
from pathlib import Path
import fleet


class TestFleet(unittest.TestCase):
    def setUp(self):
        tmp = tempfile.TemporaryDirectory()
        self.addCleanup(tmp.cleanup)
        fleet.DB = str(Path(tmp.name) / "data.sqlite")
        server = fleet.ThreadingHTTPServer(("127.0.0.1", 0), fleet.Handler)
        self.port = server.server_port
        threading.Thread(target=server.serve_forever, daemon=True).start()
        self.addCleanup(server.server_close)
        self.addCleanup(server.shutdown)
        self.key = secrets.token_hex(32)
        r = self.post("register", {"name": "LAB", "version": 3})
        self.assertRegex(r["code"], "^[0-9]{8}$")
        self.sid = r["id"]
        self.code = r["code"]

    def post(self, path, data=None, status=200, name="demo.txt"):
        c = http.client.HTTPConnection("127.0.0.1", self.port, timeout=5)
        body = data if isinstance(data, bytes) else json.dumps(data or {})
        c.request("POST", "/v1/device/"+path, body,
                  {"Authorization": "Bearer "+self.key, "X-File-Name": name})
        r = c.getresponse()
        b = r.read()
        c.close()
        self.assertEqual(status, r.status)
        return b if path == "file/download" else json.loads(b)

    def approve(self):
        fleet.admin("approve", self.sid, "LAB", self.code)
        self.assertEqual(self.post("poll"), {"state": "approved"})

    def test_registration(self):
        self.assertEqual(self.post("poll"), {"state": "pending"})
        self.post("file/meta", status=403)
        for args in [("LAB", "wrong"), ("OTHER", self.code)]:
            with self.assertRaises(ValueError):
                fleet.admin("approve", self.sid, *args)
        self.approve()
        fleet.admin("revoke", self.sid)
        self.post("poll", status=403)

    def test_files(self):
        self.approve()
        self.post("file/upload", b"test", 403, "..%2Fbad")
        self.post("file/upload", b"test")
        self.assertEqual(fleet.admin("collect", self.sid), b"test")
        fleet.admin("offer", self.sid, "file.txt", payload=b"ok")
        m = self.post("file/meta")["file"]
        self.assertEqual(m["sha256"], fleet.digest(b"ok"))
        arg = {"id": m["id"]}
        self.post("file/download", {"id": "other"}, 403)
        self.assertEqual(self.post("file/download", arg), b"ok")
        self.post("file/ack", arg)
        self.assertEqual(self.post("file/meta"), {"file": None})

    def test_isolation(self):
        self.approve()
        d = dict(os="Windows", version="11", last_boot="2026-01-01")
        self.post("diagnostic", d)
        self.assertEqual(fleet.admin("diagnostics", self.sid), d)
        self.post("command", status=403)
        fleet.admin("offer", self.sid, "test.txt", payload=b"private")
        self.key = secrets.token_hex(32)
        self.post("file/meta", status=403)
        r = self.post("register", {"name": "LAB", "version": 3})
        fleet.admin("approve", r["id"], "LAB", r["code"])
        self.assertEqual(self.post("file/meta"), {"file": None})

    def test_timeout(self):
        self.approve()
        with fleet.transaction() as (db, now):
            db.execute("UPDATE sessions SET seen=?", (now-91,))
        self.post("poll", status=403)


if __name__ == "__main__":
    unittest.main()
