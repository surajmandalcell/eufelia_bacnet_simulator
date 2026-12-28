"""Reproduce the four-core Linux comparison. For Pi runs use run.py --pi serially."""
import argparse
from concurrent.futures import ThreadPoolExecutor
import os
from pathlib import Path
import subprocess
import sys


# One logical CPU per client and child pair. Each lane runs its cases serially.
LANES = (
    (("live", "small", 100, 1), ("live", "small", 1000, 1), ("live", "small", 1000, 4)),
    (("live", "large", 100, 1), ("live", "large", 1000, 1), ("live", "large", 1000, 4)),
    (("engine", "small", 10), ("engine", "large", 10), ("scenario", "small", 1),
     ("scenario", "large", 1)),
    (("forecast", "small", 1), ("forecast", "large", 1),
     ("replay", "small", 1), ("replay", "large", 1)),
)


def lane(core, settings, cases):
    for case in cases:
        mode, preset, rate, *points = case
        for repeat in range(1, 4):
            name = "_".join(map(str, (*case, repeat)))
            command = ["taskset", "-c", str(core), sys.executable, "-B", "benchmarks/run.py",
                       "--mode", mode, "--preset", preset, "--rate", str(rate),
                       "--duration", str(settings.seconds), "--output", str(settings.output / name)]
            if mode == "engine":
                command += ["--engine", "benchmarks/engine/bin/Release/net10.0/engine"]
            else:
                command += ["--sim", "src/Eufelia.BacnetSimulator/bin/Release/net10.0/eufelia-fieldnode"]
            if points:
                command += ["--points", str(points[0])]
            subprocess.run(command, check=True, stdout=subprocess.DEVNULL, timeout=settings.seconds + 90)
            print(name, flush=True)


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--output", type=Path, required=True)
    parser.add_argument("--seconds", type=int, default=60)
    args = parser.parse_args()
    if not hasattr(os, "sched_getaffinity") or len(os.sched_getaffinity(0)) < len(LANES):
        parser.error("requires four available Linux CPUs")
    if Path("/proc/device-tree/model").exists() and b"Raspberry Pi" in Path("/proc/device-tree/model").read_bytes():
        parser.error("use serial run.py --pi on Raspberry Pi")
    args.output.mkdir(parents=True, exist_ok=False)
    with ThreadPoolExecutor(max_workers=len(LANES)) as pool:
        jobs = [pool.submit(lane, cpu, args, cases)
                for cpu, cases in zip(sorted(os.sched_getaffinity(0)), LANES)]
        for job in jobs:
            job.result()
