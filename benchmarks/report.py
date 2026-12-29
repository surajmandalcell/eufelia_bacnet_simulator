"""Audit completed trials, export raw counters and print a Markdown comparison."""
import argparse
import csv
import gzip
import json
from collections import defaultdict
from pathlib import Path
from statistics import median
from zipfile import ZipFile, ZIP_DEFLATED, ZIP_STORED


def check_trial(folder):
    data = json.loads((folder / "summary.json").read_text())
    if not data["completed"]:
        raise ValueError(f"{folder}: incomplete trial")
    attempted = delivered = 0
    previous = -1
    with gzip.open(folder / "operations.csv.gz", "rt") as stream:
        for row in csv.DictReader(stream):
            slot = int(row["slot"])
            if not previous < slot < data["scheduled"]:
                raise ValueError(f"{folder}: invalid operation order")
            previous = slot
            attempted += 1
            delivered += row["outcome"] == "ok"
    if (attempted != data["attempted"] or delivered != data["delivered"]
            or attempted + data["skipped"] != data["scheduled"]
            or attempted - delivered != sum(data["errors"].values())
            or data["scheduled"] - delivered + data["late"] != data["missed_deadlines"]):
        raise ValueError(f"{folder}: inconsistent delivery counters")
    return data


def report(root, archive):
    groups = defaultdict(list)
    live = []
    for folder in sorted(root.iterdir()):
        if not folder.is_dir():
            continue
        trial = check_trial(folder)
        settings = trial["settings"]
        key = tuple(settings[k] for k in ("mode", "preset", "points", "rate", "duration"))
        groups[key].append(trial)
        if key[0] == "live":
            live.append(trial)
        # Exclude source recordings, generated data, diagnostic logs and arbitrary attachments.
        for file in ("summary.json", "resources.csv", "operations.csv.gz"):
            archive.write(folder / file, f"{root.name}/{folder.name}/{file}",
                          compress_type=ZIP_STORED if file.endswith(".gz") else ZIP_DEFLATED)
    if not groups:
        raise ValueError(f"{root}: no trials")
    print("| Workload | Size | Points/read | Seconds | Target/s | Delivered/s | CPU % | Driver % | RSS MiB | p99 ms | Late | Skipped | Failed |")
    print("|---|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|")
    for (mode, preset, points, rate, seconds), trials in groups.items():
        if len(trials) != 3 or len({t["managed_sha256"] for t in trials}) != 1:
            raise ValueError(f"{root}: expected three runs of the same build for {mode} {preset}")
        def mid(name):
            return median(t[name] for t in trials)
        rss = "–" if any(t.get("peak_rss_mib") is None for t in trials) else f"{mid('peak_rss_mib'):.1f}"
        p99 = median(t["latency_ms"]["p99"] for t in trials)
        failures = sum(t["attempted"] - t["delivered"] for t in trials)
        print(f"| {mode} | {preset} | {points or '–'} | {seconds} | {rate:,} | {mid('delivered_per_s'):,.2f} | "
              f"{mid('child_cpu_pct'):.1f} | {mid('driver_cpu_pct'):.1f} | {rss} | "
              f"{p99:,.3f} | {mid('late'):,} | {mid('skipped'):,} | {failures:,} |")
    if live:
        print("\nLive totals", {k: sum(t[k] for t in live) for k in
                                ("scheduled", "attempted", "delivered", "skipped", "late")})


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("folders", type=Path, nargs="+")
    parser.add_argument("--archive", type=Path, required=True)
    args = parser.parse_args()
    with ZipFile(args.archive, "x") as archive:
        for directory in args.folders:
            report(directory, archive)
