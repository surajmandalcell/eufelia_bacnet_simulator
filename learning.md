# Forecast and synthesize from point history

Both commands run offline. They use the history importer for long or wide CSV and XLSX.
For example, a long CSV starts like this.

```csv
timestamp,point,value,unit,quality
2025-01-06T00:00:00Z,Plant.Load,14,kW,good
2025-01-06T00:00:00Z,Plant.Occupancy,0,,good
```

Supply at least 28 days. Use months of readings to capture seasonal change.
The importer skips [invalid Excel leap-day rows](replay.md#excel-dates) before
applying corrections. For each point and UTC instant, the last imported row wins.
A blank or bad-quality correction removes the earlier value.
The commands average the remaining valid readings in each UTC hour.
An hour with no valid readings stays empty.
Convert each point to a single unit before importing.

The last two periods are validation followed by test. Each lasts one fifth of the
history rounded down to whole weeks, with a minimum of one week. The earlier hours
are training data. Each point needs 168 valid training hours and 24 valid hours in
each later period. The limits are 128 points, 43,830 hours, two million point-hours
including gaps, and ten million input readings. Use dates from 1900 to 2154.
The commands use the [replay index](replay.md#limits) to sort corrections on disk.
Allow up to 64 bytes of temporary space per input reading.

Choose fresh output paths. The commands return 0 on success and 2 for input or file
errors. Use `--help` after either command for the option list.

## Forecast the next day and week

```sh
eufelia-fieldnode offline forecast --input history.csv --out forecast.json
```

The JSON contains both `24h` and `7d` forecasts for every point. The first estimate
is for the UTC hour after the last input hour. Each estimate has a lower and upper
bound. The half-width is the 90th percentile of absolute validation errors for that
point and horizon. This empirical range can be too narrow when conditions change.
Each fit checks for binary points before averaging. If every valid reading in
the fit is zero or one, estimates and bounds stay between zero and one even
when the hourly means are fractional.

The model uses the median for the hour of the week, falling back to the daily
median for that hour and then the point median. With at least 56 days it fits a
yearly sine and cosine to daily deviations for analog points. A partial year
gives less reliable seasonal estimates. Large deviations above a robust threshold
appear in `productionModels[].anomalies` and stay out of lag and noise estimates.
These flags describe unusual readings. They cannot diagnose a fault.

The model fits each point's deviation against the previous hour's deviation of
each candidate point, including itself. It uses the strongest absolute correlation
above 0.2 with at least 48 paired readings. Future hours use predicted deviations
recursively. Gaps at the origin give zero deviation.

### Read the evaluation

Model parameters stay fixed at the end of training for both evaluation periods.
Every 24 or 168 hours a new prediction starts using only observations before that
window. The final future forecast uses a separate fit on all history.

In each entry of `forecasts`, both `validation` and `test` contain a `model` score
and a `comparisons` array. The model uses every hour with an observed value.
Each comparison pairs observations with one baseline and scores `baseline` and
`matchedModel` on those same hours. A missing baseline reading affects only
that comparison.

| Comparison field | Meaning |
| --- | --- |
| `name` | `persistence` holds the last valid reading before the window. `yesterday` repeats the previous day. `lastWeek` repeats the previous week. |
| `baselineWinsMae` | `true` if the baseline has lower mean absolute error than the matched model, `false` for a tie or higher error. The field is absent when there are no pairs. |

Each score (`model`, `baseline` or `matchedModel`) reports two counts, even when
they are zero. The JSON omits a metric when its count is zero.

| Count | Metrics | What counts |
| --- | --- | --- |
| `samples` | `mae` (mean absolute error) and `rmse` (root mean squared error), both in the point's unit | Every hour with an observation and an estimate |
| `windows` | `meanAbsolutePeakHours` (mean absolute difference in peak times, in hours) | Each 24-hour or 168-hour window with at least two paired hours and a unique maximum on each side |

Peak timing uses only the paired hours. If the highest observation or estimate
occurs more than once, the window contributes only to the point errors.
A constant persistence forecast therefore has no timing score. The matched
model can still have one.

For example, the sparse forecast test predicts a rise of one unit per hour
from 2 to 25 each day.
One day has a single observation of 5 at midnight. Another has a complete
series falling from 25 to 2. A third has two readings of 2 in the first two
hours. The other days are empty. All 27 pairs contribute to the errors, but
only the complete day has two identifiable peaks. Its peaks are 23 hours
apart. The `24h` entry for `Ramp` gives this `test.model` score.

```json
{
  "samples": 27,
  "windows": 1,
  "mae": 10.814814814814815,
  "rmse": 13.066780044859588,
  "meanAbsolutePeakHours": 23
}
```

The previous week has no readings at the matching hours. Its entry in
`test.comparisons` contains only the name and counts.

```json
{
  "name": "lastWeek",
  "baseline": { "samples": 0, "windows": 0 },
  "matchedModel": { "samples": 0, "windows": 0 }
}
```

Forecast files contain the original point names.

## Generate a standalone building

```sh
eufelia-fieldnode offline synthesize --input history.xlsx --review private_map.json
eufelia-fieldnode offline synthesize --input history.xlsx --map private_map.json --out site.json --report comparison.json
```

Keep the review file private. It contains original names. Edit `group` to put points
on the same controller using the same integer from 1 to 128. Set `occupancy` to
true for points that indicate occupancy. Keep one row per original point.
The generator groups names by equipment prefix. Without a prefix, it marks
the match ambiguous and uses a previous point with absolute correlation above
0.8 or creates a separate group. Review even strong matches when multiple
devices share an operating schedule.

To accept inferred groups directly, omit `--map`. The default report path appends
`.report.json` to the template path.

```sh
eufelia-fieldnode offline synthesize --input history.csv --out site.json
```

Only training and validation readings shape the template. A unit first supplied
in the test period leaves the synthetic point without a unit. Each controller
has a binary `Occupied` point. Names containing "occup" identify occupancy
sources by default. Without one, the controller uses all its points as a proxy.
An average normalized activity of at least half indicates occupancy.

The template uses numbered devices and sensors, standard BACnet units where
recognized, and weekly hourly schedules. Analog levels include seeded variation
scaled to the typical size of the model errors. Binary schedules use a threshold of 0.5.
Each sensor has a companion such as `P001_available`. Ignore the numeric reading
while that flag is zero. The template rounds the average missing hours per week
and assigns gaps to the hours most often missing. Rare outages can round to zero.

### Choose how analog readings vary

The default `--noise per-point --seed 1` varies each sensor separately. Use
`--noise shared` without a seed to reproduce the original behavior, where
sensors on a controller share a seed for each hour. Both modes accept an
integer `--seed`. Repeat the same settings and input to reproduce the readings.
The report records `noiseMode` and `noiseSeed`. It omits `noiseSeed` when
you select `shared` without specifying a seed.

Shared noise can make unrelated sensors rise and fall together. Per-point
noise can lose a real relationship. Neither mode learns how to reproduce
opposite movements between sensors.

### Read the synthesis report

The simulator scans the compiled template hourly over the unseen test period.
Compare means, percentiles and missing hours in `points[].observed` and
`points[].simulated`. For `points[].peakTiming`, synthesis uses the first
maximum on each side, including ties. It counts 24-hour windows with at least
two paired hours in `windows` and omits `meanAbsoluteHours` when none qualify.

Each entry in `correlations` compares two sensors. `observed` and `simulated`
give Pearson correlations of the readings. `observedResidual` and
`simulatedResidual` measure how the sensors vary together after subtracting
each sensor's fitted level for that hour of the week. Each side uses its own
available pairs (`observedPairs` and `simulatedPairs`). The report omits
undefined correlations when a series is constant or has too few pairs.
The report and template use synthetic identifiers, but their statistics can
still reveal operating patterns.

### Run the template

The template needs no source history. To run it later on an isolated training
network, start the simulator with the clock set to the intended UTC schedule.
This separate command starts the normal network service.

```sh
eufelia-fieldnode --template site.json --start 2025-01-06T08:00
```
