using System.Text.Json;
using Eufelia.FieldNode;
using Eufelia.FieldNode.Offline;
using Eufelia.FieldNode.Simulation;
using Eufelia.FieldNode.Templates;
using Xunit.Abstractions;

namespace Eufelia.Tests;

public sealed class SyntheticNoiseTests(ITestOutputHelper output) : IDisposable
{
    readonly DirectoryInfo folder = Directory.CreateTempSubdirectory("noise_");
    static readonly DateTime Start = new(2025, 1, 6, 0, 0, 0, DateTimeKind.Utc);
    const int Week = 168;
    public void Dispose() => folder.Delete(true);

    // Four balanced training weeks have an exact median of 20 + hour in every slot.
    // The fifth week has orthogonal, identical and inverted deviations from sensor A.
    string Fixture()
    {
        string file = Path.Combine(folder.FullName, "sensors.csv");
        using var writer = File.CreateText(file);
        writer.WriteLine("timestamp,Room.A,Room.B,Room.C,Room.D");
        for (int i = 0; i < 5 * Week; i++)
        {
            int level = 20 + i % 24;
            int x = (i + i / Week) % 2 == 0 ? 1 : -1;
            int y = (i / 2 + i / Week) % 2 == 0 ? 1 : -1;
            writer.WriteLine($"{Start.AddHours(i):O},{level + x},{level + y},{level + x},{level - x}");
        }
        return file;
    }

    static double[][] Scan(string json)
    {
        var site = new CompiledSite(TemplateJson.Parse<SiteTemplate>(json), new Options(), true);
        var device = Assert.Single(site.Controllers).Device;
        var timer = new SimClock();
        var residuals = Enumerable.Range(0, 4).Select(_ => new double[Week]).ToArray();
        for (int i = 0; i < Week; i++)
        {
            timer.Apply(new(JumpToIso: Start.AddHours(4 * Week + i)));
            site.Scan(timer, 3600);
            for (int j = 0; j < residuals.Length; j++)
                residuals[j][i] = device.FindByName($"P{j + 1:D3}")!.PresentValue - (20 + i % 24);
        }
        return residuals;
    }

    // Independent two-pass calculation on a freshly loaded template.
    static double Pearson(double[] a, double[] b)
    {
        double x = a.Average(), y = b.Average();
        double cross = a.Zip(b, (u, v) => (u - x) * (v - y)).Sum();
        return cross / Math.Sqrt(a.Sum(u => (u - x) * (u - x)) * b.Sum(v => (v - y) * (v - y)));
    }

    [Theory]
    [InlineData("shared")]
    [InlineData("per-point")]
    public void Holdout_residuals_match_independent_scans_and_repeat_by_seed(string mode)
    {
        var file = Fixture();
        double[] Generate(string name, params string[] options)
        {
            string path = Path.Combine(folder.FullName, name + ".json");
            Assert.Equal(0, SynthesizeCommand.Run(["--input", file, "--out", path, .. options]));
            var report = JsonSerializer.Deserialize<JsonElement>(File.ReadAllText(path + ".report.json"));
            Assert.Equal(mode, report.GetProperty("noiseMode").GetString());
            var json = File.ReadAllText(path);
            var data = Scan(json);
            Assert.Equal(data.SelectMany(x => x), Scan(json).SelectMany(x => x));
            var pairs = report.GetProperty("correlations").EnumerateArray()
                .Where(p => p.GetProperty("right").GetString() == "P001").ToArray();
            Assert.Equal(3, pairs.Length);
            double[] reference = [0, 1, -1];
            for (int j = 0; j < pairs.Length; j++)
            {
                var pair = pairs[j];
                Assert.Equal(Week, pair.GetProperty("observedPairs").GetInt32());
                Assert.Equal(Week, pair.GetProperty("simulatedPairs").GetInt32());
                Assert.Equal(reference[j], pair.GetProperty("observedResidual").GetDouble(), 10);
                double r = Pearson(data[0], data[j + 1]);
                Assert.Equal(r, pair.GetProperty("simulatedResidual").GetDouble(), 10);
                if (mode == "shared") Assert.Equal(1, r, 10);
                else Assert.InRange(r, -.3, .3);
                output.WriteLine($"{mode} {name} A/{j + 2} n={Week} reference={reference[j]} simulated={r:F6}");
            }
            return data.SelectMany(x => x).ToArray();
        }
        var first = Generate("first", "--noise", mode, "--seed", "1");
        Assert.Equal(first, Generate("repeat", "--noise", mode, "--seed", "1"));
        Assert.NotEqual(first, Generate("second", "--noise", mode, "--seed", "2"));
        if (mode == "shared") Generate("original", "--noise", "shared");
        else Assert.Equal(first, Generate("default"));
    }

    [Theory]
    [InlineData("--noise", "unknown")]
    [InlineData("--seed", "1.5")]
    public void Reject_unknown_noise_settings_before_writing(string option, string value)
    {
        string path = Path.Combine(folder.FullName, "site.json");
        Assert.Equal(2, SynthesizeCommand.Run(["--input", Fixture(), "--out", path, option, value]));
        Assert.False(File.Exists(path));
        Assert.False(File.Exists(path + ".report.json"));
    }
}
