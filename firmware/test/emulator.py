#!/usr/bin/env python3
"""Runs the firmware in Espressif's QEMU and checks it against what firmware 3.6.0 did. No board needed.

    python test/emulator.py --qemu <folder with qemu-system-riscv32 / -xtensa> --old c3=<3.6.0 app.bin> [--seed c3=<app.bin>]

Needs the test build (build/qemu-<board>, see README in this folder). What it covers: start under the bootloader of 3.6.0
with settings and image written by 3.6.0 (settings-3.6.0.bin), confirmation and automatic return after an update,
the HTTP API, updates forth and back, live mode over UDP, and on the S3 the command line over USB serial.
Not covered, because QEMU has neither: WLAN, Bluetooth, and the timing of the console link.
"""
import argparse
import binascii
import gzip
import http.client
import json
import pathlib
import re
import socket
import struct
import subprocess
import sys
import time

HERE = pathlib.Path(__file__).resolve().parent
FW = HERE.parent
BOARDS = {
    "c3": dict(qemu="qemu-system-riscv32", machine="esp32c3", size=4 << 20, app1=0x1F0000, spiffs=0x3D0000, http=18080, name="ESP32-C3"),
    "s3": dict(qemu="qemu-system-xtensa", machine="esp32s3", size=16 << 20, app1=0x650000, spiffs=0xC90000, http=18090, name="ESP32-S3"),
}
IMAGE = bytes((((a >> 7) * 31 + i * 7 + 1) & 255) for a in range(0, 65536, 128) for i in range(128))   # in the fixture
failed = []


def check(name, ok, info=""):
    print(("  ok    " if ok else "  FAIL  ") + name + ("" if ok else f"   {str(info)[:400]}"), flush=True)
    if not ok:
        failed.append(name)


def ota_entry(seq, state):
    return (struct.pack("<I20sII", seq, b"\xff" * 20, state, binascii.crc32(struct.pack("<I", seq), 0xFFFFFFFF) & 0xFFFFFFFF)).ljust(0x1000, b"\xff")


class Bridge:
    def __init__(self, board, qemu, work):
        self.b, self.board = BOARDS[board], board
        self.exe = next(p for p in pathlib.Path(qemu).rglob(self.b["qemu"] + "*") if p.stem == self.b["qemu"] or p.name == self.b["qemu"])
        self.flash = work / f"{board}.img"
        self.serial = work / f"{board}.serial"
        self.proc = None

    def make(self, app0, app1=None, boot1=False):
        f = bytearray(b"\xff" * self.b["size"])
        fixture = gzip.decompress((HERE / "settings-3.6.0.bin.gz").read_bytes())   # NVS 0x5000, then the two image slots
        parts = {0: (FW / "boot" / f"bootloader-{self.board}.bin").read_bytes(), 0x8000: (FW / "partitions" / f"released-{self.board}.bin").read_bytes(),
                 0x9000: fixture[:0x5000], 0xE000: (FW / "boot" / "boot_app0.bin").read_bytes(), 0x10000: app0, self.b["spiffs"]: fixture[0x5000:]}
        if app1:
            parts[self.b["app1"]] = app1
        if boot1:   # as left by the update function of 3.6.0: second slot chosen, state "new"
            parts[0xF000] = ota_entry(2, 0)
        for at, data in parts.items():
            f[at:at + len(data)] = data
        self.flash.write_bytes(f)

    def start(self):
        tcp = self.b["http"]
        serial = ["-serial", f"file:{self.serial}"] if self.board == "c3" else ["-serial", f"tcp:127.0.0.1:{tcp + 2},server=on,wait=off"]
        self.serial.unlink(missing_ok=True)
        self.proc = subprocess.Popen(
            [str(self.exe), "-M", self.b["machine"], "-accel", "tcg,thread=single", "-nographic", "-monitor", "none", "-drive", f"file={self.flash.as_posix()},if=mtd,format=raw",
             "-nic", f"user,model=open_eth,hostfwd=tcp:127.0.0.1:{tcp}-:80,hostfwd=udp:127.0.0.1:{tcp + 1}-:1920"] + serial,
            stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL)

    def stop(self):
        if self.proc:
            self.proc.kill()
            self.proc.wait()
            self.proc = None
            time.sleep(0.3)

    def req(self, method, path, body=None, headers=None, timeout=60):
        c = http.client.HTTPConnection("127.0.0.1", self.b["http"], timeout=timeout)
        try:
            c.request(method, path, body, headers or {})
            r = c.getresponse()
            return r.status, {k.lower(): v for k, v in r.getheaders()}, r.read()
        finally:
            c.close()

    def wait(self, seconds=40):
        end = time.time() + seconds
        while time.time() < end:
            try:
                return json.loads(self.req("GET", "/api/status", timeout=3)[2])
            except (OSError, http.client.HTTPException, ValueError):
                time.sleep(0.5)
        return None

    def log(self):
        return self.req("GET", "/api/log")[2].decode()

    def ota_states(self):
        f = self.flash.read_bytes()
        return [struct.unpack_from("<I20xI", f, 0xE000 + o) for o in (0, 0x1000)]


