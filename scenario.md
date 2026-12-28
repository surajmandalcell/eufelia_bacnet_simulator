# Offline HVAC scenarios and annual runs

These commands simulate a synthetic building without opening network sockets.
The results are counterfactual experiments. They use no learned forecast or measured weather.

## Run a matched comparison

From the repository root, run each example once with a new output filename.

```sh
dotnet run -c Release --project src/Eufelia.BacnetSimulator -- offline scenario --start 2024-07-15 --hours 24 --seed 42 --weather hot --occupancy full --trace summer.jsonl
dotnet run -c Release --project src/Eufelia.BacnetSimulator -- offline scenario --weather normal --damper 75 --valve 80 --fan off
dotnet run -c Release --project src/Eufelia.BacnetSimulator -- offline scenario --fault random --workers 4 --devices 8 --seed 42 --trace faults.jsonl
```

The baseline uses normal weather, office occupancy, automatic actuators, an enabled fan and healthy sensors.
The alternate uses the requested inputs. Both start at the same local midnight with rooms at 23 °C and
closed actuators. The JSON summary reports both runs and alternate minus baseline deltas.
Use `--weather normal` to isolate another change. Defaults are `--start 2024-07-15 --hours 24`.
Duration is 1–8784 elapsed hours, so a 24-hour run can end away from local midnight.

The optional `--trace` streams one JSON line per interval, baseline first and then alternate.
Each row gives the interval start with its UTC offset, outdoor temperature, plant thermal demand,
electrical demand and devices ordered by ID. Sensor readings use the start of the interval.
Room temperatures show its end. A change in head count or sensor fault sets the corresponding
change flag. Read events in sample order, then device order, then occupancy before fault.
Fault codes are 0 for healthy, 1 for bias and 2 for stuck. Trace files grow with duration and device count.

## Run a calendar year

```sh
dotnet run -c Release --project src/Eufelia.BacnetSimulator -- offline year --year 2024 --zone America/New_York --seed 42 --fault random
dotnet run -c Release --project src/Eufelia.BacnetSimulator -- offline year --year 2024 --zone America/New_York --checkpoint yearly.json --through-month 6
dotnet run -c Release --project src/Eufelia.BacnetSimulator -- offline year --resume yearly.json --workers 2
```

The default year is 2024. The run includes January 1 through the last day of `--through-month`
(1–12, default 12). The engine steps in UTC and evaluates schedules in local time.
Spring skips an hour and autumn repeats it in zones with one-hour transitions.
For New York in 2024, February has 696 hours, March 743 and November 721.
Ambiguous or missing midnights at the requested boundaries are rejected.

The JSON output includes cumulative totals, 12 monthly entries in calendar order, the next UTC
sample, elapsed milliseconds and memory in bytes. Months beyond the selected end have zero steps.
Energy integrates kW over elapsed hours. Person-hours sum head count across all rooms.
Fault device-hours count each faulty device separately. Timing and memory describe the current
process and can vary. Compare the totals and months for reproducibility.

Use a new checkpoint path. At each month boundary the command writes a temporary file alongside
the checkpoint and replaces it after flushing. Resume reads the saved inputs, device states,
calendar position and running totals, then updates that same file. Only `--workers` and
`--through-month` may accompany `--resume`. Use the same simulator version and time zone rules.
An interruption can lose progress since the last completed month. The batch retains one state per
device and 12 summaries, independent of elapsed time. It does not retain traces.

## Shared options

| Option | Values and defaults |
| --- | --- |
| `--zone` | UTC by default. Use an installed time zone ID. Windows also maps America/New_York, Europe/London and Asia/Kolkata explicitly. |
| `--seed` | Signed 32-bit integer, default 1 |
| `--devices` | 1–48 zones plus one plant, default 4 zones |
| `--workers` | 1–64 parallel workers, default 1 |
| `--step-seconds` | 1, 5, 10, 15, 30 or 60, default 60 |
| `--weather` | normal, hot (+7 °C) or cold (−7 °C). Scenario defaults to hot and year defaults to normal. |
| `--occupancy` | office (default), empty or full. Office has 2–8 people per room on weekdays from 08:00 until 18:00. Full has eight at all times. |
| `--fault` | none (default), bias (+4 °C), stuck (hold the last reading) or random (4% bias and 4% stuck per device-hour) |
| `--damper` | Automatic by default. Set a fixed 0–100% target. |
| `--valve` | Automatic heating or cooling by default. A fixed 0–100% cooling target disables heating. |
| `--fan` | on (enabled by default) or off (no airflow or coil output) |

Use BACnet years 1900–2154. Each command accepts `--help` and returns 0 on success or 2 for invalid inputs or file errors.

## Physics and repeatability

The offline building uses the simulator's compiled site, schedule evaluator, simulation clock and
BACnet points. It has its own zone model. Existing vendor profiles and office presets retain their
original control loops. The plant sums absolute coil loads in device order and supplies unlimited
capacity at a constant coefficient of performance of 3. Electrical power adds cubic fan power.

Each zone mixes 20% outdoor air with recirculated room air. Damper and valve time constants are
90 and 120 seconds. The signed valve stroke prevents simultaneous heating and cooling.
Flow is 3.5 L/s per damper percentage point with a 0.1% shutoff. Without proven flow, the coil closes.
The supply approaches 11 °C for cooling or 37 °C for heating. Coil power in kW is
`0.0012 × flow × (supply − mixed)`. The zone uses the same airflow with the supply-to-room
temperature difference. It adds envelope, occupant, base and solar heat, then advances a
1,800 kJ/K lumped thermal mass by explicit Euler integration. The weather follows seasonal and
daily cycles for a synthetic northern-hemisphere climate. There is no humidity, plant saturation,
holiday calendar, inter-room heat transfer or warm-up period.

The offline seed selects independent samples by device, channel and UTC time bucket.
Sensor noise changes each minute, office occupancy every half-hour and faults hourly.
Pausing consumes no samples. Seeking replays from initial conditions, so the cost grows with
the requested offset. A saved year resumes directly. The regular JSON site template also
accepts an optional integer `seed` at its root. This mixes device and point identity with each
diurnal or random-walk behavior seed when compiling. Omitting it keeps the original behavior.
Offline replay and checkpoints apply only to this building.

## Verification

```sh
dotnet test tests/Eufelia.BacnetSimulator.Tests -c Release --filter FullyQualifiedName~ScenarioTests
```

One Windows x64 .NET 10.0.16 Release test run simulated 2024 in America/New_York with four
zones, one worker, seed 1, random faults and 60-second steps. The 527,040 scans took 1.111 s
without checkpoint I/O. The test process peaked at 84,086,784 bytes of working set and reported
5,570,440 managed bytes at the end. These figures include the test host. A December restart
with three workers reproduced every monthly total and the final device states exactly.

Two independent 24-hour windows used one zone, UTC, seed 1 and normal office conditions.
The reference used the same controller and physics at one-second intervals.

| Local date | 1 s electricity | 60 s electricity | Absolute final room difference |
| --- | ---: | ---: | ---: |
| 2024-01-15 | 14.66256 kWh | 14.66530 kWh | 0.00107 °C |
| 2024-07-15 | 7.44351 kWh | 7.44031 kWh | 0.00261 °C |
