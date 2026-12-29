using Eufelia.FieldNode.Simulation;
using Eufelia.FieldNode.Templates;

namespace Eufelia.FieldNode.Offline;

internal static class SyntheticComparison
{
    public static object Compare(HistoryGrid grid, CompiledSite simulator, double[][] levels, string noiseMode, int? noiseSeed)
    {
        var clock = new SimClock();
        var observed = grid.Channels.Select(c => c.Values[grid.Test..]).ToArray();
        var generated = grid.Channels.Select(_ => new double?[grid.Window]).ToArray();
        var observedResiduals = grid.Channels.Select(_ => new double?[grid.Window]).ToArray();
        var simulatedResiduals = grid.Channels.Select(_ => new double?[grid.Window]).ToArray();
        var keys = grid.Channels.Select((_, j) => $"P{j + 1:D3}").ToArray();
        var sensors = keys.Select(key =>
        {
            var device = simulator.Controllers.Single(c => c.Device.FindByName(key) != null).Device;
            return (Value: device.FindByName(key)!, Available: device.FindByName(key + "_available")!);
        }).ToArray();

        for (int i = 0; i < grid.Window; i++)
        {
            var time = grid.At(grid.Test + i);
            int slot = (int)time.DayOfWeek * 24 + time.Hour;
            clock.Apply(new(JumpToIso: time.UtcDateTime));
            simulator.Scan(clock, 3600);
            for (int j = 0; j < sensors.Length; j++)
            {
                if (sensors[j].Available.PresentValue > .5)
                    generated[j][i] = sensors[j].Value.PresentValue;
                // Subtract the same pre-holdout weekly level on each side, preserving gaps.
                double level = levels[j][slot];
                observedResiduals[j][i] = observed[j][i] - level;
                simulatedResiduals[j][i] = generated[j][i] - level;
            }
        }
        var correlations = new List<object>();
        for (int a = 0; a < keys.Length; a++)
            for (int b = 0; b < a; b++)
            {
                var real = Correlation.Pair(observed[a], observed[b], grid.Window);
                var synthetic = Correlation.Pair(generated[a], generated[b], grid.Window);
                correlations.Add(new
                {
                    left = keys[a], right = keys[b], observed = real.R, simulated = synthetic.R,
                    observedPairs = real.Count, simulatedPairs = synthetic.Count,
                    observedResidual = Correlation.Pair(observedResiduals[a], observedResiduals[b], grid.Window).R,
                    simulatedResidual = Correlation.Pair(simulatedResiduals[a], simulatedResiduals[b], grid.Window).R,
                    absoluteDifference = real.R - synthetic.R is double delta ? Math.Abs(delta) : (double?)null
                });
            }
        return new
        {
            kind = "synthetic holdout comparison", holdoutHours = grid.Window, noiseMode, noiseSeed,
            points = keys.Select((key, j) => new
            {
                key, observed = Distribution(observed[j]), simulated = Distribution(generated[j]),
                peakTiming = PeakTiming(observed[j], generated[j])
            }),
            correlations
        };
    }

    private static object Distribution(double?[] values)
    {
        var sorted = values.OfType<double>().Order().ToArray();
        double? Percentile(double p) => sorted.Length > 0 ? HistoryModel.Quantile(sorted, p) : null;
        return new
        {
            samples = sorted.Length, missingHours = values.Length - sorted.Length, mean = values.Average(),
            p05 = Percentile(.05), median = Percentile(.5), p95 = Percentile(.95)
        };
    }

    private static object PeakTiming(double?[] x, double?[] y)
    {
        var errors = new List<double>();
        for (int start = 0; start < x.Length; start += 24)
        {
            var paired = Enumerable.Range(start, 24).Where(i => x[i].HasValue && y[i].HasValue).ToArray();
            if (paired.Length < 2) continue;
            errors.Add(Math.Abs(paired.MaxBy(i => x[i]) - paired.MaxBy(i => y[i])));
        }
        return new { windows = errors.Count, meanAbsoluteHours = errors.Count == 0 ? (double?)null : errors.Average() };
    }
}