def test_update_path(br, new, seed):
    print(" after an update from 3.6.0")
    br.make(seed or new, new, boot1=True)
    br.start()
    st = br.wait()
    check("starts under the old bootloader", bool(st), br.serial.read_text(errors="replace")[-400:] if br.serial.exists() else "")
    if not st:
        return
    br.stop()
    check("not confirmed at once", br.ota_states()[1][1] == 1, br.ota_states())
    br.start()
    time.sleep(8)
    if br.board == "c3" and seed:
        check("power cut before the confirmation: 3.6.0 runs again", b"SEED-RUN app0" in br.serial.read_bytes(), br.serial.read_bytes()[-200:])
    check("new firmware marked as failed", br.ota_states()[1][1] == 4, br.ota_states())
    br.stop()
    br.make(seed or new, new, boot1=True)
    br.start()
    time.sleep(30)
    br.stop()
    check("not confirmed while no app has reached it", br.ota_states()[1][1] == 1, br.ota_states())
    br.make(seed or new, new, boot1=True)
    br.start()
    br.wait()
    time.sleep(18)
    log = br.log()
    check("confirms itself after 15 s once an app has reached it", "neue Firmware bestaetigt" in log, log)
    br.stop()
    check("state is valid", br.ota_states()[1][1] == 2, br.ota_states())
    br.start()
    check("keeps running after the next start", bool(br.wait()))


def test_settings(br):
    print(" settings and image of 3.6.0")
    st, cfg = br.wait(), json.loads(br.req("GET", "/api/config")[2])
    want = dict(board=br.b["name"], host="pult-test", ble_name='Bridge "Saal"', wifi=1, ble=0, ssid="Testnetz 5", pass_set=True, ap=0,
                ap_ssid="Notzugang", ap_pass_set=True, tx_gap=37, baud=38400, midi_pin=3, midi_pin_default=0 if br.board == "c3" else 17)
    check("all settings kept, same JSON", list(cfg.items()) == list(want.items()), cfg)
    keys = ("fw board board_key ota image_valid rx_packets rx_complete rx_idle_ms tx_state tx_pos tx_total wifi ip ssid ap_ip wifi_error rssi "
            "uptime_s heap reset host mac ble live ble_name").split()
    check("status has the same fields in the same order", list(st) == keys, st)
    check("status values", st["fw"] == "4.0.0" and st["board_key"] == br.board and st["tx_total"] == 513 and st["wifi"] == "sta" and
          st["ble"] == "off" and st["host"] == "pult-test" and re.fullmatch("([0-9A-F]{2}:){5}[0-9A-F]{2}", st["mac"]), st)
    s, h, b = br.req("GET", "/api/image")
    check("console image kept", s == 200 and b == IMAGE and h["content-type"] == "application/octet-stream" and
          h["content-disposition"] == "attachment; filename=dc192.bin", (s, h, len(b)))
    print("        free RAM in this test build:", st["heap"])


