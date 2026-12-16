"""Screenshots of every page of the iPad app in the simulator, with example devices and scenes (macOS, used by CI).

    python3 tools/ios_screens.py path/to/DC192.app OUTPUT_DIR
"""
import json, os, secrets, subprocess, sys, time

from demo_data import fill

APP, OUT = sys.argv[1:3]
BUNDLE, KEY = "de.dc192.control", secrets.token_hex(24)
PAGES = ["scenes", "devices", "chases", "live", "console", "connection", "help", "send", "nobridge"]
TARGETS = [("ipad11", ("iPad Pro 11", "iPad Air 11"), PAGES, "light"), ("ipad11-dark", ("iPad Pro 11", "iPad Air 11"), ["scenes", "console"], "dark"),
           ("iphone", ("iPhone",), ["scenes", "devices", "console", "send"], "light")]
os.makedirs(OUT, exist_ok=True)


def sim(*a, env=None, check=True):
    return subprocess.run(["xcrun", "simctl", *a], check=check, capture_output=True, text=True, env={**os.environ, **(env or {})}).stdout


def launch(page):
    sim("terminate", udid, BUNDLE, check=False)
    sim("launch", udid, BUNDLE, env={"SIMCTL_CHILD_DC192_MCP_TOKEN": KEY, "SIMCTL_CHILD_DC192_PAGE": page})


booted = None
for label, names, pages, look in TARGETS:
    found = [d["udid"] for r, l in sorted(json.loads(sim("list", "devices", "available", "-j"))["devices"].items(), reverse=True)
             if "iOS" in r for n in names for d in l if d["name"].startswith(n)]
    if not found: print("no simulator for", label); continue
    udid = found[0]
    if booted != udid:
        if booted: sim("shutdown", booted)
        sim("boot", udid); sim("bootstatus", udid); sim("install", udid, APP)
        launch("scenes"); fill("http://127.0.0.1:19210/mcp", KEY); time.sleep(3)
        booted = udid
    sim("ui", udid, "appearance", look)
    for p in pages:
        launch(p); time.sleep(6)
        sim("io", udid, "screenshot", f"{OUT}/{label}-{p}.png")
        print("ok", label, p)
