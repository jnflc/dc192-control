"""Screenshots of every page of the iPad app in the simulator, with example devices and scenes (macOS, used by CI).

    python3 tools/ios_screens.py path/to/DC192.app OUTPUT_DIR
"""
import json, os, re, secrets, subprocess, sys, time

from demo_data import fill

APP, OUT = sys.argv[1:3]
BUNDLE, KEY = "de.dc192.control", secrets.token_hex(24)
PAGES = ["scenes", "overview", "select", "place", "chase", "devices", "chases", "chases-pick", "devices-pick", "live", "console", "connection", "help", "send", "nobridge", "reset", "cleared"]
# "cleared" empties two scenes for good, so it comes last on each device
TARGETS = [("ipad11-dark", ("iPad Pro 11", "iPad Air 11"), ["scenes", "select", "console"], "dark"), ("ipad11", ("iPad Pro 11", "iPad Air 11"), PAGES, "light"),
           ("iphone", ("iPhone 17", "iPhone 16", "iPhone"), ["scenes", "overview", "select", "place", "chase", "devices", "devices-pick", "chases-pick", "live", "console", "send", "reset", "cleared"], "light")]
os.makedirs(OUT, exist_ok=True)


def sim(*a, env=None, check=True):
    return subprocess.run(["xcrun", "simctl", *a], check=check, capture_output=True, text=True, env={**os.environ, **(env or {})}).stdout


def launch(page):
    sim("terminate", udid, BUNDLE, check=False)
    # the demo data counts as "not yet at the console"
    sim("launch", udid, BUNDLE, env={"SIMCTL_CHILD_DC192_MCP_TOKEN": KEY, "SIMCTL_CHILD_DC192_PAGE": page, "SIMCTL_CHILD_DC192_UNSENT": "1"})


booted = None
for label, names, pages, look in TARGETS:
    found = [d["udid"] for r, l in sorted(json.loads(sim("list", "devices", "available", "-j"))["devices"].items(), reverse=True)
             if "iOS" in r for n in names for d in l if d["name"].startswith(n)]
    if not found: print("no simulator for", label); continue
    udid, display = found[0], []
    if booted != udid:
        if booted: sim("shutdown", booted)
        sim("boot", udid); sim("bootstatus", udid); sim("install", udid, APP)
        launch("scenes"); fill("http://127.0.0.1:19210/mcp", KEY); time.sleep(3)
        booted = udid
    sim("ui", udid, "appearance", look)
    for p in pages:
        launch(p); time.sleep(6)
        for attempt in range(6):  # a freshly booted simulator refuses the first ones
            r = subprocess.run(["xcrun", "simctl", "io", udid, "screenshot", *display, f"{OUT}/{label}-{p}.png"], capture_output=True, text=True)
            if r.returncode == 0: break
            outer = re.search(r"(--display=\d+)\s+\S+ \(primary\)", r.stderr)  # models with two displays
            if outer: display = [outer[1]]
            print("retry", label, p, r.stderr.strip()[-200:], flush=True); time.sleep(10)
        else: raise SystemExit("no screenshot")
        print("ok", label, p, flush=True)