def test_http(br):
    print(" HTTP API")
    r = br.req
    cors = {"access-control-allow-origin": "*", "access-control-allow-methods": "GET,POST,PUT,OPTIONS", "access-control-allow-headers": "Content-Type"}

    def expect(name, answer, code, ctype, body, with_cors=True):
        s, h, b = answer
        ok = s == code and h.get("content-type") == ctype and b == body and all((h.get(k) == v) == with_cors for k, v in cors.items())
        check(name, ok, answer)

    page = (FW / "main" / "index.html").read_bytes()
    expect("web page", r("GET", "/"), 200, "text/html; charset=utf-8", page, False)
    expect("unknown address", r("GET", "/api/none"), 404, "text/plain", b"not found", False)
    expect("wrong method", r("GET", "/api/send"), 404, "text/plain", b"not found", False)
    expect("OPTIONS", r("OPTIONS", "/api/image"), 204, "text/html", b"")
    expect("receive", r("POST", "/api/receive"), 200, "text/plain", b"OK")
    expect("abort", r("POST", "/api/abort"), 200, "text/plain", b"OK")
    before = br.serial.stat().st_size if br.board == "c3" else 0
    expect("MIDI in the address", r("POST", "/api/midi?hex=90%2040+7F"), 200, "text/plain", b"3")
    expect("MIDI as text", r("POST", "/api/midi", "B0 07 64", {"Content-Type": "text/plain"}), 200, "text/plain", b"3")
    expect("MIDI as a form", r("POST", "/api/midi", "hex=C005", {"Content-Type": "application/x-www-form-urlencoded; charset=UTF-8"}), 200, "text/plain", b"2")
    if br.board == "c3":
        time.sleep(0.5)
        check("MIDI bytes at the output", br.serial.read_bytes()[before:] == bytes.fromhex("90407FB00764C005"), br.serial.read_bytes()[before:].hex())
    expect("scan not possible here", r("GET", "/api/scan"), 409, "text/plain; charset=utf-8", b"Suche fehlgeschlagen")
    s, _, b = r("GET", "/api/log")
    check("log", s == 200 and b"Start: Firmware 4.0.0:" in b and b.endswith(b"\r\n"), b[:300])

    form = {"Content-Type": "application/x-www-form-urlencoded"}
    expect("change settings", r("POST", "/api/config", "tx_gap=41&host=neu-1&ble_name=B%C3%BChne+1&pass=abc%2Bdef12", form), 200, "application/json", b'{"ok":true,"errors":[]}')
    c = json.loads(r("GET", "/api/config")[2])
    check("settings stored", c["tx_gap"] == 41 and c["host"] == "neu-1" and c["ble_name"] == "Bühne 1", c)
    expect("refused settings", r("POST", "/api/config?tx_gap=5000", "host=a_b&quatsch=1", form), 200, "application/json",
           '{"ok":false,"errors":["Sendepause: 0-1000 ms","Hostname: 1-31 Zeichen, nur Buchstaben, Ziffern und Bindestrich","Unbekannte Einstellung: quatsch"]}'.encode())
    expect("not both radios off", r("POST", "/api/config", "wifi=0&ble=0", form), 200, "application/json",
           b'{"ok":false,"errors":["WLAN und Bluetooth koennen nicht beide aus sein"]}')
    check("password not in the log", b"abc+def12" not in r("GET", "/api/log")[2] and b"pass = ***" in r("GET", "/api/log")[2])

    print(" image over HTTP")
    new = bytes((i * 13 + (i >> 8)) & 255 for i in range(65536))
    expect("too short", r("PUT", "/api/image", new[:-1]), 400, "text/plain", b"Abbild muss genau 65536 Byte haben")
    expect("too long", r("PUT", "/api/image", new + b"x" * 5000), 400, "text/plain", b"Abbild muss genau 65536 Byte haben")
    check("old image still there", r("GET", "/api/image")[2] == IMAGE)
    c = socket.create_connection(("127.0.0.1", br.b["http"]))
    c.sendall(b"PUT /api/image HTTP/1.1\r\nHost: x\r\nContent-Length: 65536\r\n\r\n" + new[:20000])
    time.sleep(1)
    c.close()
    check("broken upload: old image still there", r("GET", "/api/image")[2] == IMAGE)
    c = socket.create_connection(("127.0.0.1", br.b["http"]))
    c.sendall(b"PUT /api/image HTTP/1.1\r\nHost: x\r\nContent-Length: 65536\r\n\r\n" + new[:30000])
    time.sleep(12)   # weak signal: far more than the usual 5 s
    c.sendall(new[30000:])
    c.settimeout(20)
    answer = c.recv(4000)
    c.close()
    check("upload that stalls for 12 s", b"200 OK" in answer and r("GET", "/api/image")[2] == new, answer)
    t = time.time()
    ok = all(r("PUT", "/api/image", new[i:] + new[:i])[0] == 200 for i in range(1, 11))
    check("ten uploads in a row", ok and r("GET", "/api/image")[2] == new[10:] + new[:10])
    print(f"        {(time.time() - t) / 11:.2f} s per upload (emulator)")

    print(" sending to the console")
    expect("send", r("POST", "/api/send?gap=20"), 200, "text/plain", b"OK")
    expect("second send refused", r("POST", "/api/send"), 409, "text/plain", "Senden läuft bereits".encode())
    expect("image upload refused meanwhile", r("PUT", "/api/image", new), 400, "text/plain", b"Abbild muss genau 65536 Byte haben")
    r("POST", "/api/abort")
    time.sleep(1.5)
    s = json.loads(r("GET", "/api/status")[2])
    check("aborted", s["tx_state"] == 3 and 0 < s["tx_pos"] < 513, s)
    h0 = s["heap"]
    for _ in range(300):
        r("GET", "/api/status")
    h1 = json.loads(r("GET", "/api/status")[2])["heap"]
    check("no memory lost over 300 requests", h0 - h1 < 3000, (h0, h1))


