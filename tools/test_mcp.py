"""Checks the MCP server of the Windows or iPad app against a running TEST instance (it edits scenes and devices).

    python tools/test_mcp.py http://127.0.0.1:19210/mcp KEY
"""
import json, sys, time, urllib.error, urllib.request

URL, KEY = sys.argv[1:3]
NEW = "2026-07-28"
META = {"io.modelcontextprotocol/protocolVersion": NEW, "io.modelcontextprotocol/clientCapabilities": {}}


def http(body, headers=None, key=KEY, method="POST", url=URL):
    h = {"Content-Type": "application/json", "Accept": "application/json, text/event-stream", **(headers or {})}
    if key: h["Authorization"] = "Bearer " + key
    data = None if body is None else body.encode() if isinstance(body, str) else json.dumps(body).encode()
    try:
        with urllib.request.urlopen(urllib.request.Request(url, data, h, method=method), timeout=20) as r: status, raw = r.status, r.read()
    except urllib.error.HTTPError as e: status, raw = e.code, e.read()
    return status, json.loads(raw) if raw else None


def new(method, name=None, meta=META, headers=None, **params):
    h = {"MCP-Protocol-Version": NEW, "Mcp-Method": method, **({"Mcp-Name": name} if name else {}), **(headers or {})}
    return http({"jsonrpc": "2.0", "id": 1, "method": method, "params": {**({"name": name} if name else {}), **params, "_meta": meta}}, h)


def call(tool, **args):
    status, r = http({"jsonrpc": "2.0", "id": 7, "method": "tools/call", "params": {"name": tool, "arguments": args}}, {"MCP-Protocol-Version": "2025-11-25"})
    assert status == 200 and r["id"] == 7, (status, r)
    text = r["result"]["content"][0]["text"]
    return (None, text) if r["result"]["isError"] else (json.loads(text), None)


def good(tool, **args):
    r, e = call(tool, **args)
    assert e is None, (tool, e)
    return r


def bad(part, tool, **args):
    r, e = call(tool, **args)
    assert e and part in e, (tool, part, r, e)


def check(name, ok, info=""):
    print("ok  " if ok else "FAIL", name, "" if ok else info)
    if not ok: check.failed += 1


check.failed = 0

for _ in range(60):
    try: http(None, method="GET"); break
    except OSError: time.sleep(1)

# ----- protocol -----
def code(r): return r[0], (r[1] or {}).get("error", {}).get("code")
check("no key", http({}, key=None)[0] == 401)
check("wrong key", http({}, key="x" * len(KEY))[0] == 401)
check("web page", http({}, {"Origin": "https://example.com"})[0] == 403)
check("GET", http(None, method="GET")[0] == 405)
check("wrong path", http({}, url=URL + "x")[0] == 404)
check("bad json", code(http("{nope")) == (400, -32700))
check("notification", http({"jsonrpc": "2.0", "method": "notifications/initialized"}) == (202, None))
for v in ("2025-03-26", "2025-06-18", "2025-11-25"):
    r = http({"jsonrpc": "2.0", "id": "a", "method": "initialize", "params": {"protocolVersion": v, "capabilities": {}}})
    check("initialize " + v, r[0] == 200 and r[1]["id"] == "a" and r[1]["result"]["protocolVersion"] == v and "tools" in r[1]["result"]["capabilities"], r)
r = new("server/discover")
check("discover", r[0] == 200 and r[1]["result"]["supportedVersions"] == [NEW] and r[1]["result"]["resultType"] == "complete", r)
r = new("tools/list")
tools = [t["name"] for t in r[1]["result"]["tools"]]
check("tools", len(tools) == 11 and r[1]["result"]["cacheScope"] == "private", tools)
check("name mismatch", code(new("tools/call", "undo", headers={"Mcp-Name": "x"}, arguments={})) == (400, -32020))
check("future version", code(new("tools/list", meta={**META, "io.modelcontextprotocol/protocolVersion": "2099-01-01"}, headers={"MCP-Protocol-Version": "2099-01-01"})) == (400, -32022))
check("no meta", code(http({"jsonrpc": "2.0", "id": 1, "method": "tools/list"}, {"MCP-Protocol-Version": NEW, "Mcp-Method": "tools/list"})) == (400, -32602))
check("unknown method", code(new("foo/bar")) == (404, -32601))
check("unknown tool", code(new("tools/call", "nö", headers={"Mcp-Name": "=?base64?bsO2?="}, arguments={})) == (400, -32602))

