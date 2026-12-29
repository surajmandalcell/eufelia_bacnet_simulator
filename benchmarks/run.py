"""Time one isolated workload per run. See README.md for definitions and limits."""

import argparse
import csv
import datetime as dt
import gzip
import hashlib
import json
import os
import platform
import re
import resource
import select
import shutil
import subprocess
import sys
import time
from collections import Counter
from contextlib import ExitStack
from pathlib import Path

from workloads import LOOPBACK, OFFLINE, PRESETS, Read, client, fixture, offline_args, read_line, ready_port


def options():
    p = argparse.ArgumentParser(description=__doc__, allow_abbrev=False)
    p.add_argument("--mode", choices=["live", "engine", *OFFLINE], required=True)
    p.add_argument("--sim", type=Path)
    p.add_argument("--engine", type=Path)
    p.add_argument("--preset", choices=PRESETS, default="small")
    p.add_argument("--duration", type=int, required=True, help="measured seconds, 1 to 86400")
    p.add_argument("--rate", type=int, help="scheduled operations/s, default 10 or 1 offline")
    p.add_argument("--points", type=int, choices=[1, 4], help="live only, default 1")
    p.add_argument("--output", required=True, type=Path, help="new results directory")
    p.add_argument("--pi", action="store_true", help="apply constrained Pi profile")
    p.add_argument("--max-rss-mib", type=int)
    p.add_argument("--max-temp-c", type=int, default=80)
    p.add_argument("--timeout", type=float, help="operation timeout, seconds")
    p.add_argument("--revision", help="source revision for the measured build")
    p.add_argument("--workload-args", nargs=argparse.REMAINDER, help="offline arguments, must come last")
    a = p.parse_args()
    if not sys.platform.startswith("linux"):
        p.error("Linux is required for process accounting")
    if a.mode != "live" and a.points is not None:
        p.error("--points applies to live mode only")
    if a.workload_args is not None and a.mode not in OFFLINE:
        p.error("--workload-args requires an offline mode")
    if a.rate is None:
        a.rate = 1 if a.mode in OFFLINE else 10
    if a.timeout is None:
        a.timeout = 30 if a.mode in OFFLINE else 1
    if a.max_rss_mib is None:
        a.max_rss_mib = 140 if a.pi else 1024
    if not (1 <= a.duration <= 86400 and 1 <= a.rate <= 100000 and 0 < a.timeout <= 300
            and 1 <= a.max_temp_c <= 100 and a.max_rss_mib > 0):
        p.error("check duration, rate, timeout and resource limits")
    path = a.engine if a.mode == "engine" else a.sim
    if not path or not path.is_file():
        p.error("provide an existing --engine for engine mode or --sim otherwise")
    return a, path.resolve()


def read(path):
    try:
        return Path(path).read_text().strip("\x00\n ")
    except OSError:
        return ""


def digest(path):
    h = hashlib.sha256()
    with path.open("rb") as f:
        for chunk in iter(lambda: f.read(65536), b""):
            h.update(chunk)
    return h.hexdigest()


def temperature():
    values = []
    for path in Path("/sys/class/thermal").glob("thermal_zone*/temp"):
        raw = read(path)
        if raw.isdigit():
            values.append(int(raw) / 1000)
    return max(values, default=None)


def hardware():
    model = read("/proc/device-tree/model")
    if not model:
        model = read("/sys/class/dmi/id/product_name")
    if not model:
        cpu = re.search(r"^(?:model name|Hardware|CPU part)\s*:\s*(.*)$",
                        read("/proc/cpuinfo"), re.MULTILINE)
        model = cpu[1] if cpu else platform.machine()
    return model


def runtime_version(proc):
    maps = read(f"/proc/{proc.pid}/maps")
    match = re.search(r"Microsoft.NETCore.App/([^/]+)/libcoreclr.so", maps)
    return match[1] if match else None


def offline_runtime(command, env):
    # Ask the same app host, including bundled runtimes. An SDK version or
    # runtimeconfig minimum cannot identify the actual runtime in use.
    try:
        result = subprocess.run(command + ["offline", "--runtime-version"], env=env,
                                stdin=subprocess.DEVNULL, stdout=subprocess.PIPE,
                                stderr=subprocess.DEVNULL, timeout=5)
    except (OSError, subprocess.TimeoutExpired):
        return None
    if result.returncode == 0 and re.fullmatch(rb"\d+\.\d+\.\d+(?:\.\d+)?", result.stdout.strip()):
        return result.stdout.strip().decode("ascii")
    return None


def guard(a, rss, temp):
    if rss is not None and rss >= a.max_rss_mib:
        raise RuntimeError("RSS limit reached")
    if temp is not None and temp >= a.max_temp_c:
        raise RuntimeError("temperature limit reached")
    if a.pi and temp is None:
        raise RuntimeError("Pi profile requires a thermal sensor")
    if shutil.disk_usage(a.output).free < 64 * 1024**2:
        raise RuntimeError("less than 64 MiB free")