def test_live(br):
    print(" live mode (UDP)")
    u = socket.socket(socket.AF_INET, socket.SOCK_DGRAM)
    u.settimeout(5)
    to = ("127.0.0.1", br.b["http"] + 1)
    before = br.serial.stat().st_size if br.board == "c3" else 0
    for data, name in ((b"DLK\x01\x00", "keep-alive"), (b"DLM\x02\x00\x90\x3c\x40", "MIDI"), (b"DLM\x02\x00\x90\x3c\x40", "repeated MIDI")):
        u.sendto(data, to)
        a = u.recv(100)
        check(name + " is acknowledged", len(a) == 10 and a[:3] == b"DLA" and a[3:5] == data[3:5] and a[5] == 1, a)
    if br.board == "c3":
        time.sleep(0.3)
        got = br.serial.read_bytes()[before:]
        check("played only once", got == b"\x90\x3c\x40", got.hex())
    check("status says live", json.loads(br.req("GET", "/api/status")[2])["live"] is True)


def test_updates(br, new, old, seed):
    print(" firmware updates")
    text = "text/plain; charset=utf-8"
    for name, data, want in (("text file", b"hello" * 2000, "Schreiben fehlgeschlagen: Wrong Magic Byte"),
                             ("damaged file", new[:200000] + b"\x55" + new[200001:], "Firmware abgelehnt: Could Not Activate The Firmware"),
                             ("cut file", new[:300000], "Firmware abgelehnt: Could Not Activate The Firmware"),
                             ("too big", new + b"\0" * (br.b["app1"] - 0x10000 - len(new) + 100), "Schreiben fehlgeschlagen: Not Enough Space")):
        if name == "too big" and br.board == "s3":
            continue
        s, h, b = br.req("POST", "/api/update", data, timeout=200)
        check(name + " refused", s == 400 and b.decode() == want and h["content-type"] == text, (s, b))
    c = socket.create_connection(("127.0.0.1", br.b["http"]))
    c.sendall(b"POST /api/update HTTP/1.1\r\nHost: x\r\nContent-Length: 900000\r\n\r\n" + new[:100000])
    time.sleep(2)
    c.close()
    time.sleep(1)
    check("broken update is noticed", "Update: abgebrochen" in br.log(), br.log())
    cfg = br.req("GET", "/api/config")[2]
    t = time.time()
    s, h, b = br.req("POST", "/api/update", new, timeout=200)
    check("update to this firmware", s == 200 and b.decode() == "OK, Bridge startet neu", (s, b))
    print(f"        {time.time() - t:.1f} s (emulator)")
    warm = br.board == "c3"   # QEMU does not reset the second core of the S3 (the 3.6.0 code crashes there in the same way)
    if not warm:
        br.stop()
        br.start()
    time.sleep(4)
    st = br.wait()
    check("new one runs, settings kept", st and st["reset"] == ("Neustart (Software)" if warm else "Einschalten") and
          br.req("GET", "/api/config")[2] == cfg, st)
    if warm:
        check("log survives the restart", "(vorher)" in br.log() and "geschrieben, starte neu" in br.log(), br.log())
    if old:
        for k in (1, 2):   # the first one also while this firmware is not confirmed yet
            s, h, b = br.req("POST", "/api/update", old, timeout=200)
            check("back to 3.6.0 is accepted", s == 200, (s, b))
        br.stop()
        a = br.ota_states()
        check("the bootloader will start 3.6.0", max(x[0] for x in a if x[0] != 0xFFFFFFFF) and old in br.flash.read_bytes(), a)


