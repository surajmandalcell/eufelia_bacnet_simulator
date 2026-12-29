# Replay recorded point histories

`offline replay` reads a local recording, builds a temporary index and writes simulated readings to standard output. It opens no BACnet or HTTP listener. Redirect the output to a new file. Redirecting to the input path would truncate the recording before replay starts.

Save this example as `room.csv`.

```csv
timestamp,point,value,unit,quality
2026-01-01T08:00:00Z,Temp,20,C,good
2026-01-01T08:00:00Z,Occupied,0,binary,good
2026-01-01T08:00:03Z,Occupied,1,binary,good
2026-01-01T08:00:04Z,Flow,,L/s,bad
2026-01-01T08:00:08Z,Temp,24,C,good
2026-01-01T08:00:09Z,Flow,32,L/s,good
```

Run at 10 times recorded speed, with a snapshot every two simulated seconds.

```sh
eufelia-fieldnode offline replay --input room.csv --speed 10 --interpolate Temp --interval 2 > simulated.csv
```

Replay starts with every point at the earliest timestamp. It then emits each recorded change at its original time, including changes between snapshots. When a change coincides with a snapshot, the snapshot includes that change once. Without `--interval`, playback emits only changes after the initial snapshot. The CSV header is `timestamp,point,value,unit,quality`. Diagnostics go to standard error. Invalid inputs return exit code 2.

## Control the clock

```sh
eufelia-fieldnode offline replay room.csv --paused --interpolate Temp --seek 2026-01-01T08:00:04Z
```

The first snapshot shows Temp at 22 C, Occupied at 1 and Flow with a blank value and bad quality. Enter one command per line.

| Command | Effect |
| --- | --- |
| `play` | Resume at the selected speed. |
| `pause` | Freeze simulated time and print a snapshot. |
| `seek 2026-01-01T08:00:02Z` | Jump within the recording and print every point at that instant. |
| `rewind` | Return to the beginning and print a snapshot. |
| `speed 0.5` | Set the multiplier from 0.001 to 1000000. The default is 1. |
| `loop on` or `loop off` | Repeat from the beginning or stop at the end. |
| `show` | Print a snapshot without moving the clock. |
| `quit` | End the session. |

Use `--interactive` to accept commands while playing. `--paused` enables controls and starts paused. Seek and rewind preserve the play state and restart the snapshot interval.

Replay ignores blank lines and lines containing only whitespace. An unknown command prints a warning to standard error and leaves the session open. For example, enter `unknown` and then `show` in the paused example above. The snapshot still shows Temp at 22 C. An invalid speed or a seek outside the recording still ends replay with exit code 2.

With looping off, an interactive session pauses at the end until you rewind or seek and play again. Closing standard input exits a paused session or lets active playback finish. Turn looping off before closing input if you want playback to stop at the end. `--loop` repeats until interrupted with Ctrl+C or turned off. A single timestamp plays once.

The clock uses elapsed time from a monotonic timer. Output speed depends on the reader keeping up. Replay retains recorded timestamps when output falls behind. During a long update a pending control takes effect after a complete timestamp.

## Prepare an export

Use UTF-8 CSV with commas, tabs, semicolons or pipes, or the first worksheet of an `.xlsx` workbook. Put the header first. Workbook cells use cached values. Replay reads shared and inline strings and sparse cells. It does not evaluate formulas or read legacy `.xls` files.

Long exports need a timestamp, point and value. Units and quality are optional. Header matching ignores case, spaces and underscores. For example, a historian can supply this tabular data.

```csv
Date Time;Tag Name;Reading;EU;Status
2026-01-01T13:30:00+05:30;Temp;20;C;192
2026-01-01T13:30:08+05:30;Temp;24;C;192
```

Wide exports have a column per point. Use brackets for units and append `.quality` to the point name for a quality column. A shared `quality` applies to points without their own column.

```csv
timestamp,Temp [C],Temp.quality,Occupied [binary]
2026-01-01T08:00:00Z,20,good,0
2026-01-01T08:00:04Z,,bad,1
```

