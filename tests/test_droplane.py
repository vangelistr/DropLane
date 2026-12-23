"""End-to-end test: starts the real DropLane.exe on this PC only and acts as an iPhone.
Usage: python tests/test_droplane.py path/to/DropLane.exe
"""
import hashlib, http.client, io, json, os, re, shutil, socket, subprocess, sys, tempfile, time, unittest, zipfile
from pathlib import Path
from urllib.parse import quote

EXE = str(Path(sys.argv.pop(1)).resolve())
PORT = 53999
UA = {"User-Agent": "Mozilla/5.0 (iPhone; CPU iPhone OS 26_0 like Mac OS X) Safari/604.1"}


class DropLane(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        cls.dir = Path(tempfile.mkdtemp(prefix="droplane-test-"))
        cls.args = [EXE, "--loopback", "--hidden", "--port", str(PORT), "--data", str(cls.dir / "data")]
        cls.app = subprocess.Popen(cls.args)
        for _ in range(100):
            try:
                socket.create_connection(("127.0.0.1", PORT), 1).close()
                break
            except OSError:
                time.sleep(0.1)
        cls.key = json.loads((cls.dir / "data/settings.json").read_text())["Key"]
        cls.inbox = cls.dir / "data/Received"

    @classmethod
    def tearDownClass(cls):
        cls.app.kill()
        cls.app.wait()
        shutil.rmtree(cls.dir, ignore_errors=True)

    def req(self, method, path, body=None, headers=None, key=None):
        c = http.client.HTTPConnection("127.0.0.1", PORT, timeout=60)
        c.request(method, f"/{key or self.key}/{path}", body, {**UA, **(headers or {})})
        r = c.getresponse()
        data = r.read()
        c.close()
        return r, data

    def root(self, method, path, body=None, headers=None):
        c = http.client.HTTPConnection("127.0.0.1", PORT, timeout=10)
        c.request(method, path, body, headers or {})
        r = c.getresponse()
        r.read()
        c.close()
        return r

    def share(self, *paths):
        """Launches a second copy with paths, exactly as the Send to menu does."""
        subprocess.run(self.args + [str(p) for p in paths], check=True, timeout=20)

    def item(self, name):
        for _ in range(50):
            for i in json.loads(self.req("GET", "items")[1])["items"]:
                if i["name"] == name:
                    return i
            time.sleep(0.1)
        self.fail(f"{name} never appeared")

    def test_send_to_phone(self):
        data = os.urandom(3_000_000)
        f = self.dir / "Présentation été 2026 (final) & más.bin"
        f.write_bytes(data)
        self.share(f)
        i = self.item(f.name)
        r, got = self.req("GET", f"file/{i['id']}?save")
        self.assertEqual((r.status, got), (200, data))
        self.assertIn("filename*=UTF-8''", r.getheader("Content-Disposition"))
        r, got = self.req("GET", f"file/{i['id']}", headers={"Range": "bytes=100-199"})
        self.assertEqual((r.status, got), (206, data[100:200]))

    def test_folder_and_zip(self):
        d = self.dir / "Project"
        (d / "sub").mkdir(parents=True)
        (d / "sub/a.txt").write_text("hello")
        other = self.dir / "note.txt"
        other.write_text("note")
        self.share(d, other)
        self.item("note.txt")
        i = self.item("Project.zip")
        z = zipfile.ZipFile(io.BytesIO(self.req("GET", f"file/{i['id']}?save")[1]))
        self.assertEqual(z.read("Project/sub/a.txt"), b"hello")
        everything = zipfile.ZipFile(io.BytesIO(self.req("GET", "all.zip")[1]))
        self.assertIsNone(everything.testzip())
        self.assertEqual(everything.read("note.txt"), b"note")

    def test_receive_large_file(self):
        data = os.urandom(1_000_000) * 150
        t = time.time()
        r, _ = self.req("PUT", "upload?name=" + quote("Vidéo 1.mov"), data)
        print(f"\n150 MB received in {time.time() - t:.1f}s on this PC")
        self.assertEqual(r.status, 200)
        self.assertEqual(hashlib.sha256((self.inbox / "Vidéo 1.mov").read_bytes()).digest(), hashlib.sha256(data).digest())

    def test_same_name_is_kept_apart(self):
        for n in (b"one", b"two"):
            self.assertEqual(self.req("PUT", "upload?name=IMG_1.JPG", n)[0].status, 200)
        self.assertEqual((self.inbox / "IMG_1.JPG").read_bytes(), b"one")
        self.assertEqual((self.inbox / "IMG_1 (2).JPG").read_bytes(), b"two")

    def test_shortcuts_form(self):
        b = "XBOUNDX"
        body = (f'--{b}\r\nContent-Disposition: form-data; name="file"; filename="IMG_é.HEIC"\r\nContent-Type: image/heic\r\n\r\n').encode() + b"heic\r\ndata" + \
               f'\r\n--{b}\r\nContent-Disposition: form-data; name="file"\r\n\r\nhttps://example.com\r\n--{b}--\r\n'.encode()
        r, text = self.req("POST", "upload?device=iPhone", body, {"Content-Type": f"multipart/form-data; boundary={b}"})
        self.assertEqual((r.status, text), (200, b"Sent 2"))
        self.assertEqual((self.inbox / "IMG_é.HEIC").read_bytes(), b"heic\r\ndata")

    def test_hostile_names(self):
        for raw in ["../../evil.txt", "..\\..\\evil.txt", "C:\\Windows\\evil.txt", "CON", "nul.txt", "a:stream", "...", "x" * 400 + ".txt", "photo\u202egpj.exe", " .. "]:
            r, name = self.req("PUT", "upload?name=" + quote(raw), b"x")
            self.assertEqual(r.status, 200, raw)
            name = name.decode()
            self.assertTrue((self.inbox / name).is_file(), raw)
            self.assertFalse(re.search(r'[\\/:\u202e]', name), name)
            self.assertNotIn(name.split(".")[0].upper(), ("CON", "NUL"))
        self.assertEqual([p for p in self.dir.rglob("*evil*") if p.parent != self.inbox], [])

    def test_broken_upload_leaves_nothing(self):
        s = socket.create_connection(("127.0.0.1", PORT))
        s.sendall(f"PUT /{self.key}/upload?name=broken.bin HTTP/1.1\r\nHost: x\r\nContent-Length: 1000000\r\n\r\n".encode() + b"x" * 5000)
        time.sleep(0.5)
        s.close()
        time.sleep(1)
        self.assertEqual([p.name for p in self.inbox.iterdir() if "broken" in p.name or p.suffix == ".part"], [])

    def part(self, uid, data, offset, size, name="Big video.mov"):
        r, body = self.req("PUT", f"upload?name={quote(name)}&id={uid}&size={size}&offset={offset}", data)
        return r.status, body

    def break_off(self, uid, data, size, close=True):
        """Starts an upload and stops part way, like a phone that loses Wi-Fi."""
        s = socket.create_connection(("127.0.0.1", PORT), 5)
        s.sendall(f"PUT /{self.key}/upload?name=Big%20video.mov&id={uid}&size={size}&offset=0 HTTP/1.1\r\nHost: x\r\nContent-Length: {size}\r\n\r\n".encode() + data)
        time.sleep(0.5)
        if close:
            s.close()
        return s

    def progress(self, uid):
        return json.loads(self.req("GET", f"upload/{uid}")[1])

    def test_broken_upload_continues(self):
        data = os.urandom(20_000_000)
        for n, close in enumerate((True, False)):  # a clean break, then a connection that hangs
            uid = f"resume{n}".ljust(32, "a")
            s = self.break_off(uid, data[:7_000_000], len(data), close)
            at = self.progress(uid)
            self.assertEqual(at, {"received": 7_000_000, "done": False})
            self.assertEqual(self.part(uid, b"x", 5, len(data))[0], 409)
            status, body = self.part(uid, data[at["received"]:], at["received"], len(data))
            self.assertEqual((status, json.loads(body)["done"]), (200, True))
            s.close()
            name = "Big video.mov" if n == 0 else "Big video (2).mov"
            self.assertEqual((self.inbox / name).read_bytes(), data)
            self.assertTrue(self.progress(uid)["done"])
            self.assertEqual(self.part(uid, b"", len(data), len(data))[0], 200)  # a repeated last request adds nothing
        self.assertFalse((self.inbox / "Big video (3).mov").exists())

    def test_upload_parts_are_checked(self):
        self.assertEqual(self.part("short", b"x", 0, 1)[0], 400)
        self.assertEqual(self.part("../" + "a" * 20, b"x", 0, 1)[0], 400)
        self.assertEqual(self.part("b" * 32, b"x", -1, 1)[0], 400)
        self.assertEqual(self.part("c" * 32, b"xyz", 0, 1)[0], 400)  # more than announced
        self.assertEqual(self.part("d" * 32, b"", 0, 0, "empty.txt")[0], 200)
        self.assertEqual((self.inbox / "empty.txt").read_bytes(), b"")

    @unittest.skipIf(not shutil.which("ffmpeg") or os.environ.get("CI"), "needs ffmpeg and a desktop edition of Windows")
    def test_video_preview(self):
        f = self.dir / "clip.mp4"
        subprocess.run(["ffmpeg", "-loglevel", "error", "-f", "lavfi", "-i", "testsrc=s=640x360:d=2", "-pix_fmt", "yuv420p", str(f)], check=True)
        self.share(f)
        i = self.item("clip.mp4")
        self.assertEqual(i["kind"], "video")
        r, jpg = self.req("GET", f"thumb/{i['id']}")
        self.assertEqual((r.status, jpg[:2]), (200, b"\xff\xd8"))
        r, _ = self.req("GET", f"file/{i['id']}", headers={"Range": "bytes=0-1"})
        self.assertEqual((r.status, r.getheader("Content-Type")), (206, "video/mp4"))

    def test_text(self):
        self.assertEqual(self.req("POST", "text", "Hëllo".encode())[0].status, 200)
        self.assertEqual(self.req("POST", "text", b"  ")[0].status, 400)
        self.assertEqual(self.req("POST", "text", b"a" * 1_100_000)[0].status, 400)

    def test_key_is_required(self):
        for path in ("items", "events", "all.zip", "app.js"):
            self.assertEqual(self.req("GET", path, key="A" * 22)[0].status, 404)
        self.assertEqual(self.req("PUT", "upload?name=a", b"x", key="A" * 22)[0].status, 404)
        self.assertEqual(self.req("GET", "file/nope")[0].status, 404)

    def test_live_update(self):
        c = http.client.HTTPConnection("127.0.0.1", PORT, timeout=10)
        c.request("GET", f"/{self.key}/events", headers=UA)
        r = c.getresponse()
        self.assertEqual(r.readline(), b"data: changed\n")
        f = self.dir / "live.txt"
        f.write_text("x")
        self.share(f)
        r.readline()
        self.assertEqual(r.readline(), b"data: changed\n")
        c.close()

    def test_pairing_guesses_lock(self):
        form = {"Content-Type": "application/x-www-form-urlencoded"}
        got = [self.root("POST", "/pair", "code=wrong", form).getheader("Location") for _ in range(6)]
        self.assertEqual(got, ["/?wrong"] * 4 + ["/?locked"] * 2)
        self.assertEqual(self.root("GET", "/").status, 200)

    def test_listens_on_this_pc_only_until_allowed(self):
        out = subprocess.run(["netstat", "-ano", "-p", "TCP"], capture_output=True, text=True).stdout
        self.assertEqual(re.findall(rf"(\S+):{PORT}\s+\S+\s+LISTENING", out), ["127.0.0.1"])


unittest.main(verbosity=2)
