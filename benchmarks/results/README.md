# ARM64 simulator measurements

A 250-controller site delivered **8,620 four-point reads/s** at the highest
offered load, about **34,480 values/s**. The simulator used 60.9% of a core
and 65.0 MiB peak RSS. Its client used the rest of the same core. This
measures a single local client and server together. The server’s independent
limit and Raspberry Pi capacity remain unknown.

At 10,000 scheduled reads/s, the client skipped about 14% of slots. Every
request it sent got a valid reply, but many replies missed the 0.1 ms
deadline. No packets went to a building network.

## Short load test on the merged build

Bars show delivered reads/s. The line shows scheduled reads/s.

```mermaid
xychart-beta
    title "Four values per read on the 250-controller campus"
    x-axis "Scheduled reads per second" ["2,500", "5,000", "10,000"]
    y-axis "Reads per second" 0 --> 10000
    bar [2400, 4731, 8620]
    line [2500, 5000, 10000]
```

| Workload | Size | Points/read | Seconds | Target/s | Delivered/s | CPU % | Driver % | RSS MiB | p99 ms | Late | Skipped | Failed |
|---|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|
| live | large | 4 | 20 | 2,500 | 2,400.13 | 49.7 | 14.2 | 65.0 | 0.642 | 779 | 1,996 | 0 |
| live | large | 4 | 20 | 5,000 | 4,731.32 | 63.8 | 25.5 | 65.1 | 0.181 | 10,089 | 5,371 | 0 |
| live | large | 4 | 20 | 10,000 | 8,620.08 | 60.9 | 39.1 | 65.0 | 0.163 | 134,793 | 27,593 | 0 |
| forecast | small | – | 30 | 1 | 1.00 | 21.6 | 0.1 | 42.5 | 229.917 | 0 | 0 | 0 |
| forecast | large | – | 30 | 1 | 1.00 | 28.0 | 0.1 | 43.6 | 300.800 | 0 | 0 | 0 |

Across all nine read trials, 949,184 of 949,184 attempted requests
succeeded. Of those replies, 426,713 were late. The client skipped
100,816 slots before sending. These short trials deliberately exceeded
the deadline target. They do not establish a sustained operating rate.

[Download the 15 raw trials](recheck.zip) · [Source revision](https://github.com/surajmandalcell/eufelia_bacnet_simulator/commit/f20c2eb2df37c533f5ac3018efbd9750bcf4bea9)

## One-minute trials

| Workload | Size | Points/read | Seconds | Target/s | Delivered/s | CPU % | Driver % | RSS MiB | p99 ms | Late | Skipped | Failed |
|---|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|
| live | small | 1 | 60 | 100 | 100.00 | 4.0 | 1.1 | 52.7 | 0.708 | 0 | 0 | 0 |
| live | small | 1 | 60 | 1,000 | 992.66 | 19.4 | 6.8 | 54.3 | 0.490 | 458 | 440 | 0 |
| live | small | 4 | 60 | 1,000 | 991.69 | 19.7 | 7.8 | 54.6 | 0.547 | 492 | 498 | 0 |
| live | large | 1 | 60 | 100 | 100.00 | 4.2 | 1.0 | 67.1 | 1.799 | 3 | 0 | 0 |
| live | large | 1 | 60 | 1,000 | 989.66 | 19.1 | 7.0 | 68.6 | 0.520 | 550 | 620 | 0 |
| live | large | 4 | 60 | 1,000 | 989.86 | 20.4 | 7.4 | 69.0 | 0.629 | 536 | 608 | 0 |
| engine | small | – | 60 | 10 | 10.00 | 0.5 | 0.1 | 44.1 | 0.804 | 0 | 0 | 0 |
| engine | large | – | 60 | 10 | 10.00 | 2.5 | 0.2 | 50.6 | 7.780 | 0 | 0 | 0 |
| replay | small | – | 60 | 1 | 1.00 | 8.5 | 0.1 | 32.5 | 280.998 | 0 | 0 | 0 |
| replay | large | – | 60 | 1 | 0.11 | 5.4 | 0.2 | 39.1 | 8,793.363 | 7 | 53 | 0 |
| forecast | small | – | 60 | 1 | 1.00 | 20.3 | 0.1 | 40.8 | 217.076 | 0 | 0 | 0 |
| forecast | large | – | 60 | 1 | 1.00 | 25.5 | 0.1 | 42.2 | 269.208 | 0 | 0 | 0 |
| scenario | small | – | 60 | 1 | 1.00 | 21.3 | 0.1 | 39.3 | 232.984 | 0 | 0 | 0 |
| scenario | large | – | 60 | 1 | 1.00 | 36.4 | 0.1 | 40.5 | 411.020 | 0 | 0 | 0 |

Across the 18 read trials, all 749,602 attempted requests succeeded.
6,066 replies arrived late and the client skipped 6,398 slots.
The small engine scanned 186 points and the large engine scanned 3,075.
Median p99 scan times inside the engine were 0.180 ms and 6.781 ms
respectively. The table includes the time to communicate with the driver.

The large replay spans 100 days. Even at the maximum clock multiplier,
it needs about 8.64 seconds of wall time to play the recording. It completed
seven jobs per trial. CPU was mostly idle while the replay waited for the clock.

[Download the 42 raw trials](matrix.zip). This series used an integration
build before final review corrections to history aggregation, timestamp
rounding and seed compilation. The binary hashes are in each summary.
Use the merged-build rows above for current forecast measurements.

## How to read the results

- Each row shows the median of three runs, except Failed, which totals
  failures across all three. CPU is simulator CPU as a percentage of one
  logical core. Driver CPU is separate. RSS is the simulator’s peak resident
  memory. The p99 column gives the median of the three 99th-percentile latencies.
- Rates count successful reads, engine scans or whole offline jobs per second.
  A live read returns one or four values from one routed station while the full
  site runs. A forecast job fits one synthetic time series. It measures
  processing cost. Assess prediction accuracy on independent building history.
- The driver keeps one request outstanding. It skips expired slots and
  counts a valid reply as delivered even after the slot closes. Failed counts
  timeouts, invalid replies and unsuccessful jobs. Shorter deadlines at higher
  offered loads can increase late counts even when round-trip times fall.
- The host was a four-vCPU ARM Neoverse-N1 KVM guest with 23.4 GiB RAM,
  Ubuntu 24.04.3, .NET SDK 10.0.405, runtime 10.0.16 and Python 3.12.3.
  No thermal sensor was exposed. All BACnet/IP reads used loopback.
  The client and its child shared a logical CPU. Other trials ran concurrently
  on separate cores.
- Follow the [benchmark guide](../README.md) to build the Release executables
  and run the four-core comparison. For the merged build, repeat the large live
  preset three times per rate with four points for 20 seconds on CPU 1. Run
  three 30-second forecast trials per preset at one job/s on CPU 0.
  Each archive includes the settings, counters, resource samples and per-operation
  records. The report generator checked operation order and delivery totals.
