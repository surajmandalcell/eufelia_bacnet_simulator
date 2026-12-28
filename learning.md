# Forecast and synthesize from point history

Both commands run offline. They use the history importer for long or wide CSV and XLSX.
For example, a long CSV starts like this.

```csv
timestamp,point,value,unit,quality
2025-01-06T00:00:00Z,Plant.Load,14,kW,good
2025-01-06T00:00:00Z,Plant.Occupancy,0,,good
```

Supply at least 28 days. Use months of readings to capture seasonal change.
For each point and UTC instant, the last input row wins. A blank or bad-quality
correction removes the earlier value. The commands average the remaining valid
readings in each UTC hour. An hour with no valid readings stays empty.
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

| JSON field | Meaning |
| --- | --- |
| `model` | Errors over all valid target hours |
| `baseline` | Persistence uses the last valid reading. Yesterday repeats the previous day. Last week repeats the previous week. |
| `matchedModel` | Model scores on exactly the hours available for this baseline |
| `baselineWinsMae` | True when the baseline has lower mean absolute error |
| `mae`, `rmse` | Mean absolute error and root mean squared error in the point's unit |
| `meanAbsolutePeakHours` | Mean absolute difference between the first highest readings in each window, in hours |

Check sample counts. A baseline with no paired samples has no error fields.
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
scaled to the typical size of the model errors. Sensors on a controller share
a noise seed for each hour. Binary schedules use a threshold of 0.5.
Each sensor has a companion such as `P001_available`. Ignore the numeric reading
while that flag is zero. The template rounds the average missing hours per week
and assigns gaps to the hours most often missing. Rare outages can round to zero.

The report comes from scanning the compiled template hourly over the unseen test
period. Compare means, percentiles, missing hours, first peak times in paired
24-hour windows, and pairwise Pearson correlations. Each correlation uses the
available pairs in its own series. Constant values or too few pairs can leave a
correlation undefined. The report and template use synthetic identifiers, but
their statistics can still reveal operating patterns.

The template needs no source history. To run it later on an isolated training
network, start the simulator with the clock set to the intended UTC schedule.
This separate command starts the normal network service.

```sh
eufelia-fieldnode --template site.json --start 2025-01-06T08:00
```
