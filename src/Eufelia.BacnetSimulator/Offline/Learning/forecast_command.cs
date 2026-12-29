namespace Eufelia.FieldNode.Offline;

internal static class ForecastCommand
{
    public static int Run(string[] args) => LearningCli.Execute(args,
        "offline forecast --input HISTORY --out FORECAST.json", ["--input", "--out"], options =>
        {
            var grid = HistoryGrid.Load(options["--input"]);
            LearningCli.Write(options["--out"], Forecast(grid));
        });

    private sealed class Score
    {
        public readonly List<double> Errors = [];
        private double _squared, _timing;
        private int _windows;

        public void Add(List<(int Hour, double Actual, double Estimate)> window)
        {
            if (window.Count == 0) return;
            foreach (var row in window)
            {
                double error = row.Actual - row.Estimate;
                Errors.Add(Math.Abs(error));
                _squared += error * error;
            }
            // Timing needs a unique maximum on each side of the same paired hours.
            if (window.Count < 2) return;
            var actual = window.MaxBy(r => r.Actual);
            var estimate = window.MaxBy(r => r.Estimate);
            if (window.Count(r => r.Actual == actual.Actual) != 1 ||
                window.Count(r => r.Estimate == estimate.Estimate) != 1) return;
            _timing += Math.Abs(actual.Hour - estimate.Hour);
            _windows++;
        }

        public double? Mae => Errors.Count == 0 ? null : Errors.Average();
        public object Summary() => new
        {
            samples = Errors.Count, windows = _windows, Mae,
            rmse = Errors.Count == 0 ? (double?)null : Math.Sqrt(_squared / Errors.Count),
            meanAbsolutePeakHours = _windows == 0 ? (double?)null : _timing / _windows
        };
    }

    // A missing baseline removes that hour only from its own paired comparison.
    private sealed class Evaluation
    {
        private static readonly string[] Names = ["persistence", "yesterday", "lastWeek"];
        public readonly Score Model = new();
        private readonly Score[] _reference = [new(), new(), new()];
        private readonly Score[] _matched = [new(), new(), new()];

        public void Add(double?[] history, int origin, double[] prediction)
        {
            var observed = new List<(int Hour, double Actual, double Estimate)>();
            for (int h = 0; h < prediction.Length; h++)
                if (history[origin + h] is double actual) observed.Add((h, actual, prediction[h]));
            Model.Add(observed);

            double? last = null;
            for (int k = origin - 1; k >= 0 && last is null; k--) last = history[k];
            for (int j = 0; j < Names.Length; j++)
            {
                var baseline = new List<(int, double, double)>();
                var matched = new List<(int, double, double)>();
                foreach (var row in observed)
                {
                    double? estimate = j switch
                    {
                        0 => last,
                        1 => history[origin - 24 + row.Hour % 24],
                        _ => history[origin - 168 + row.Hour]
                    };
                    if (estimate is not double value) continue;
                    baseline.Add((row.Hour, row.Actual, value));
                    matched.Add(row);
                }
                _reference[j].Add(baseline);
                _matched[j].Add(matched);
            }
        }

        public object Summary() => new
        {
            model = Model.Summary(),
            comparisons = Names.Select((name, j) => new
            {
                name, baseline = _reference[j].Summary(), matchedModel = _matched[j].Summary(),
                baselineWinsMae = _reference[j].Mae is double baseline && _matched[j].Mae is double model
                    ? baseline < model : (bool?)null
            })
        };
    }

    private static Evaluation[] Evaluate(HistoryGrid grid, HistoryModel[] fit, int start, int horizon)
    {
        var scores = fit.Select(_ => new Evaluation()).ToArray();
        for (int origin = start; origin < start + grid.Window; origin += horizon)
        {
            var predictions = HistoryModel.Predict(grid, fit, origin, horizon);
            for (int j = 0; j < fit.Length; j++)
                scores[j].Add(grid.Channels[j].Values, origin, predictions[j]);
        }
        return scores;
    }

    private static object Forecast(HistoryGrid grid)
    {
        var train = HistoryModel.Train(grid, grid.Validation);
        var production = HistoryModel.Train(grid, grid.Hours);
        var next = HistoryModel.Predict(grid, production, grid.Hours, 168);
        var forecasts = new List<object>();
        foreach (var horizon in new[] { 24, 168 })
        {
            var validation = Evaluate(grid, train, grid.Validation, horizon);
            var test = Evaluate(grid, train, grid.Test, horizon);
            for (int j = 0; j < production.Length; j++)
            {
                var channel = grid.Channels[j];
                var width = HistoryModel.Quantile(validation[j].Model.Errors.Order().ToArray(), .9);
                var binary = production[j].Binary;
                var hours = next[j].Take(horizon).Select((estimate, h) => new
                {
                    time = grid.At(grid.Hours + h), estimate,
                    lower90 = binary ? Math.Max(0, estimate - width) : estimate - width,
                    upper90 = binary ? Math.Min(1, estimate + width) : estimate + width
                }).ToArray();
                forecasts.Add(new
                {
                    channel.Point, channel.Unit, horizonHours = horizon, label = horizon == 24 ? "24h" : "7d",
                    validation = validation[j].Summary(), test = test[j].Summary(), hours
                });
            }
        }
        return new
        {
            kind = "forecast", trainStart = grid.Start, validationStart = grid.At(grid.Validation),
            testStart = grid.At(grid.Test), forecastStart = grid.At(grid.Hours),
            productionModels = production.Select((m, j) => new
            {
                grid.Channels[j].Point, m.SeasonalAmplitude, m.Threshold,
                lagOneHourDriver = m.Driver is int driver ? grid.Channels[driver].Point : null, m.Gain,
                anomalies = m.Anomalies.Select(grid.At)
            }),
            forecasts
        };
    }
}
