# Eufelia BACnet Simulator

Run a ten-controller building on your computer. Connect a client over
BACnet/IP, with devices behind a virtual MS/TP router. All building points
are simulated and no RS-485 hardware is involved. CPU, memory and network
readings come from the host computer.

[Quick start](#quick-start) · [Interactive documentation](https://surajmandalcell.github.io/eufelia_bacnet_simulator/) ·
[Fault Lab](#fault-lab) · [REST and SSE](#rest--sse-api) · [Protocol support](CONFORMANCE.md) ·
[Offline simulation](#offline-simulation) · [Docker](#docker) · [Raspberry Pi](#raspberry-pi-zero-2-w) ·
[Pi benchmark](#pi-zero-2-w-prototype-benchmark)

![YABE reading VAV-101 and plotting its simulated damper position](media/yabe_demo.gif)

[Yet Another BACnet Explorer (YABE) 2.2.1](https://sourceforge.net/projects/yetanotherbacnetexplorer/)
plots the damper position (`DPR-POS`) on simulated controller 5101.
[Watch the full-resolution recording](https://surajmandalcell.github.io/eufelia_bacnet_simulator/#lab).

> [!IMPORTANT]
> The web console has no authentication. Use loopback or an isolated training
> network. Keep the simulator off live building networks.

## Overview

- **Model a building.** Choose a 10, 50 or 250-controller preset or define a [custom site](#templates--behaviors) in JSON.
- **Test a client.** Exercise discovery, reads, priority writes and change-of-value subscriptions.
- **Teach fault diagnosis.** Apply a fault to one controller or an entire site and inspect the result in the [web console](#web-console).

The simulator runs on Linux, macOS and Windows. Both runtime projects use only
.NET libraries. The test project uses xUnit and the .NET test SDK.

The controller names belong to their respective vendors. Eufelia BACnet Simulator is not
affiliated with, or endorsed by, any of them.
The default profiles approximate equipment from eight vendors.

[Agent reference](llms.txt) · [Contributing](CONTRIBUTING.md) · [MIT license](LICENSE)

## Quick start

1. On Linux, macOS or Windows, install the [.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0).
2. From the repository root, run this command in a terminal or PowerShell.

   ```sh
   dotnet run --project src/Eufelia.BacnetSimulator -c Release -- --bind 127.0.0.1
   ```

3. Open `http://127.0.0.1:8425/` and select device 5101. Watch the damper position change.
4. Try the [Fault Lab](#fault-lab). Stop the simulator with Ctrl+C.

### Connect from another computer

On an isolated LAN, omit `--bind 127.0.0.1`. The default bind address is `0.0.0.0`.
Send a global Who-Is to UDP 47808 from the same subnet. A client on the
simulator's own computer should use a different source port.
Open the console on TCP 8425 at the simulator's address.

### Startup options

| To run | Add after `--` |
| --- | --- |
| A three-floor office with 50 controllers | `--template office-3floor-50` |
| Your own building | `--template site.json` |
| A fault on every controller that supports it | `--fault stuck-damper` |
| Faults on single controllers, by device ID | `--fault 5101:stuck-damper --fault 4231:low-delta-t` |
| A chosen date and time | `--start 2026-07-15T14:00` |
| A faster clock, or a paused one | `--speed 60`, with 0, 1, 10, 60 or 300 |
| Writes through a host name or proxy | `--allowed-host fieldnode.lan`, once for each name |
| Every option | `--help` |

For repeatable tests, combine `--start 2026-07-15T14:00` and `--speed 0`.
Wait for HTTP 200 from `/api/status`. Writes still work while paused.
Resume the clock to see physical changes.

### The lab

| Device | Modeled on | Address |
| --- | --- | --- |
| 7001 `AHU-01_PXC36` | Siemens PXC36.1-E.D | Net 3000, MAC 1 |
| 5101 `VAV-101_FEC2611` | Johnson Controls Metasys FEC2611 | Net 3000, MAC 2 |
| 2401 `VAV-102_ZN551` | Automated Logic ZN551 | Net 3000, MAC 3 |
| 3641 `FCU-103_ECY303` | Distech Controls ECLYPSE ECY-303 | Net 3000, MAC 4 |
| 1701 `VAV-104_PUB6438S` | Honeywell Spyder PUB6438S | Net 3000, MAC 5 |
| 4231 `EV-01_Belimo` | Belimo Energy Valve EV100 | Net 3000, MAC 6 |
| 1001 `VAV-105_MPV7A` | Schneider Electric SpaceLogic MP-V-7A | Net 3000, MAC 7 |
| 8001 `RTR-01_eBMGR` | Delta Controls enteliBUS eBMGR | The router itself |
| 8002 `VAV-201_DAC606` | Delta Controls DAC-606 | MS/TP net 3001, MAC 11 |
| 8003 `VAV-202_DAC606` | Delta Controls DAC-606 | MS/TP net 3001, MAC 12 |

[CONFORMANCE.md](CONFORMANCE.md) lists the BACnet services, objects and properties
that these controllers support, and what they do not.

## Offline simulation

The same executable can work entirely from local files. Try a hot day with
full occupancy, then run a leap year at one-minute intervals. Neither command
starts the BACnet or web server.

```sh
dotnet run -c Release --project src/Eufelia.BacnetSimulator -- offline scenario --weather hot --occupancy full --seed 42
dotnet run -c Release --project src/Eufelia.BacnetSimulator -- offline year --year 2024 --seed 42
```

| Task | Command | Output |
| --- | --- | --- |
| [Play a CSV or Excel recording](replay.md) | `offline replay --input history.csv --speed 10` | Timestamped readings on a shared clock |
| [Forecast the next day and week](learning.md) | `offline forecast --input history.csv --out future.json` | Hourly estimates, uncertainty and comparisons with three baselines |
| [Build a synthetic site](learning.md) | `offline synthesize --input history.csv --out site.json` | A simulator template with numbered devices and a comparison report |
| [Compare HVAC scenarios](scenario.md) | `offline scenario --weather hot --trace day.jsonl` | Two simulated days, one with normal weather and one with hot weather |
| [Run or resume a year](scenario.md) | `offline year --year 2024 --checkpoint year.json` | Monthly totals and a restart file |

For forecasting and synthesis, supply at least 28 days of history. Check the
held-out errors before relying on an estimate. Keep raw recordings, forecasts
and mapping files private because they can identify equipment.

See the [Linux benchmark guide](benchmarks/README.md) to measure reads,
simulation steps and offline jobs separately.

## Templates & Behaviors

A site is one JSON file. Save this as `site.json` and run it with
`--template site.json`. The damper then chases a setpoint that follows office hours.

```json
{
  "id": "training",
  "name": "Training office",
  "devices": [{
    "id": 4101,
    "name": "VAV-101",
    "systemGroup": "Zones",
    "points": [
      {"key": "Temp", "units": "DegreesCelsius", "initial": 24,
       "behavior": {"kind": "sine", "base": 24, "amplitude": 1, "periodSeconds": 3600}},
      {"key": "Target", "objectType": "AnalogValue", "units": "DegreesCelsius", "initial": 22,
       "behavior": {"kind": "schedule",
         "rules": [{"name": "Occupied", "days": [1, 2, 3, 4, 5], "from": "08:00", "to": "18:00",
                    "behavior": {"kind": "constant", "value": 22}}],
         "fallback": {"kind": "constant", "value": 26}}},
      {"key": "Damper", "objectType": "AnalogOutput", "units": "Percent",
       "behavior": {"kind": "pid", "pvRef": "Temp", "spRef": "Target",
                    "kp": 12, "ki": 0.05, "outMin": 0, "outMax": 100}},
      {"key": "Airflow", "units": "LitersPerSecond",
       "behavior": {"kind": "expression", "expression": "40 + 2.6 * ref(\"VAV-101.Damper\")"}}
    ]
  }]
}
```

| Behavior | What the point does | Main settings |
| --- | --- | --- |
| `constant` | Holds one value | `value` |
| `sine` | Swings around a base | `base`, `amplitude`, `periodSeconds` |
| `diurnal` | Follows the day, like outdoor air | `min`, `max`, `peakHour`, `noiseAmp` |
| `randomWalk` | Wanders in small steps between two limits | `base`, `step`, `min`, `max`, `seed` |
| `ramp` | Moves from start to end, once or in a loop | `start`, `end`, `durationSeconds`, `loop` |
| `pid` | Controls an output from a measurement and a setpoint | `pvRef`, `spRef`, `kp`, `ki`, `kd`, `reverseActing` |
| `thermalZone` | Solves the heat balance of a room | `outdoorRef`, `supplyRef`, `damperRef`, `occupancyRef` |
| `expression` | Calculates a formula from time and other points | `expression`, with `ref("Device.Point")` |
| `schedule` | Picks another behavior by day and time | `rules`, `fallback` |

For modes and stages, use `MultiStateInput`, `MultiStateOutput` or `MultiStateValue`.
States count from 1. Give `numberOfStates`, a `stateText` for each state, or both.

```json
{"key": "FanMode", "objectType": "MultiStateValue", "initial": 2,
 "numberOfStates": 3, "stateText": ["Off", "Low", "High"]}
```

Three sites are built in.

| Preset | Controllers | Points |
| --- | --- | --- |
| `lab-10-vendors` (default) | 10 | 186 |
| `office-3floor-50` | 50 | 615 |
| `campus-250` | 250 | 3,075 |

For load tests, `--template scale:500` generates any size from 50 to 4096.

## Web Console

The console is one page with no outside files, so it also works without internet.

![The fleet table shows ten simulated controllers and a stuck damper on VAV-101](media/fleet_table.png)

- **Fleet.** Table, grid or network tree, always at full width. Click a controller to open the inspector over it. Its width and state survive a reload.
- **Writes.** One bar serves the selected point. Priorities show what they mean, such as `P8 · Manual Operator`, and the 16-slot grid marks who is in control.
- **Clock.** Pause, run at up to 300x, or jump to warmup, occupied hours, setback or the weekend.
- **Live Wire Feed.** Inspect recent BACnet messages and compare them with host telemetry.

## Fault Lab

Select controller 5101 and apply `stuck-damper`. Watch the command (`DPR-O`)
change while position feedback (`DPR-POS`) stays at 8%. Clear the fault with `none`.
You can also start with `--fault 5101:stuck-damper` or use the HTTP example below.

![The VAV-101 inspector shows a changing damper command and position feedback stuck at 8%](media/damper_inspector.png)

| Fault ID | What to look for |
| --- | --- |
| `stuck-damper` | Damper feedback stays at 8% |
| `sensor-drift` | Temperature drifts up to 6 degrees C above the process |
| `fighting-coils` | Cooling and reheat run together |
| `override-locked` | A priority 8 command holds the output at 85% |
| `out-of-service-frozen` | A point stops following the process |
| `low-delta-t` | Return and supply temperatures converge on the energy valve |
| `malformed-reply` | Loopback clients receive a truncated packet |
| `slow-controller` | Replies take an extra 800 ms |

## REST & SSE API

Everything the console does goes through these endpoints on port 8425.

| Request | Purpose |
| --- | --- |
| `GET /api/health` | State, memory, traffic totals, the site-wide fault and `deviceFaults` for each controller |
| `GET /api/status` | Alias for `/api/health` |
| `GET /api/controllers` | Every controller with its main points |
| `GET /api/devices` | Alias for `/api/controllers`. Read the `controllers` array |
| `GET /api/snapshot` | All controllers, points, held priorities, clock and up to 50 packet summaries from the past 60 seconds |
| `GET /api/telemetry` | The last 60 seconds of host CPU, memory, network and disk |
| `GET /api/telemetry/stream` | The same as Server-Sent Events, once per second, for up to 8 clients |
| `GET /api/templates` | Presets and the active site |
| `GET /api/templates/current` | The active site as JSON, with your live edits |
| `POST /api/templates/validate` | Check a template and get the path of each error |
| `POST /api/templates/load` | Send `{"presetId":"campus-250"}` or a JSON string in `templateJson` |
| `POST /api/write` | Send `deviceId`, `pointName`, `value` and optional `priority` |
| `POST /api/out-of-service` | Send `deviceId`, `pointName` and boolean `outOfService` |
| `PUT /api/devices/{id}/points/{name}/behavior` | Replace the behavior of one point |
| `POST /api/clock` | Set `speedMultiplier`, `paused`, `jumpHour`, `dayOfWeek` or `jumpToIso` |
| `POST /api/fault` | Send `fault` and optional `deviceId`. Use `"none"` to clear |
| `POST /api/broadcast-iam` | Announce every controller again |

`priority` is 8 when you leave it out. A `null` value releases that priority.

Template uploads, exports, controller lists and snapshots share one request slot.
If the slot is busy, the API returns `503 Service Unavailable` with `Retry-After: 1`.
On hosts with a .NET heap budget of 128 MiB or less, template request bodies are
limited to 4 MiB and whole-site responses to 8 MiB. Template uploads also have
complexity limits, including 4,096 points per site. The API returns `413 Content Too Large`
when a template exceeds those limits and `503 Service Unavailable` when a whole-site
response exceeds its size limit. All three built-in sites fit. Generated
`scale:` sites above 250 controllers require a larger heap for HTTP loading.
Packet summaries expire during idle periods, while traffic totals count the whole run.

```sh
curl http://127.0.0.1:8425/api/write -H 'Content-Type: application/json' \
  -d '{"deviceId": 1001, "pointName": "EffTempSp", "value": 19.5, "priority": 8}'

curl http://127.0.0.1:8425/api/fault -H 'Content-Type: application/json' \
  -d '{"fault": "stuck-damper", "deviceId": 5101}'

curl -N http://127.0.0.1:8425/api/telemetry/stream
```

A fault without `deviceId`, or with `"all"`, replaces the faults of every controller.
The reply lists each fault that is active now, such as
`"deviceFaults": {"5101": "stuck-damper"}`.

### Host names and proxies

Writes require a recognized Host header. For a proxy or a custom name, pass
`--allowed-host fieldnode.lan` or set `FIELDNODE_ALLOWED_HOSTS` to a comma-separated
list. This check guards against DNS rebinding. Anyone who can reach the service can
still control it with a suitable client.

## Docker

For a local lab, run this from the repository root with Docker Compose.

```sh
docker compose up --build
```

Open the console at `http://127.0.0.1:8425/`. Both the web console and BACnet/IP
ports are published on loopback. Press Ctrl+C to stop the simulator.

On Linux, use host networking to receive BACnet broadcasts on an isolated LAN.

```sh
docker build -f packaging/docker/Dockerfile -t eufelia_bacnet_simulator .
docker run --rm --network host eufelia_bacnet_simulator
```

The Compose equivalent is `network_mode: host`. On Docker Desktop, use published
ports for local HTTP and unicast tests. LAN broadcast discovery may require running
the simulator directly on the host.

```sh
docker run --rm -p 127.0.0.1:47808:47808/udp -p 127.0.0.1:8425:8425 eufelia_bacnet_simulator
```

## Raspberry Pi Zero 2 W

Use 64-bit Raspberry Pi OS. Publish on a computer with the .NET 10 SDK.
Replace `student@pi.local` with your SSH destination.

```sh
dotnet publish src/Eufelia.BacnetSimulator -c Release -r linux-arm64 --self-contained true -p:PublishSingleFile=true -o tmp/pi
scp tmp/pi/eufelia-fieldnode student@pi.local:
ssh student@pi.local 'chmod +x eufelia-fieldnode && ./eufelia-fieldnode --bind 127.0.0.1'
```

For a persistent LAN service, [the deployment script](packaging/pi/deploy_fieldnode.sh)
installs [the systemd unit](packaging/pi/eufelia-fieldnode.service) over SSH with
noninteractive sudo. It listens on all interfaces. Start with the default lab on small boards.

## Pi Zero 2 W prototype benchmark

The [interactive report and raw data](https://surajmandalcell.github.io/eufelia_bacnet_simulator/benchmark.html)
cover 82 short trials on a Raspberry Pi Zero 2 W. An isolated Python and C
prototype returned ten JSON values per read over local Unix sockets.
These trials do not measure sustained .NET or BACnet/IP throughput.

With 4,096 models, three workers and 15-second updates, the Pi handled the
following four-second bursts. Results are medians of three trials.

| Scheduled load | Observed result |
| --- | --- |
| 20,000 reads/s | 19,995 replies/s during the burst, with 95% of replies within 33 ms |
| 50,000 reads/s | All 200,000 reads completed with a 12-second queue allowance. The backlog cleared in 5.69 extra seconds. |

The largest configuration tested, 16,384 models, used 75.3 MiB across the
server workers, measured as the sum of their peak resident sizes.

## Limits

The simulator uses IPv4 and a virtual router. It has no physical serial bus,
BACnet/SC or segmented request support. The models approximate equipment behavior.
See the [service and object tables](CONFORMANCE.md) for details.
