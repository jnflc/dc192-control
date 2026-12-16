#!/usr/bin/env python3
"""Checks a real bridge over WLAN. It must not be plugged into a console: the test sends to it.

    python test/bridge.py <ip address> [--update <app.bin of the running firmware>] [--quick]

Works with 3.6.0 and 4.x, so both can be compared. Puts the console image and the changed settings back at the end.
--update also sends broken update files (they must be refused) and then installs the given file.
Not covered: Bluetooth and the RS-485 signals.
"""
import argparse
import http.client
import json
import pathlib
import re
import socket
import statistics
import sys
import time

TEXT = "text/plain; charset=utf-8"
FORM = {"Content-Type": "application/x-www-form-urlencoded"}
failed = []


def check(name, ok, info=""):
    print(("  ok    " if ok else "  FAIL  ") + name + ("" if ok else f"   {str(info)[:400]}"), flush=True)
    if not ok:
        failed.append(name)


def note(text):
    print("        " + text, flush=True)


def spread(v):
    v = sorted(v)
    return f"median {statistics.median(v):.1f} ms, 95 % {v[int(len(v) * .95)]:.1f} ms, max {v[-1]:.1f} ms"


class Bridge:
    def __init__(self, host):
        self.host = host

    def req(self, method, path, body=None, headers=None, timeout=30):
        c = http.client.HTTPConnection(self.host, 80, timeout=timeout)
        try:
            c.request(method, path, body, headers or {})
            r = c.getresponse()
            return r.status, r.read()
        finally:
            c.close()

    def status(self):
        return json.loads(self.req("GET", "/api/status")[1])

    def log(self):
        return self.req("GET", "/api/log")[1].decode(errors="replace")

    def raw(self, head, *parts, pause=0):
        c = socket.create_connection((self.host, 80), timeout=30)
        c.sendall(head.encode() + b"\r\nHost: x\r\n\r\n")
        for i, p in enumerate(parts):
            if i:
                time.sleep(pause)
            c.sendall(p)
        return c

    def again(self, what):
        """Waits until the bridge answers again after a connection was cut off."""
        t = time.time()
        time.sleep(1)
        while time.time() - t < 120:
            try:
                self.req("GET", "/api/status", timeout=3)
                break
            except (OSError, http.client.HTTPException):
                pass
        note(f"answers again {time.time() - t:.0f} s after the {what}")

    def wait(self, seconds=60):
        t = time.time()
        while time.time() - t < seconds:
            try:
                return self.status()
            except (OSError, http.client.HTTPException, ValueError):
                time.sleep(0.3)
        return None


def basics(b):
    print(" basics")
    st = b.status()
    note(f"{st['fw']}, signal {st['rssi']} dBm, up {st['uptime_s']} s, free RAM {st['heap']}, last start: {st['reset']}, Bluetooth {st['ble']}")
    check("connected to the home network", st["wifi"] == "sta" and st["ip"] == b.host, st)
    try:
        check("found by its name", socket.gethostbyname(st["host"] + ".local") == b.host)
    except OSError as e:
        check("found by its name", False, e)
    check("Bluetooth is visible", not re.search(r"^ .*nicht sichtbar", b.log(), re.M), b.log()[-600:])
    v = []
    for _ in range(200):
        t = time.perf_counter()
        b.status()
        v.append((time.perf_counter() - t) * 1000)
    note("status request: " + spread(v))
    s, nets = b.req("GET", "/api/scan")
    nets = json.loads(nets) if s == 200 else nets
    check("search for networks", s == 200 and any(n["ssid"] == st["ssid"] for n in nets), (s, nets))
    note(f"{len(nets)} networks, channels {sorted({n['ch'] for n in nets})}")
    check("still connected afterwards", b.status()["wifi"] == "sta")