def usage(proc):
    if proc is None:
        r = resource.getrusage(resource.RUSAGE_CHILDREN)
        return r.ru_utime + r.ru_stime, r.ru_maxrss / 1024 if r.ru_maxrss else None
    base = Path("/proc") / str(proc.pid)
    fields = (base / "stat").read_text().rsplit(")", 1)[1].split()
    peak = re.search(r"VmHWM:\s+(\d+)", (base / "status").read_text())
    if not peak:
        raise RuntimeError("worker exited")
    return (int(fields[11]) + int(fields[12])) / os.sysconf("SC_CLK_TCK"), int(peak[1]) / 1024


def quantiles(hist):
    total = sum(hist.values())
    result = {}
    count = 0
    for us, number in sorted(hist.items()):
        count += number
        for p in (50, 95, 99):
            if 100 * count >= total * p:
                result.setdefault(f"p{p}", us / 1000)
    return result or None


def stop(proc):
    if proc.poll() is None:
        proc.terminate()
        try:
            proc.wait(3)
        except subprocess.TimeoutExpired:
            proc.kill()
            proc.wait()
    for stream in (proc.stdin, proc.stdout):
        if stream:
            stream.close()


def start(a, command, env, stack, report):
    template = PRESETS[a.preset]
    err = stack.enter_context((a.output / "stderr.txt").open("wb"))
    if a.mode in OFFLINE:
        source = a.output.resolve() / "sample.csv"
        target = a.output.resolve() / "result.json"
        if a.mode != "scenario" or (a.workload_args and "{fixture}" in a.workload_args):
            small_rows = 3360 if a.mode == "forecast" else 192
            report["fixture_rows"] = small_rows if a.preset == "small" else 9600
            fixture(source, report["fixture_rows"])
            report["fixture_sha256"] = digest(source)
        args = offline_args(a.mode, a.workload_args, source, target, a.preset)
        report["offline_args"] = [arg.replace(str(a.output.resolve()), "{run}") for arg in args]
        expects_output = any(str(target) in arg for arg in args)

        def offline(index):
            target.unlink(missing_ok=True)
            with subprocess.Popen(command + args, env=env, stdout=subprocess.DEVNULL, stderr=err) as job:
                try:
                    # pidfd readiness avoids adding the polling interval to command latency.
                    fd = os.pidfd_open(job.pid)
                    try:
                        deadline = time.monotonic() + a.timeout
                        while not select.select([fd], [], [], max(0, min(0.25, deadline - time.monotonic())))[0]:
                            if time.monotonic() >= deadline:
                                raise TimeoutError("offline command timeout")
                            status = read(f"/proc/{job.pid}/status")
                            rss = re.search(r"VmHWM:\s+(\d+)", status)
                            if rss:
                                guard(a, int(rss[1]) / 1024, temperature())
                            if not report.get("dotnet_runtime"):
                                report["dotnet_runtime"] = runtime_version(job)
                    finally:
                        os.close(fd)
                    if job.wait() != 0:
                        return False, None
                    return (not expects_output or (target.is_file() and target.stat().st_size > 0)), None
                finally:
                    stop(job)
        return None, offline

    args = [template] if a.mode == "engine" else [
        "--bind", LOOPBACK, "--port", "0", "--status-http", "0",
        "--template", template, "--start", "2026-07-15T14:00", "--speed", "1"]
    proc = subprocess.Popen(command + args, env=env, stdin=subprocess.PIPE, stdout=subprocess.PIPE,
                            stderr=err, bufsize=0)
    stack.callback(stop, proc)
    if a.mode == "engine":
        line = read_line(proc, 30)
        if not line.startswith(b"ready "):
            raise RuntimeError("missing engine readiness announcement")
        report["points_per_scan"] = int(line.split()[1])

        def scan(index):
            proc.stdin.write(b"scan\n")
            return True, int(read_line(proc, a.timeout))
        return proc, scan

    port = ready_port(proc, 30)
    sock = stack.enter_context(client(port, a.timeout))
    request = Read(a.preset, a.points or 1)
    report.update(template=template, udp_port=port, points_per_request=a.points or 1)

    def live(index):
        if proc.poll() is not None:
            raise RuntimeError("simulator exited")
        return request.exchange(sock, index), None
    return proc, live