- Use ISO 8601 timestamps with offsets, or Unix time in 10-digit seconds or 13-digit milliseconds. Replay converts to UTC and treats dates without offsets as UTC. Use a decimal point for numeric values.
- Point names are case sensitive. Rows can arrive out of order. The last imported row for the same point and instant wins.
- Blank quality defaults to `good`. Replay accepts `good`, `valid`, `ok`, `true`, `1`, `192`, `0xc0`, `good (192)` and `interpolated` regardless of case. Other quality labels remain visible with a null value. Map vendor-specific codes before import.
- Blanks and explicit missing tokens such as `N/A` produce `missing`. Unrecognized numbers produce `invalid`. On/off, active/inactive, occupied/unoccupied and true/false map to 1/0. A blank wide cell marks a gap. Omit a long-format row to keep the previous reading instead.
- Every point starts missing until its first sample. Values hold until the next sample, including after the final reading. A gap holds null until a valid reading arrives. There is no automatic expiry.
- Repeat `--interpolate POINT` for each continuous signal. Replay linearly interpolates between adjacent valid samples in the same unit and sets quality to `interpolated`. It preserves recorded values at their exact timestamps. Units `binary`, `bool`, `boolean`, `state`, `enum` and `on/off` always hold. Leave other discrete points out of the interpolation list.

### Excel dates

Replay, forecasting and synthesis use the workbook's date system. In the 1900 system, Excel reserves serial 60 for February 29, 1900, a date that never occurred. For every timestamp from 60 up to but excluding 61, the importer skips the entire row before rounding or applying corrections. It writes one warning per skipped row to standard error, using the worksheet row number even when rows have gaps.

```text
Row 658 skipped. Excel serial 60 refers to the nonexistent date 1900-02-29.
Row 659 skipped. Excel serial 60.5 refers to the nonexistent date 1900-02-29.
```

The importer rounds valid serial dates to the nearest millisecond. The same serials in a 1904 workbook are valid. All times below are UTC.

| Serial | 1900 system | 1904 system |
| --- | --- | --- |
| 59 | 1900-02-28 00:00 | 1904-02-29 00:00 |
| 59.5 | 1900-02-28 12:00 | 1904-02-29 12:00 |
| 60 | Skipped | 1904-03-01 00:00 |
| 60.5 | Skipped | 1904-03-01 12:00 |
| 61 | 1900-03-01 00:00 | 1904-03-02 00:00 |
| 61.5 | 1900-03-01 12:00 | 1904-03-02 12:00 |

Skipping 60 and 60.5 preserves the readings at 59 and 59.5. In either date system, if point `T` has value 6112 at 61.5 and a later row supplies 99 at 61.5, the index keeps 99.

## Use from C# in the simulator

```csharp
using Eufelia.FieldNode.Offline;
using Eufelia.FieldNode.Simulation;

using var index = new HistoryIndex(HistoryImport.Read("room.csv"));
var replay = new ReplayClock(index, ["Temp"], TimeSpan.FromSeconds(2));
var clock = new SimClock();
clock.Apply(new ClockChange(JumpToIso: index.Start.UtcDateTime.AddSeconds(4)));
replay.Sync(clock);
foreach (HistorySample sample in replay.Snapshot()) Console.WriteLine(sample);

replay.Rewind();
replay.Speed = 10;
replay.Play();
replay.Advance(TimeSpan.FromMilliseconds(400), sample => Console.WriteLine(sample));
replay.Pause();
```

Call `Sync` after a simulator jump or tick to sample its current time as UTC. For standalone playback, pass real elapsed time to `Advance`. Consume snapshots before moving the clock. Use one thread per index. `HistoryImport.Read(path)` alone streams samples in source order. Pass a `TextWriter` as the second argument to collect import warnings.

## Limits

The index sorts batches of 65,536 samples, then merges them into contiguous ranges on disk. It keeps a cursor per point and binary-searches each range on a jump. Up to 33,554,432 samples, 65,536 points and 65,536 distinct unit and quality labels fit. Allow up to 64 bytes of temporary disk per input sample during sorting and 32 bytes per retained sample during playback. Disposal closes and deletes the temporary files.

Rows allow 16,384 columns and 4,194,304 characters, with up to 65,536 characters per field. Point names allow 512 characters and units and quality labels allow 128 each. The workbook reader limits the worksheet to 1 GiB of expanded XML and the shared string table to 64 MiB and 500,000 entries.