def settings(b):
    print(" settings")
    old = json.loads(b.req("GET", "/api/config")[1])
    s, r = b.req("POST", "/api/config", "tx_gap=41", FORM)
    check("changed", s == 200 and json.loads(r)["ok"] and json.loads(b.req("GET", "/api/config")[1])["tx_gap"] == 41, r)
    check("refused", json.loads(b.req("POST", "/api/config", "tx_gap=5000", FORM)[1])["errors"] == ["Sendepause: 0-1000 ms"])
    b.req("POST", "/api/config", f"tx_gap={old['tx_gap']}", FORM)
    check("put back", json.loads(b.req("GET", "/api/config")[1]) == old)


def image(b, quick):
    print(" console image")
    s, keep = b.req("GET", "/api/image")
    check("read", s == 200 and len(keep) == 65536, s)
    if s != 200:
        return
    new = bytes((i * 13 + (i >> 8)) & 255 for i in range(65536))
    up, down, ok = [], [], True
    try:
        for i in range(3 if quick else 10):
            d = new[i:] + new[:i]
            t = time.perf_counter()
            ok = b.req("PUT", "/api/image", d)[0] == 200 and ok
            up.append((time.perf_counter() - t) * 1000)
            t = time.perf_counter()
            ok = b.req("GET", "/api/image")[1] == d and ok
            down.append((time.perf_counter() - t) * 1000)
        check("written and read back", ok)
        note("write: " + spread(up))
        note("read:  " + spread(down))
        have = d
        b.raw("PUT /api/image HTTP/1.1\r\nContent-Length: 65536", keep[:20000]).close()
        b.again("broken upload")
        check("broken upload changes nothing", b.req("GET", "/api/image")[1] == have)
        c = b.raw("PUT /api/image HTTP/1.1\r\nContent-Length: 65536", new[:30000], new[30000:], pause=4)
        check("upload that stalls for 4 s", b"200 OK" in c.recv(4000) and b.req("GET", "/api/image")[1] == new)
        c.close()
        print(" sending (into the void)")
        t = time.time()
        check("started", b.req("POST", "/api/send?gap=0")[0] == 200)
        check("second one refused", b.req("POST", "/api/send")[0] == 409)
        v = []
        while (st := b.status())["tx_state"] == 1 and time.time() - t < 90:
            t1 = time.perf_counter()
            b.status()
            v.append((time.perf_counter() - t1) * 1000)
            time.sleep(0.1)
        sec, want = time.time() - t, (512 * 278 + 19) * (10 if st["fw"].startswith("3.") else 11) / st_baud(b)   # 4.x: two stop bits
        check("complete, duration fits the baud rate", st["tx_state"] == 2 and st["tx_pos"] == 513 and want - 1 < sec < want * 1.06, (st, sec, want))
        note(f"{sec:.1f} s, calculated {want:.1f} s; status meanwhile: " + spread(v))
        b.req("POST", "/api/send?gap=50")
        time.sleep(1)
        b.req("POST", "/api/abort")
        time.sleep(1)
        check("abort", b.status()["tx_state"] == 3)
    finally:
        check("original image put back", b.req("PUT", "/api/image", keep)[0] == 200 and b.req("GET", "/api/image")[1] == keep)


def st_baud(b):
    return json.loads(b.req("GET", "/api/config")[1])["baud"]


