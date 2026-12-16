#!/usr/bin/env python3
"""Builds the bridge firmware for both boards and writes the files the apps and the releases use.

    python build.py [c3] [s3]
    python build.py --usb c3        test build that leaves the USB pads to the PC, only to build/c3-usb/ (not for the console)

Run it in a terminal prepared by ESP-IDF v6.0.x (export.sh / export.ps1). Result in out/:
    dc192-bridge-<board>-app.bin      update over WLAN or Bluetooth
    dc192-bridge-<board>-merged.bin   first installation over USB, to offset 0
The files also go to .pio/build/<board>/, where the Windows app's project takes them from.
"""
import os
import pathlib
import subprocess
import sys

HERE = pathlib.Path(os.path.abspath(__file__)).parent   # not resolve(): it would undo a short "subst" drive on Windows
CHIPS = {"c3": "esp32c3", "s3": "esp32s3"}
SLOT = {"c3": 0x1E0000, "s3": 0x640000}


def build(board, usb=False):
    out = HERE / "build" / (board + "-usb" * usb)
    # idf.py keeps an existing configuration even if the defaults have changed
    cfg = out / "sdkconfig"
    if cfg.exists() and any(f.stat().st_mtime > cfg.stat().st_mtime for f in HERE.glob("sdkconfig.defaults*")):
        cfg.unlink()
    idf = [sys.executable, str(pathlib.Path(os.environ["IDF_PATH"]) / "tools" / "idf.py")]
    subprocess.run(idf + ["-B", str(out), "-D", f"SDKCONFIG={(out / 'sdkconfig').as_posix()}", "-D", f"IDF_TARGET={CHIPS[board]}",
                          "-D", f"DC192_KEEP_USB={int(usb)}", "build"],
                   cwd=HERE, check=True)
    app = (out / "dc192-bridge.bin").read_bytes()
    parts = (out / "partition_table" / "partition-table.bin").read_bytes()
    at = app.find(b"DC192-FW:")
    tag = app[at:app.index(b";", at) + 1].decode() if at >= 0 else ""
    if not tag.endswith(f":{board};"):
        sys.exit(f"{board}: version marker missing or for another board: {tag!r}")
    if parts != (HERE / "partitions" / f"released-{board}.bin").read_bytes():
        sys.exit(f"{board}: the partition table differs from the released one; an update would lose settings or not start")
    if len(app) > SLOT[board]:
        sys.exit(f"{board}: the app does not fit into its slot")
    if usb:
        print(f"{board}: {tag} {out / 'dc192-bridge.bin'}")
        return

    # Not the bootloader of this build: bridges updated over the air keep theirs, so there is only this one to support.
    boot = (HERE / "boot" / f"bootloader-{board}.bin").read_bytes()
    merged = bytearray()
    for offset, data in ((0, boot), (0x8000, parts), (0xE000, (HERE / "boot" / "boot_app0.bin").read_bytes()), (0x10000, app)):
        if len(merged) > offset:
            sys.exit(f"{board}: files overlap at {offset:#x}")
        merged += b"\xff" * (offset - len(merged)) + data
    dest = HERE / "out"
    dest.mkdir(exist_ok=True)
    (dest / f"dc192-bridge-{board}-app.bin").write_bytes(app)
    (dest / f"dc192-bridge-{board}-merged.bin").write_bytes(merged)
    pio = HERE / ".pio" / "build" / board
    pio.mkdir(parents=True, exist_ok=True)
    for name, data in (("firmware.bin", app), ("bootloader.bin", boot), ("partitions.bin", parts)):
        (pio / name).write_bytes(data)
    print(f"{board}: {tag} {len(app)} bytes, {100 * len(app) // SLOT[board]} % of the slot")


if __name__ == "__main__":
    usb = "--usb" in sys.argv
    boards = [a for a in sys.argv[1:] if a != "--usb"] or list(CHIPS)
    if any(b not in CHIPS for b in boards) or "IDF_PATH" not in os.environ:
        sys.exit(__doc__)
    for b in boards:
        build(b, usb)
