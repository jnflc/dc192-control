"""Background serial logger for the DC-192 bridge.

Reads the ESP32-S3 UART console into a log file and forwards commands that are
appended to a command file (one per line). Usage:
    python serial_logger.py COM6 <logfile> <cmdfile>
"""
import os
import sys
import time

import serial

port, logpath, cmdpath = sys.argv[1], sys.argv[2], sys.argv[3]
ser = serial.Serial(port, int(os.environ.get("BAUD", "921600")), timeout=0.05)
ser.dtr = False
ser.rts = False
open(cmdpath, "a").close()
cmd_pos = os.path.getsize(cmdpath)
buf = b""
with open(logpath, "a", encoding="utf-8", buffering=1) as log:
    log.write(f"=== logger start {time.strftime('%H:%M:%S')}\n")
    while True:
        data = ser.read(65536)
        if data:
            buf += data
            *lines, buf = buf.split(b"\n")
            for ln in lines:
                log.write(f"{time.strftime('%H:%M:%S')} {ln.decode('utf-8', 'replace').rstrip()}\n")
        size = os.path.getsize(cmdpath)
        if size > cmd_pos:
            with open(cmdpath, "rb") as f:
                f.seek(cmd_pos)
                chunk = f.read()
            cmd_pos = size
            for c in chunk.splitlines():
                c = c.strip()
                if c == b"__quit__":
                    sys.exit(0)
                if c:
                    ser.write(c + b"\n")
                    log.write(f"{time.strftime('%H:%M:%S')} >> {c.decode()[:80]}\n")