def live(b, quick):
    print(" live mode (UDP)")
    u = socket.socket(socket.AF_INET, socket.SOCK_DGRAM)
    u.settimeout(1)
    u.connect((b.host, 1920))
    ble = b.status()["ble"]
    u.send(b"DLK\x00\x00")
    time.sleep(2)
    st = b.status()
    check("on, Bluetooth pauses", st["live"] and st["ble"] in ("paused", "off"), st)
    note(f"free RAM {st['heap']}")
    while True:   # late answers
        try:
            u.settimeout(0.3)
            u.recv(99)
        except OSError:
            break
    u.settimeout(0.5)
    v, lost, n = [], 0, 300 if quick else 1500
    for i in range(1, n + 1):
        q = bytes((i & 255, i >> 8))
        t = time.perf_counter()
        u.send(b"DLM" + q + bytes((0xB0, 119, i & 127)))
        try:
            while u.recv(99)[3:5] != q:
                pass
            v.append((time.perf_counter() - t) * 1000)
        except OSError:
            lost += 1
        time.sleep(0.02)
    check("answers", len(v) > n * .97, (lost, n))
    note(f"{lost} of {n} lost; round trip: " + spread(v))
    check("still live", b.status()["live"])
    t = time.time()
    while b.status()["live"] and time.time() - t < 90:
        time.sleep(2)
    time.sleep(3)
    st = b.status()
    check("ends by itself after a minute, Bluetooth is back", not st["live"] and st["ble"] == ble and 50 < time.time() - t < 75, (st, time.time() - t))
    note(f"free RAM {st['heap']}")


def endurance(b, quick):
    print(" many requests")
    h0 = b.status()["heap"]
    n, bad = 300 if quick else 2000, 0
    t = time.time()
    for i in range(n):
        try:
            bad += b.req("GET", ("/api/status", "/api/config", "/api/log", "/")[i % 4])[0] != 200
        except (OSError, http.client.HTTPException):
            bad += 1
    time.sleep(3)
    h1 = b.status()["heap"]
    check("all answered", bad == 0, bad)
    check("no memory lost", h0 - h1 < 3000, (h0, h1))
    note(f"{n / (time.time() - t - 3):.0f} per second, free RAM {h0} -> {h1}")


def update(b, app):
    print(" firmware update")
    before = b.status()
    for name, data in (("text file", b"hello" * 2000), ("cut file", app[:300000]), ("damaged file", app[:200000] + bytes((app[200000] ^ 85,)) + app[200001:])):
        s, r = b.req("POST", "/api/update", data, timeout=90)
        check(name + " refused", s == 400, (s, r))
        note(r.decode())
    c = b.raw(f"POST /api/update HTTP/1.1\r\nContent-Length: {len(app)}", app[:150000])
    time.sleep(1)
    c.close()
    b.again("broken update")
    check("broken update noticed", "Update: abgebrochen" in b.log().split("Start: ")[-1], b.log()[-300:])
    check("still the same start", b.status()["uptime_s"] >= before["uptime_s"])
    install(b, app)


def install(b, app):
    cfg, img = b.req("GET", "/api/config")[1], b.req("GET", "/api/image")[1]
    want = re.search(rb"DC192-FW:([^:]+):", app)[1].decode()
    t = time.time()
    s, r = b.req("POST", "/api/update", app, timeout=90)
    check("accepted", s == 200, (s, r))
    note(f"{time.time() - t:.1f} s")
    time.sleep(2)
    t = time.time()
    st = b.wait()
    check("runs: " + want, st and st["fw"] == want and st["reset"] == "Neustart (Software)", st)
    note(f"back after {time.time() - t + 2:.1f} s")
    check("settings and image kept", b.req("GET", "/api/config")[1] == cfg and b.req("GET", "/api/image")[1] == img)
    check("log is readable", "\ufffd" not in b.log(), b.log()[:300])
    if want[0] != "3":
        time.sleep(17)
        check("confirmed itself", "neue Firmware bestaetigt" in b.log(), b.log()[-300:])


def main():
    ap = argparse.ArgumentParser()
    ap.add_argument("host")
    ap.add_argument("--update")
    ap.add_argument("--install", help="only install this file")
    ap.add_argument("--quick", action="store_true")
    a = ap.parse_args()
    b = Bridge(a.host)
    if a.install:
        install(b, pathlib.Path(a.install).read_bytes())
    else:
        basics(b)
        settings(b)
        image(b, a.quick)
        live(b, a.quick)
        endurance(b, a.quick)
        if a.update:
            update(b, pathlib.Path(a.update).read_bytes())
    print(f"{len(failed)} failed: {failed}" if failed else "all passed")
    sys.exit(1 if failed else 0)


main()