def measure(a, proc, operation, stack, report):
    raw = csv.writer(stack.enter_context(gzip.open(a.output / "operations.csv.gz", "wt", compresslevel=1)))
    raw.writerow(["slot", "start_us", "elapsed_us", "outcome", "scan_ns"])
    metrics = csv.writer(stack.enter_context((a.output / "resources.csv").open("w")))
    metrics.writerow(["elapsed_s", "child_cpu_s", "peak_rss_mib", "max_zone_c"])
    hist, scans, failures = Counter(), Counter(), Counter()
    skipped = late = delivered = attempted = consecutive = 0
    cpu0, peak = usage(proc)
    driver = time.process_time()
    started = time.monotonic()
    next_check = started + 1
    max_temp = None
    slot = 0
    total = a.duration * a.rate

    def sample():
        nonlocal peak, max_temp, next_check
        now = time.monotonic()
        cpu, rss = usage(proc)
        if rss is not None and (peak is None or rss > peak):
            peak = rss
        temp = temperature()
        if temp is not None:
            max_temp = max(max_temp or temp, temp)
        metrics.writerow([now - started, cpu - cpu0, rss, temp])
        next_check = now + 1
        guard(a, peak, temp)

    try:
        # The setup guard has already checked the host. Keep the first slot
        # free of sensor I/O, especially at high requested rates.
        if peak is not None and peak >= a.max_rss_mib:
            raise RuntimeError("RSS limit reached")
        while slot < total:
            now = time.monotonic()
            if now >= next_check:
                sample()
            due = started + slot / a.rate
            delay = due - time.monotonic()
            if delay > 0:
                time.sleep(delay)
            begin = time.monotonic()
            current = max(slot, min(total, int((begin - started) * a.rate)))
            skipped += current - slot
            slot = current
            if slot >= total:
                break
            attempted += 1
            scan_ns = None
            try:
                ok, scan_ns = operation(attempted)
                status = "ok" if ok else "invalid"
            except (TimeoutError, ConnectionError) as ex:
                status = type(ex).__name__
            end = time.monotonic()
            elapsed = round((end - begin) * 1e6)
            raw.writerow([slot, round((begin - started) * 1e6), elapsed, status, scan_ns])
            if status == "ok":
                consecutive = 0
                delivered += 1
                hist[elapsed] += 1
                if scan_ns is not None:
                    scans[round(scan_ns / 1000)] += 1
                late += end > started + (slot + 1) / a.rate
            else:
                failures[status] += 1
                consecutive += 1
                if consecutive >= 3 or a.mode == "engine":
                    raise RuntimeError("consecutive operation failure limit")
            slot += 1
        time.sleep(max(0, started + a.duration - time.monotonic()))
        sample()
    finally:
        elapsed = time.monotonic() - started
        try:
            cpu, rss = usage(proc)
        except (RuntimeError, OSError):
            cpu, rss = None, peak
        if rss is not None and (peak is None or rss > peak):
            peak = rss
        driver_cpu = time.process_time() - driver
        report.update(elapsed_s=elapsed, attempted=attempted, delivered=delivered,
                      delivered_per_s=delivered / elapsed, skipped=skipped, late=late,
                      errors=dict(failures), missed_deadlines=skipped + attempted - delivered + late,
                      latency_ms=quantiles(hist), peak_rss_mib=peak, peak_temperature_c=max_temp,
                      driver_cpu_pct=100 * driver_cpu / elapsed)
        if scans:
            report["engine_scan_ms"] = quantiles(scans)
        if a.mode == "live":
            report["delivered_points_per_s"] = delivered * (a.points or 1) / elapsed
        report["child_cpu_pct"] = 100 * (cpu - cpu0) / elapsed if cpu is not None else None


def main():
    a, path = options()
    a.output.mkdir(parents=True, exist_ok=False)
    command = ["dotnet", str(path)] if path.suffix == ".dll" else [str(path)]
    env = os.environ.copy()
    env.pop("FIELDNODE_ALLOWED_HOSTS", None)
    if a.pi:
        env.update(DOTNET_GCHeapHardLimit="0x6000000", DOTNET_GCConserveMemory="9", DOTNET_EnableDiagnostics="0")
    report = dict(settings=vars(a), started_utc=dt.datetime.now(dt.timezone.utc).isoformat(),
                  hardware=hardware(), os=platform.freedesktop_os_release().get("PRETTY_NAME"),
                  arch=platform.machine(), kernel=platform.release(), cores=os.cpu_count(),
                  memory=read("/proc/meminfo").splitlines()[0], python=platform.python_version(),
                  binary_sha256=digest(path), scheduled=a.rate * a.duration, completed=False,
                  dotnet_runtime=None, dotnet_runtime_source="unobserved", peak_rss_mib=None,
                  managed_sha256=digest(path.with_suffix(".dll")) if path.with_suffix(".dll").is_file() else None)
    try:
        guard(a, 0, temperature())
        with ExitStack() as stack:
            proc, operation = start(a, command, env, stack, report)
            if proc and not operation(0)[0]:
                raise RuntimeError("invalid warmup response")
            if proc:
                report["dotnet_runtime"] = runtime_version(proc)
            measure(a, proc, operation, stack, report)
            report["completed"] = True
    except (RuntimeError, OSError, ValueError, KeyboardInterrupt) as ex:
        report["abort"] = str(ex) or type(ex).__name__
    # Keep this extra child out of both elapsed time and RUSAGE_CHILDREN.
    if report["dotnet_runtime"]:
        report["dotnet_runtime_source"] = "process_maps"
    elif a.mode in OFFLINE and report.get("attempted"):
        report["dotnet_runtime"] = offline_runtime(command, env)
        if report["dotnet_runtime"]:
            report["dotnet_runtime_source"] = "offline --runtime-version"
    summary = json.dumps(report, indent=2, default=str)
    (a.output / "summary.json").write_text(summary + "\n")
    print(summary)
    return 0 if report["completed"] and not report["errors"] else 1


if __name__ == "__main__":
    sys.exit(main())
