# Measuring the simulator

[View the ARM64 comparison and raw data](results/README.md) for runs on a
four-core Linux host. The Raspberry Pi prototype is measured separately.

Use an isolated Linux host with Python 3.10 or later, Linux 5.3 or later
and the .NET 10 SDK. The harness needs only the Python standard library.
Use a fresh output directory for every run. From the repository root run

```sh
dotnet build -c Release src/Eufelia.BacnetSimulator
dotnet build -c Release benchmarks/engine/engine.csproj
python3 -B -m unittest discover -s benchmarks
SIM=src/Eufelia.BacnetSimulator/bin/Release/net10.0/eufelia-fieldnode
ENGINE=benchmarks/engine/bin/Release/net10.0/engine
python3 -B benchmarks/run.py --sim "$SIM" --mode live --duration 5 --output tmp/smoke
```

The five-second check verifies connectivity. Use separate sustained runs to
measure capacity. Give the runner a local executable or a DLL. The live mode
starts its own server bound to 127.0.0.1 with an ephemeral UDP port, disables
HTTP, and reads the port from the child's readiness message. There is no
remote target option. The simulator's startup announcements stay on loopback.

## Workloads

| Mode | One operation | Small | Large |
| --- | --- | --- | --- |
| live | BACnet/IP confirmed read and validated reply | Lab of 10, AHU on network 3000, MAC 1 | Campus of 250, weather station on network 4000, MAC 2 |
| engine | Advance the clock by one simulated second and scan the entire site | Same lab | Same campus |
| replay | One offline replay invocation | 192 source rows | 9,600 source rows |
| forecast | One offline forecast invocation | 3,360 rows over 35 days | 9,600 rows over 100 days |
| scenario | A day of baseline and alternate weather | 10 zones | 48 zones |

Live mode runs at normal clock speed. Both site modes start at 14:00 on
15 July 2026 and warm up with one operation. Use `--points 1` for
ReadProperty or `--points 4` for ReadPropertyMultiple. Each request reads
Present_Value from consecutive analog inputs starting at instance 1.
The client checks the network, station, invoke ID, service, object IDs,
property IDs and finite REAL values. A partial response earns zero points.
This measures repeated reads from one routed station while the full site runs.

Offline modes start a new process per operation. Latency includes startup,
input, processing and output. The runner generates a deterministic synthetic
temperature series at 15-minute intervals for replay and forecast. The scenario
generates its own weather and occupancy. Playback uses the maximum clock multiplier
of 1,000,000 so the duration includes about 8.64 seconds of clock time for
the large recording. The runner invokes
`offline replay`, `offline forecast` or `offline scenario` on the chosen
binary. Put `--workload-args` last to replace the entire argument list after
the subcommand. Use only synthetic local inputs. The runner expands
`{fixture}` to sample.csv and `{output}` to result.json, removing the previous
result before every invocation. A zero exit and a nonempty requested output
file count as one successful job. Check output semantics separately. When
omitting the output placeholder, only the exit status is checked.

```sh
python3 -B benchmarks/run.py --sim "$SIM" --mode forecast --preset small \
  --duration 5 --output tmp/forecast_smoke \
  --workload-args --input '{fixture}' --out '{output}'
```

## Four-core comparison

On a four-core Linux host, run `python3 -B benchmarks/matrix.py --output tmp/arm64`
after building both executables. The script pins the four groups of tests to
separate logical CPUs with `taskset`. Each driver shares a core with its child.
The groups run concurrently, with three 60-second trials per case. The two
protocol groups finish first. Use a fresh directory each time. The Pi uses the
serial procedure below.

To check each raw operation against its summary and print a table of medians,
run the following from the repository root. Use a new archive name. The
report expects three complete trials per case. It includes only operation
logs, resource measurements and summaries. Review the settings in each
summary for local paths before sharing.

```sh
python3 -B benchmarks/report.py tmp/arm64 --archive tmp/measurements.zip
```

## Sustained runs

For each preset and request size, start at 10 reads/s. Try 50, 100, 250,
500 and 1,000 reads/s in separate runs. Start at 1 job/s offline and 10
scans/s for the engine. Double those rates until deadlines slip. Use 900
seconds per measured rate, then 3,600 seconds at the highest passing rate.
Repeat three times and report medians alongside every raw run. Stop increasing
load on any error, resource abort, more than 1% missed deadlines or fewer
than 99% of scheduled operations delivered. These are test criteria.

```sh
python3 -B benchmarks/run.py --sim "$SIM" --mode live --preset large \
  --rate 100 --points 4 --duration 900 --revision "$(git rev-parse HEAD)" --output tmp/campus_100
python3 -B benchmarks/run.py --engine "$ENGINE" --mode engine --preset large \
  --rate 10 --duration 900 --revision "$(git rev-parse HEAD)" --output tmp/scans_10
```

On Raspberry Pi Zero 2 W, use 64-bit Linux, build or publish for arm64 and
start with the small preset. Add `--pi` for the service's 96 MiB GC heap cap,
memory conservation level 9, disabled diagnostics and a 140 MiB process RSS
abort threshold. The RSS check is sampled. For a hard limit, run the harness
in a dedicated cgroup with room for Python as well as the child. Record that
limit, cooling and power configuration. Keep the production service separate.

The runner stops at 80 C, below 64 MiB free disk, at the RSS threshold
(1,024 MiB by default), or after three consecutive failures. Engine failures
stop immediately to preserve scan ordering. Use `--max-temp-c`,
`--max-rss-mib` and `--timeout` (seconds) to set limits. The response timeout
defaults to one second or 30 seconds offline. Missing thermal data is null
and prevents a Pi run. Exit status 1 indicates errors or an abort. Deadline
misses alone are recorded in the summary.

## Interpreting results

* `summary.json` records hardware, OS, Python, build hashes, supplied revision,
  settings and results. Include the SDK and runtime versions from `dotnet --info`
  with published results, particularly for self-contained binaries.
* `operations.csv.gz` contains zero-based scheduled slots, actual start offsets
  and elapsed microseconds, status and optional scan nanoseconds. The client
  has one outstanding request. It skips expired slots instead of bursting to
  catch up. Gaps in slot numbers reveal skipped requests. A failed, skipped
  or late operation misses its deadline at the end of its slot. These
  deadlines measure the requested load, independently of the server clock.
* Delivered operations/s divides successes by elapsed wall time including
  final drain. Late valid responses count as delivered. Live mode also reports
  points/s. Latencies use nearest ranks over successful operations, rounded
  to microseconds. Engine scan percentiles exclude pipe and scheduling costs.
* `resources.csv` samples cumulative child CPU seconds, peak resident memory
  and the hottest available thermal zone about once a second. CPU uses 100%
  per logical core. The driver has a separate CPU figure. Offline CPU sums
  finished children and RSS takes the largest child peak. Publish errors,
  skipped slots and driver load alongside throughput so a saturated client
  remains visible.
