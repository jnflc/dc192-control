"""Screenshots of every page of the iPad app in the simulator, with example devices and scenes (macOS, used by CI).

    python3 tools/ios_screens.py path/to/DC192.app OUTPUT_DIR
"""
import json, os, secrets, subprocess, sys, time, urllib.request

APP, OUT = sys.argv[1:3]
BUNDLE, KEY = "de.dc192.control", secrets.token_hex(24)
PAGES = ["scenes", "devices", "chases", "live", "console", "connection", "help", "send", "nobridge"]
TARGETS = [("ipad11", ("iPad Pro 11", "iPad Air 11"), PAGES, "light"), ("ipad11-dark", ("iPad Pro 11", "iPad Air 11"), ["scenes", "console"], "dark"),
           ("iphone", ("iPhone",), ["scenes", "devices", "console", "send"], "light")]
os.makedirs(OUT, exist_ok=True)


def sim(*a, env=None, check=True):
    return subprocess.run(["xcrun", "simctl", *a], check=check, capture_output=True, text=True, env={**os.environ, **(env or {})}).stdout


def call(tool, **args):
    body = json.dumps({"jsonrpc": "2.0", "id": 1, "method": "tools/call", "params": {"name": tool, "arguments": args}}).encode()
    for _ in range(40):
        try:
            with urllib.request.urlopen(urllib.request.Request("http://127.0.0.1:19210/mcp", body, {
                    "Content-Type": "application/json", "Accept": "application/json", "Authorization": "Bearer " + KEY}), timeout=10) as r:
                res = json.loads(r.read())["result"]
            assert not res["isError"], res
            return
        except OSError:
            time.sleep(1)
    raise SystemExit("the app does not answer")


def launch(page):
    sim("terminate", udid, BUNDLE, check=False)
    sim("launch", udid, BUNDLE, env={"SIMCTL_CHILD_DC192_MCP_TOKEN": KEY, "SIMCTL_CHILD_DC192_PAGE": page})


def demo():
    for i, name in enumerate(["Bühne links", "Bühne rechts"]):
        call("save_device", name=name, layout="RGBWRGBW", address=1 + 16 * i)
    call("save_device", name="Nebel", layout="X", address=33, channel_info=[{"channel": 1, "name": "Nebel", "on": 200, "off": 0}])
    looks = [("#FF0000", "#FF8000"), ("#0000FF", "#00FFFF"), ("#00FF00", "#FFFF00"), ("#FF00FF", "#8000FF"), ("#FFFFFF", "#FFC080")]
    call("set_scenes", scenes=[{"bank": 1, "scene": n + 1, "start": "black", "devices": [
        {"device": "Bühne links", "segment_colors": list(c)}, {"device": "Bühne rechts", "segment_colors": list(reversed(c))}]} for n, c in enumerate(looks)])
    call("set_chase", chase=1, steps=[{"bank": 1, "scene": n} for n in (1, 2, 3, 4)])


booted = None
for label, names, pages, look in TARGETS:
    found = [d["udid"] for r, l in sorted(json.loads(sim("list", "devices", "available", "-j"))["devices"].items(), reverse=True)
             if "iOS" in r for n in names for d in l if d["name"].startswith(n)]
    if not found: print("no simulator for", label); continue
    udid = found[0]
    if booted != udid:
        if booted: sim("shutdown", booted)
        sim("boot", udid); sim("bootstatus", udid); sim("install", udid, APP)
        launch("scenes"); demo(); time.sleep(3)
        booted = udid
    sim("ui", udid, "appearance", look)
    for p in pages:
        launch(p); time.sleep(6)
        sim("io", udid, "screenshot", f"{OUT}/{label}-{p}.png")
        print("ok", label, p)
