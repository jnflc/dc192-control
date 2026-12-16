"""Fills a TEST instance of the Windows or iPad app with example devices, scenes and a chase (for screenshots).

    python tools/demo_data.py http://127.0.0.1:19210/mcp KEY
"""
import json, sys, time, urllib.request


def fill(url, key):
    def call(tool, **args):
        body = json.dumps({"jsonrpc": "2.0", "id": 1, "method": "tools/call", "params": {"name": tool, "arguments": args}}).encode()
        for _ in range(60):
            try:
                with urllib.request.urlopen(urllib.request.Request(url, body, {
                        "Content-Type": "application/json", "Accept": "application/json", "Authorization": "Bearer " + key}), timeout=10) as r:
                    res = json.loads(r.read())["result"]
                break
            except OSError:
                time.sleep(1)
        else:
            raise SystemExit("the app does not answer")
        assert not res["isError"], res

    for i, name in enumerate(["Bühne links", "Bühne rechts"]):
        call("save_device", name=name, layout="RGBWRGBW", address=1 + 16 * i)
    call("save_device", name="Nebel", layout="X", address=33, channel_info=[{"channel": 1, "name": "Nebel", "on": 200, "off": 0}])
    looks = [("#FF0000", "#FF8000"), ("#0000FF", "#00FFFF"), ("#00FF00", "#FFFF00"), ("#FF00FF", "#8000FF"), ("#FFFFFF", "#FFC080")]
    call("set_scenes", scenes=[{"bank": 1, "scene": n + 1, "start": "black", "devices": [
        {"device": "Bühne links", "segment_colors": list(c)}, {"device": "Bühne rechts", "segment_colors": list(reversed(c))}]} for n, c in enumerate(looks)])
    call("set_chase", chase=1, steps=[{"bank": 1, "scene": n} for n in (1, 2, 3, 4)])


if __name__ == "__main__":
    fill(*sys.argv[1:3])
