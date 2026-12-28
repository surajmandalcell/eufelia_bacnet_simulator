namespace Eufelia.FieldNode.Offline;

internal sealed class HistoryModel
{
    private const double Frequency = Math.Tau / (365.2425 * 24);
    private readonly double[] _week = new double[168];
    private double _sin, _cos;
    public double?[] Residuals { get; }
    public List<int> Anomalies { get; } = [];
    public double Threshold { get; }
    public double SeasonalAmplitude => Math.Sqrt(_sin * _sin + _cos * _cos);
    public double Noise { get; }
    public bool Binary { get; }
    public int? Driver { get; private set; }
    public double Gain { get; private set; }

    public static double Quantile(double[] sorted, double p)
    {
        double index = (sorted.Length - 1) * p;
        return double.Lerp(sorted[(int)index], sorted[(int)Math.Ceiling(index)], index % 1);
    }

    public double Normal(int i) => _week[i % 168] + Season(i);
    private double Season(int i) => _sin * Math.Sin(i * Frequency) + _cos * Math.Cos(i * Frequency);

    public HistoryModel(HistoryGrid.Channel channel, int end)
    {
        var values = channel.Values;
        var valid = Enumerable.Range(0, end).Where(i => values[i].HasValue).ToArray();
        var sorted = valid.Select(i => values[i]!.Value).Order().ToArray();
        Binary = channel.FirstNonBinaryHour is int first ? first >= end : sorted.All(v => v is 0 or 1);
        var center = Quantile(sorted, .5);
        void Calendar()
        {
            double Median(IEnumerable<int> indices) =>
                Quantile(indices.Select(i => values[i]!.Value - Season(i)).Order().ToArray(), .5);
            var day = valid.GroupBy(i => i % 24).ToDictionary(g => g.Key, g => Median(g));
            for (int i = 0; i < 168; i++) _week[i] = day.GetValueOrDefault(i % 24, center);
            foreach (var g in valid.GroupBy(i => i % 168))
                if (g.Count() >= 2) _week[g.Key] = Median(g);
        }
        Calendar();

        // Regress seasonal deviations after removing the weekly clock. Center both harmonics
        // on the observed period so a partial year does not force an arbitrary intercept.
        if (!Binary && end >= 24 * 56)
        {
            var days = valid.GroupBy(i => i / 24).Select(g => (
                Angle: (g.Key * 24 + 12) * Frequency,
                Offset: Quantile(g.Select(i => values[i]!.Value - Normal(i)).Order().ToArray(), .5))).ToArray();
            double a = days.Average(d => Math.Sin(d.Angle)), b = days.Average(d => Math.Cos(d.Angle));
            double ss = .05, cc = .05, sc = 0, sy = 0, cy = 0;
            double limit = 2 * (Quantile(sorted, .95) - Quantile(sorted, .05));
            foreach (var d in days)
            {
                double s = Math.Sin(d.Angle) - a, c = Math.Cos(d.Angle) - b;
                double y = Math.Clamp(d.Offset, -limit, limit);
                ss += s * s;
                cc += c * c;
                sc += s * c;
                sy += s * y;
                cy += c * y;
            }
            _sin = (cc * sy - sc * cy) / (ss * cc - sc * sc);
            _cos = (ss * cy - sc * sy) / (ss * cc - sc * sc);
            Calendar();
        }

        var absolute = valid.Select(i => Math.Abs(values[i]!.Value - Normal(i))).Order().ToArray();
        Threshold = Math.Max(1e-8, Math.Max(8.9 * Quantile(absolute, .5), 3 * Quantile(absolute, .9)));
        Residuals = new double?[end];
        foreach (var i in valid)
        {
            var error = values[i]!.Value - Normal(i);
            if (Math.Abs(error) > Threshold) Anomalies.Add(i);
            else Residuals[i] = error;
        }
        var clean = Residuals.OfType<double>().ToArray();
        Noise = clean.Length == 0 ? 0 : Math.Sqrt(clean.Average(e => e * e));
    }

    public static HistoryModel[] Train(HistoryGrid grid, int end)
    {
        var models = grid.Channels.Select(c => new HistoryModel(c, end)).ToArray();
        foreach (var m in models)
        {
            double best = .2;
            for (int j = 0; j < models.Length; j++)
            {
                var pair = Correlation.Pair(models[j].Residuals, m.Residuals, end, 1);
                if (pair.Count < 48 || pair.R is not double r || Math.Abs(r) <= best) continue;
                best = Math.Abs(r);
                m.Driver = j;
                m.Gain = pair.Slope * .95;
            }
        }
        return models;
    }

    public static double[][] Predict(HistoryGrid grid, HistoryModel[] models, int origin, int horizon)
    {
        var errors = models.Select((m, j) =>
        {
            double e = (grid.Channels[j].Values[origin - 1] - m.Normal(origin - 1)) ?? 0;
            return Math.Abs(e) > m.Threshold ? 0 : e;
        }).ToArray();
        var next = new double[models.Length];
        var result = models.Select(_ => new double[horizon]).ToArray();
        for (int h = 0; h < horizon; h++)
        {
            for (int j = 0; j < models.Length; j++)
            {
                var m = models[j];
                next[j] = m.Driver is int k ? Math.Clamp(m.Gain * errors[k], -m.Threshold, m.Threshold) : 0;
                var value = m.Normal(origin + h) + next[j];
                result[j][h] = m.Binary ? Math.Clamp(value, 0, 1) : value;
            }
            (errors, next) = (next, errors);
        }
        return result;
    }
}