def test_back(br, new, seed):
    print(" back to the old Arduino firmware (its settings, image and update code, without WLAN)")
    br.make(new)
    br.start()
    br.wait()
    br.req("POST", "/api/config", "tx_gap=77&ap_ssid=Von+4.0", {"Content-Type": "application/x-www-form-urlencoded"})
    img = bytes(reversed(IMAGE))
    s1 = br.req("PUT", "/api/image", img)[0]
    s = br.req("POST", "/api/update", seed, timeout=200)
    br.stop()   # power cut instead of the restart: QEMU would go on executing code of the firmware before
    check("accepted", s1 == 200 and s[0] == 200, (s1, s))
    br.start()
    time.sleep(8)
    out = br.serial.read_bytes().decode(errors="replace")
    check("starts, knows the changed settings", '"tx_gap":77' in out and '"ap_ssid":"Von 4.0"' in out and "SEED-PASS geheim 123 notfall99" in out, out[-600:])
    check("knows the new image", f"SEED-IMG 1 {binascii.crc32(img):08x}" in out, out[-600:])
    check("runs from the other slot, confirmed", "SEED-RUN app1 state 2" in out, out[-600:])
    br.stop()
    br.start()
    time.sleep(8)
    check("stays after a power cut", "SEED-RUN app1 state 2" in br.serial.read_bytes().decode(errors="replace"))


