"""Command line tool for the DC-192 bridge (firmware v2, serial 921600 baud).

  python dc192_link.py COM6 info
  python dc192_link.py COM6 read  out.bin      # console: F2+F3+SCENE1 at power-on, then hold SCENE7+8
  python dc192_link.py COM6 write image.bin    # console: F2+F3+SCENE2 at power-on ("rEAd" blinks)
  python dc192_link.py COM6 get   out.bin      # image currently held by the bridge
  python dc192_link.py COM6 put   image.bin    # load image into the bridge only
"""
import json
import sys
import time

import serial


class Bridge:
    def __init__(self, port):
        self.ser = serial.Serial()
        self.ser.port = port
        self.ser.baudrate = 921600
        self.ser.timeout = 0.1
        self.ser.dtr = False
        self.ser.rts = False
        self.ser.open()
        time.sleep(0.2)
        self.ser.read(65536)
        self.buf = b""

    def lines(self, timeout):
        end = time.time() + timeout
        while time.time() < end:
            self.buf += self.ser.read(65536)
            while b"\n" in self.buf:
                ln, self.buf = self.buf.split(b"\n", 1)
                yield ln.decode("latin1").rstrip("\r")

    def cmd(self, line, expect, timeout=5.0):
        self.ser.write((line + "\n").encode())
        for ln in self.lines(timeout):
            if ln.startswith(expect) or ln.startswith("# ERR"):
                return ln
        raise TimeoutError(f"no answer to {line.split(' ')[0]}")

    def info(self):
        return json.loads(self.cmd("INFO", "# INFO ")[7:])

    def get(self):
        img = bytearray(65536)
        n = 0
        self.ser.write(b"GET\n")
        for ln in self.lines(20):
            if ln.startswith("P "):
                a = int(ln[2:6], 16)
                img[a:a + 128] = bytes.fromhex(ln[7:263])
                n += 1
            elif ln == "# IMG END":
                break
        if n != 512:
            raise RuntimeError(f"incomplete image ({n}/512)")
        return bytes(img)

    def put(self, img):
        assert len(img) == 65536
        for a in range(0, 65536, 128):
            r = self.cmd(f"PUT {a:04X} {img[a:a + 128].hex().upper()}", f"# OK {a:04X}")
            if r.startswith("# ERR"):
                raise RuntimeError(r)


def main():
    port, action = sys.argv[1], sys.argv[2]
    b = Bridge(port)
    if action == "info":
        print(json.dumps(b.info(), indent=1))
    elif action == "get":
        open(sys.argv[3], "wb").write(b.get())
    elif action == "put":
        b.put(open(sys.argv[3], "rb").read())
        print("ok")
    elif action == "read":
        b.cmd("RX", "# OK rx")
        print("Waiting for the console dump (hold SCENE 7 + SCENE 8) ...")
        last = -1
        while True:
            st = b.info()
            if st["rx_packets"] != last:
                last = st["rx_packets"]
                print(f"  {last}/512")
            if st["rx_complete"]:
                break
            time.sleep(0.5)
        open(sys.argv[3], "wb").write(b.get())
        print("saved", sys.argv[3])
    elif action == "write":
        b.put(open(sys.argv[3], "rb").read())
        b.cmd("SEND 50", "# OK send")
        while True:
            time.sleep(1)
            st = b.info()
            print(f"  {st['tx_pos']}/{st['tx_total']}")
            if st["tx_state"] in (2, 3):
                print("done" if st["tx_state"] == 2 else "aborted")
                break
    else:
        print(__doc__)


if __name__ == "__main__":
    main()