# ----- tools -----
start = good("get_overview")
B = next(b for b in range(30, 0, -1) if str(b) not in start["recorded_scenes_by_bank"])
free = next(c for c in range(1, 13) if str(c) not in start["chases"])
S = lambda n: {"bank": B, "scene": n}
steps = 0
good("save_device", name="Test Bar", layout="RGBWRGBW", address=150, group="Testgruppe"); steps += 1
good("save_device", name="Test Nebel", layout="XDRGBL", address=160, group="Testgruppe", channel_info=[
    {"channel": 1, "name": "Nebel", "on": 200, "off": 10}, {"channel": 6, "name": "Programm", "options": [{"name": "Aus", "value": 0}, {"name": "Sound", "value": 100}]}]); steps += 1
good("set_scenes", scenes=[
    {**S(1), "start": "black", "devices": [{"device": "test bar", "segment_colors": ["#FF0000", "#FFFFFF"], "brightness": 50}]},
    {**S(2), "copy_from": S(1), "devices": [{"device": "Testgruppe", "color": "#0000FF", "brightness": 20, "values": {"Nebel": "on", "Programm": "Sound"}}], "channels": {"192": 7}},
    {**S(3), "start": "black", "devices": [{"device": "Test Nebel", "off": True}]}]); steps += 1
a, b, c, d = good("get_scenes", scenes=[S(1), S(2), S(3), S(4)])["scenes"]
dev = lambda s, n: next(x for x in s["devices"] if x["device"] == n)
check("segments, white channel, scaled", dev(a, "Test Bar")["segment_colors"] == ["#800000", "#808080"], a)
check("group", dev(b, "Test Bar")["segment_colors"] == ["#000033", "#000033"] and dev(b, "Test Nebel")["color"] == "#0000FF", b)
check("named values", dev(b, "Test Nebel")["values"] == {"Nebel": "on", "Helligkeit": 51, "Programm": "Sound"}, b)
check("raw channel", b["channels_without_device"] == {"192": 7} if "channels_without_device" in b else any(192 >= x["address"] and x["address"] + x["channels"] > 192 for x in start["devices"]), b)
check("off value", dev(c, "Test Nebel")["values"]["Nebel"] == "off", c)
check("empty scene", d == {**S(4), "recorded": False}, d)
r = good("set_chase", chase=free, steps=[S(1), S(2), S(5)]); steps += 1
check("chase warns", r["warning_empty_scenes"] == [S(5)], r)
good("set_console_settings", midi_channel=9, fade="pan_tilt", joystick=[{"fixture": 3, "axis": "pan", "channel": 2, "fine_channel": 4, "reverse": True}]); steps += 1
o = good("get_overview")
check("overview", o["chases"][str(free)] == [S(1), S(2), S(5)] and o["recorded_scenes_by_bank"][str(B)] == [1, 2, 3]
      and o["console_settings"]["midi_channel"] == 9 and o["console_settings"]["fade"] == "pan_tilt"
      and {"fixture": 3, "axis": "pan", "channel": 2, "fine_channel": 4, "reverse": True} in o["console_settings"]["joystick"], o)
good("delete_device", name="Test Bar"); steps += 1
bad("There is no device", "set_scenes", scenes=[{**S(6), "channels": {"1": 1}}, {**S(7), "devices": [{"device": "Nix", "color": "#FFFFFF"}]}])
check("all or nothing", good("get_scenes", scenes=[S(6)])["scenes"][0]["recorded"] is False)
bad("1 to 30", "set_scenes", scenes=[{"bank": 31, "scene": 1}])
bad("0 to 255", "set_scenes", scenes=[{**S(1), "channels": {"1": 256}}])
bad("use #RRGGBB", "set_scenes", scenes=[{**S(1), "devices": [{"device": "Test Nebel", "color": "rot"}]}])
bad("Available: Nebel", "set_scenes", scenes=[{**S(1), "devices": [{"device": "Test Nebel", "values": {"Foo": 1}}]}])
bad("Options: Aus, Sound", "set_scenes", scenes=[{**S(1), "devices": [{"device": "Test Nebel", "values": {"Programm": "x"}}]}])
bad("only R G B", "save_device", name="Test X", layout="RGBQ")
bad("last channel is 192", "save_device", name="Test X", layout="RGBW", address=190)
bad("scenes is missing", "get_scenes")
if not start["live_allowed"]: bad("switched off", "play_live", bank=1)
for _ in range(steps): good("undo")
check("undo restores everything", good("get_overview") == start)

print("FAILED:" if check.failed else "all passed", check.failed or "")
sys.exit(bool(check.failed))