def test_serial(br, new):
    print(" command line over USB serial")
    c = socket.create_connection(("127.0.0.1", br.b["http"] + 2))
    buf = b""

    def cmd(line, until=None, timeout=20):
        nonlocal buf
        if line is not None:
            c.sendall(line if isinstance(line, bytes) else line.encode() + b"\n")
        end = time.time() + timeout
        out = []
        while time.time() < end:
            while b"\n" in buf:
                l, buf = buf.split(b"\n", 1)
                l = l.rstrip(b"\r").decode(errors="replace")
                if l.startswith("# EV") and until != "# EV rxend":
                    continue
                out.append(l)
                if until is None or l.startswith(until):
                    return out
            c.settimeout(max(0.1, end - time.time()))
            try:
                buf += c.recv(65536)
            except OSError:
                break
        return out

    def getb():
        nonlocal buf
        n = int(cmd("GETB", "# IMGB")[-1][7:])
        c.settimeout(20)
        while len(buf) < n:
            buf += c.recv(65536)
        data, buf = buf[:n], buf[n:]
        return data if cmd(None) == ["# IMG END"] else None

    cmd(None, "nothing", 0.5)
    check("INFO", json.loads(cmd("INFO")[0][7:])["board_key"] == "s3")
    check("CFG", json.loads(cmd("CFG")[0][6:])["baud"] == 38400)
    check("SET", cmd("SET ble_name Bridge 2 Saal\r") == ["# OK set ble_name"] and json.loads(cmd("CFG")[0][6:])["ble_name"] == "Bridge 2 Saal")
    check("SET refused", cmd("SET baud 5") == ["# ERR set baud: Baudrate: 1200-250000"])
    check("unknown", cmd("FOO")[0].startswith("# ERR unknown (INFO CFG"))
    check("MIDI", cmd("MIDI 90 40 7F") == ["# OK midi 3"])
    raw = (FW.parent / "captures" / "dump_raw_stream.txt").read_bytes()
    want = (FW.parent / "captures" / "dump_2026-12-06.bin").read_bytes()
    check("RX", cmd("RX", "# OK rx")[-1] == "# OK rx")
    for i in range(0, len(raw), 4000):
        c.sendall(b"FEED " + raw[i:i + 4000].replace(b"\r", b"").replace(b"\n", b"") + b"\n")
        cmd(None, "# OK feed")
    st = json.loads(cmd("INFO", "# INFO")[-1][7:])
    check("recorded console transfer", st["rx_complete"] and st["rx_packets"] == 512, st)

    def get():
        lines = [l for l in cmd("GET", "# IMG END", 60) if l.startswith("P ")]
        return b"".join(bytes.fromhex(l[7:]) for l in lines), [l[2:6] for l in lines]
    data, addr = get()
    check("GET returns it byte for byte", data == want and addr == [f"{a:04X}" for a in range(0, 65536, 128)], len(data))
    new_img = bytes(reversed(want))
    ok = all(cmd(f"PUT {a:04X} {new_img[a:a + 128].hex().upper()}") == [f"# OK {a:04X}"] for a in range(0, 65536, 128))
    check("PUT", ok and get()[0] == new_img)
    check("PUT refused", cmd("PUT 0001 00") == ["# ERR put"])
    check("BIN", cmd("BIN") == ["# OK bin 2048"])
    check("GETB", getb() == new_img)
    ok = all(cmd(f"PUTB {a:X} 2048\n".encode() + want[a:a + 2048]) == [f"# OK {a:04X}"] for a in range(0, 65536, 2048))
    check("PUTB", ok and getb() == want)
    c.sendall(b"PUTB 0 2048\nabc")
    check("unfinished block", cmd(None) == ["# ERR bin: unvollstaendig"] and cmd("BIN") == ["# OK bin 2048"])
    check("SEND", cmd("SEND 0") == ["# OK send"] and cmd("SEND") == ["# ERR busy"] and cmd("ABORT") == ["# OK abort"])
    check("LOG", cmd("LOG", "# LOG END")[0].startswith("# L "))
    time.sleep(1.5)
    check("OTA", cmd(f"OTA BEGIN {len(new)}") == ["# OK ota begin"])
    ok = True
    for o in range(0, 20480, 512):
        ok = ok and cmd(f"OTA W {o:X} {new[o:o + 512].hex()}") == [f"# OK ota {o:X}"]
    check("OTA W", ok)
    check("OTA W at the wrong place", cmd("OTA W 0 00") == ["# ERR ota: Position 5000 erwartet"])
    check("OTA ABORT", cmd("OTA ABORT") == ["# OK ota abort"] and cmd("OTA END")[0].startswith("# ERR ota:"))
    check("OTA again", cmd(f"OTA BEGIN {len(new)}") == ["# OK ota begin"])
    ok = True
    for o in range(0, len(new), 2048):
        d = new[o:o + 2048]
        ok = ok and cmd(f"OTAB {o:X} {len(d)}\n".encode() + d) == [f"# OK ota {o:X}"]
    check("OTAB, whole firmware", ok)
    check("OTA END", cmd("OTA END") == ["# OK ota end"])
    br.stop()     # see test_updates
    br.start()
    br.wait()
    c.close()
    c = socket.create_connection(("127.0.0.1", br.b["http"] + 2))
    buf = b""
    cmd(None, "nothing", 0.5)
    check("FACTORY", cmd("FACTORY") == ["# OK factory"])
    c.close()
    br.stop()     # see test_updates
    br.start()
    br.wait()
    check("default settings", json.loads(br.req("GET", "/api/config")[2])["host"] == "dc192")


def files(values):
    return {k: pathlib.Path(v).read_bytes() for k, v in (x.split("=", 1) for x in values or [])}


def main():
    ap = argparse.ArgumentParser()
    ap.add_argument("--qemu", required=True)
    ap.add_argument("--old", action="append", metavar="c3=FILE")
    ap.add_argument("--seed", action="append", metavar="c3=FILE")
    ap.add_argument("--board", action="append", choices=list(BOARDS))
    ap.add_argument("--work", default=str(FW / "build"))
    a = ap.parse_args()
    old, seed = files(a.old), files(a.seed)
    for board in a.board or list(BOARDS):
        print(board)
        new = (FW / "build" / f"qemu-{board}" / "dc192-bridge.bin").read_bytes()
        br = Bridge(board, a.qemu, pathlib.Path(a.work))
        try:
            test_update_path(br, new, seed.get(board))
            test_settings(br)
            test_http(br)
            test_live(br)
            test_updates(br, new, old.get(board), seed.get(board))
            if board == "c3" and seed.get(board):
                br.stop()
                test_back(br, new, seed[board])
            if board == "s3":
                br.stop()
                br.make(new)
                br.start()
                br.wait()
                test_serial(br, new)
        finally:
            br.stop()
    print(f"{len(failed)} failed" if failed else "all passed")
    sys.exit(1 if failed else 0)


if __name__ == "__main__":
    main()
