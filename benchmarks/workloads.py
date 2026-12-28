"""Isolated BACnet reads and synthetic offline inputs for run.py."""

import csv
import datetime as dt
import math
import re
import select
import socket
import struct
import time


LOOPBACK = "127.0.0.1"
PRESETS = {"small": "lab-10-vendors", "large": "campus-250"}
OFFLINE = ("replay", "forecast", "scenario")


def fixture(path, count):
    start = dt.datetime(2026, 7, 1, tzinfo=dt.timezone.utc)
    with path.open("w", newline="") as f:
        writer = csv.writer(f)
        writer.writerow(("timestamp", "point", "value", "unit", "quality"))
        for i in range(count):
            stamp = (start + dt.timedelta(minutes=15 * i)).isoformat().replace("+00:00", "Z")
            value = 22 + 3 * math.sin(i * math.pi / 48) + 0.2 * math.cos(i * math.pi / 8)
            writer.writerow((stamp, "zone_temperature", f"{value:.4f}", "degC", "good"))


def offline_args(mode, args, source, output, preset="small"):
    # The subcommand is fixed. Never let pass-through arguments start a server or storm.
    if not args:
        if mode == "forecast":
            args = ["--input", "{fixture}", "--out", "{output}"]
        elif mode == "scenario":
            args = ["--devices", "10" if preset == "small" else "48", "--hours", "24"]
        else:
            args = ["--input", "{fixture}", "--speed", "1000000"]
    forbidden = {"--bind", "--port", "--status-http", "--storm", "--storm-target",
                 "--bbmd", "--allowed-host", "--host", "--target", "--url", "--help", "-h"}
    if mode not in OFFLINE or any(a.split("=")[0].lower() in forbidden or "://" in a for a in args):
        raise ValueError("only local offline workload options are accepted")
    return ["offline", mode, *(a.replace("{fixture}", str(source)).replace("{output}", str(output))
                               for a in args)]


def read_line(process, timeout):
    if not select.select([process.stdout], [], [], timeout)[0]:
        raise TimeoutError("worker response timed out")
    line = process.stdout.readline(4096)
    if not line:
        raise RuntimeError("worker exited before responding")
    return line.strip()


def ready_port(process, timeout):
    end = time.monotonic() + timeout
    while time.monotonic() < end:
        line = read_line(process, max(0, end - time.monotonic()))
        match = re.fullmatch(rb"Simulated BACnet/IP UDP 127\.0\.0\.1:(\d+) fault none", line)
        if match:
            port = int(match[1])
            if 1024 <= port <= 65535 and port != 47808:
                return port
            raise RuntimeError("unexpected simulator port")
    raise TimeoutError("no loopback readiness announcement")


class Read:
    """One routed ReadProperty or ReadPropertyMultiple, present value of AI 1..4."""

    def __init__(self, preset, points):
        # Lab AHU and campus weather station both expose all four analogue inputs.
        route = struct.pack("!HBB", 3000, 1, 1) if preset == "small" else struct.pack("!HBB", 4000, 1, 2)
        self.service = 12 if points == 1 else 14
        objects = [struct.pack("!BI", 0x0c, i + 1) for i in range(points)]
        if points == 1:
            request = objects[0] + b"\x19\x55"
            self.tags = [request + b"\x3e\x44"]
            self.close = b"\x3f"
        else:
            request = b"".join(obj + b"\x1e\x09\x55\x1f" for obj in objects)
            self.tags = [obj + b"\x1e\x29\x55\x4e\x44" for obj in objects]
            self.close = b"\x4f\x1f"
        self.request = struct.pack("!BBH", 0x81, 10, 15 + len(request)) + b"\x01\x24" + route + b"\xff\x00\x05"
        self.payload = bytes([self.service]) + request
        self.reply = b"\x01\x08" + route + b"\x30"

    def validate(self, data, invoke):
        if data[:4] != struct.pack("!BBH", 0x81, 10, len(data)):
            return False
        if data[4:13] != self.reply + bytes([invoke, self.service]):
            return False
        pos = 13
        for tag in self.tags:
            if not data.startswith(tag, pos):
                return False
            pos += len(tag)
            if not data.startswith(self.close, pos + 4) or not math.isfinite(struct.unpack_from("!f", data, pos)[0]):
                return False
            pos += 4 + len(self.close)
        return pos == len(data)

    def exchange(self, sock, index):
        invoke = index % 256
        sock.send(self.request + bytes([invoke]) + self.payload)
        return self.validate(sock.recv(2048), invoke)


def client(port, timeout):
    sock = socket.socket(socket.AF_INET, socket.SOCK_DGRAM)
    try:
        sock.bind((LOOPBACK, 0))
        sock.settimeout(timeout)
        sock.connect((LOOPBACK, port))
        return sock
    except BaseException:
        sock.close()
        raise
