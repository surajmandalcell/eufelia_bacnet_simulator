using System.IO.Compression;
using System.Text.Json;
using Eufelia.FieldNode;
using Eufelia.FieldNode.Offline;
using Eufelia.FieldNode.Simulation;
using Eufelia.FieldNode.Templates;

namespace Eufelia.Tests;

public sealed class LearningTests : IDisposable
{
    private static readonly DateTimeOffset Start = new(2025, 1, 6, 0, 0, 0, TimeSpan.Zero);
    private readonly DirectoryInfo _folder = Directory.CreateTempSubdirectory("learning_");
    private string PathFor(string name) => Path.Combine(_folder.FullName, name);
    public void Dispose() => _folder.Delete(true);

    private string History(int days = 70, int lastWeekShift = 0)
    {
        var path = PathFor($"history_{lastWeekShift}.csv");
        using var writer = File.CreateText(path);
        writer.WriteLine("timestamp,point,value,unit,quality");
        for (int i = 0; i < days * 24; i++)
        {
            var now = Start.AddHours(i);
            bool occupied = i / 24 % 7 < 5 && now.Hour is >= 8 and < 17;
            int load = occupied ? 20 + now.Hour : 4;
            if (i >= (days - 7) * 24) load += lastWeekShift;
            if (i == 100) load = 9000;
            string quality = now.Hour == 3 ? "bad" : "good";
            writer.WriteLine($"{now:O},PrivatePlant.Load,{load},kW,{quality}");
            writer.WriteLine($"{now:O},PrivatePlant.Occupancy,{(occupied ? 1 : 0)},,good");
            writer.WriteLine($"{now:O},Unassigned,{2 * load},kW,good");
        }
        return path;
    }

    private JsonElement Forecast(string path, string output)
    {
        Assert.Equal(0, ForecastCommand.Run(["--input", path, "--out", PathFor(output)]));
        return JsonSerializer.Deserialize<JsonElement>(File.ReadAllText(PathFor(output)));
    }

    [Fact]
    public void Corrections_replace_the_exact_instant_before_averaging_and_can_erase_a_reading()
    {
        var path = PathFor("corrections.csv");
        using (var writer = File.CreateText(path))
        {
            writer.WriteLine("timestamp,point,value,unit,quality");
            writer.WriteLine($"{Start:O},Flow,900,kW,good");
            writer.WriteLine($"{Start.AddMinutes(30):O},Flow,10,L/s,good");
            for (int i = 1; i < 28 * 24; i++)
                writer.WriteLine($"{Start.AddHours(i):O},Flow,50,L/s,good");
            writer.WriteLine($"{Start.AddMinutes(90):O},Flow,20,L/s,good");
            writer.WriteLine($"{Start.AddHours(2):O},Flow,,L/s,good");
            writer.WriteLine($"{Start.AddHours(1):O},Flow,999,L/s,bad");
            writer.WriteLine($"{Start.ToOffset(TimeSpan.FromHours(2)):O},Flow,30,L/s,good");
        }
        var channel = Assert.Single(HistoryGrid.Load(path).Channels);
        Assert.Equal("L/s", channel.Unit);
        Assert.Equal(20d, channel.Values[0]);
        Assert.Equal(20d, channel.Values[1]);
        Assert.Null(channel.Values[2]);
        Assert.Equal(50d, channel.Values[3]);
    }

    [Fact]
    public void Half_hour_binary_samples_keep_fractional_means_and_bounded_forecasts_for_each_fit()
    {
        var path = PathFor("switch.csv");
        using (var writer = File.CreateText(path))
        {
            writer.WriteLine("timestamp,Switch");
            writer.WriteLine($"{Start:O},99");
            for (int i = 0; i < 28 * 24; i++)
            {
                bool validation = i >= 14 * 24 && i < 21 * 24;
                writer.WriteLine($"{Start.AddHours(i):O},{(validation ? 1 : 0)}");
                writer.WriteLine($"{Start.AddHours(i).AddMinutes(30):O},{(validation || i % 2 == 0 ? 1 : 0)}");
            }
        }
        var result = Forecast(path, "bounded.json");
        var forecasts = result.GetProperty("forecasts");
        Assert.Equal(2, forecasts.GetArrayLength());
        foreach (var forecast in forecasts.EnumerateArray())
        {
            var hours = forecast.GetProperty("hours");
            Assert.Equal(.5, hours[0].GetProperty("estimate").GetDouble());
            Assert.Equal(0d, hours[0].GetProperty("lower90").GetDouble());
            Assert.Equal(1d, hours[0].GetProperty("upper90").GetDouble());
            foreach (var hour in hours.EnumerateArray())
                foreach (var key in new[] { "estimate", "lower90", "upper90" })
                    Assert.InRange(hour.GetProperty(key).GetDouble(), 0d, 1d);
        }

        // The two replacement readings still average to 0.5, but only the full fit sees analog data.
        File.AppendAllText(path, $"{Start.AddDays(21):O},-1\n{Start.AddDays(21).AddMinutes(30):O},2\n");
        var grid = HistoryGrid.Load(path);
        Assert.Equal(.5, grid.Channels[0].Values[grid.Test]);
        Assert.True(HistoryModel.Train(grid, grid.Validation)[0].Binary);
        Assert.True(HistoryModel.Train(grid, grid.Test)[0].Binary);
        Assert.False(HistoryModel.Train(grid, grid.Hours)[0].Binary);

        var output = PathFor("switch_site.json");
        Assert.Equal(0, SynthesizeCommand.Run(["--input", path, "--out", output]));
        var site = TemplateJson.Parse<SiteTemplate>(File.ReadAllText(output));
        var point = Assert.Single(site.Devices[0].Points, p => p.Key == "P001");
        Assert.Equal(Eufelia.Core.Protocol.ObjectType.BinaryInput, point.ObjectType);
    }

    [Fact]
    public void Unit_first_reported_in_holdout_cannot_change_synthetic_site()
    {
        string Site(string unit)
        {
            var path = PathFor($"load_{unit}.csv");
            using (var writer = File.CreateText(path))
            {
                writer.WriteLine("timestamp,point,value,unit");
                for (int i = 0; i < 28 * 24; i++)
                    writer.WriteLine($"{Start.AddHours(i):O},Load,12,{(i >= 21 * 24 ? unit : "")}");
            }
            var output = PathFor($"site_{unit}.json");
            Assert.Equal(0, SynthesizeCommand.Run(["--input", path, "--out", output]));
            return File.ReadAllText(output);
        }
        Assert.Equal(Site("kW"), Site("Pa"));
    }

    [Fact]
    public void Malformed_worksheet_returns_input_error_without_creating_output()
    {
        var path = PathFor("broken.xlsx");
        using (var zip = ZipFile.Open(path, ZipArchiveMode.Create))
        using (var writer = new StreamWriter(zip.CreateEntry("xl/worksheets/sheet1.xml").Open()))
            writer.Write("<worksheet><row></worksheet>");
        var output = PathFor("output.json");
        Assert.Equal(2, ForecastCommand.Run(["--input", path, "--out", output]));
        Assert.Equal(2, SynthesizeCommand.Run(["--input", path, "--out", output]));
        Assert.Equal(2, SynthesizeCommand.Run(["--input", path, "--review", output]));
        Assert.False(File.Exists(output));
        Assert.False(File.Exists(output + ".report.json"));
    }

    [Fact]
    public void Forecast_keeps_validation_blind_and_reports_both_horizons_and_paired_baselines()
    {
        var result = Forecast(History(), "a.json");
        var shifted = Forecast(History(lastWeekShift: 200), "b.json");
        Assert.Equal(Start.AddDays(42), result.GetProperty("validationStart").GetDateTimeOffset());
        Assert.Equal(Start.AddDays(56), result.GetProperty("testStart").GetDateTimeOffset());
        Assert.Equal(Start.AddDays(70), result.GetProperty("forecastStart").GetDateTimeOffset());
        var anomalies = result.GetProperty("productionModels")[0].GetProperty("anomalies");
        Assert.Contains(Start.AddHours(100), anomalies.EnumerateArray().Select(t => t.GetDateTimeOffset()));
        var forecasts = result.GetProperty("forecasts");
        Assert.Equal(6, forecasts.GetArrayLength());
        for (int j = 0; j < forecasts.GetArrayLength(); j++)
        {
            var item = forecasts[j];
            Assert.Equal(item.GetProperty("validation").GetRawText(),
                shifted.GetProperty("forecasts")[j].GetProperty("validation").GetRawText());
            var hours = item.GetProperty("hours");
            Assert.Equal(j < 3 ? 24 : 168, hours.GetArrayLength());
            Assert.Equal(Start.AddDays(70), hours[0].GetProperty("time").GetDateTimeOffset());
            Assert.All(hours.EnumerateArray(), h => Assert.InRange(h.GetProperty("estimate").GetDouble(),
                h.GetProperty("lower90").GetDouble(), h.GetProperty("upper90").GetDouble()));
            var comparisons = item.GetProperty("test").GetProperty("comparisons");
            Assert.Equal(["persistence", "yesterday", "lastWeek"],
                comparisons.EnumerateArray().Select(c => c.GetProperty("name").GetString()));
            foreach (var comparison in comparisons.EnumerateArray())
            {
                var baseline = comparison.GetProperty("baseline");
                Assert.Equal(baseline.GetProperty("samples").GetInt32(),
                    comparison.GetProperty("matchedModel").GetProperty("samples").GetInt32());
                if (baseline.GetProperty("windows").GetInt32() == 0)
                    Assert.False(baseline.TryGetProperty("meanAbsolutePeakHours", out _));
                else
                    Assert.True(baseline.GetProperty("meanAbsolutePeakHours").GetDouble() >= 0);
            }
        }
        Assert.Contains(shifted.GetProperty("forecasts")[0].GetProperty("test").GetProperty("comparisons")
            .EnumerateArray(), c => c.GetProperty("baselineWinsMae").GetBoolean());
    }

    [Fact]
    public void Sparse_forecast_separates_point_pairs_from_unique_peak_windows()
    {
        var path = PathFor("sparse.csv");
        using (var writer = File.CreateText(path))
        {
            writer.WriteLine("timestamp,Ramp,Steady");
            // Train on two identical weeks. Only Sunday has validation data.
            for (int i = 0; i < 28 * 24; i++)
            {
                int h = i % 24;
                int? value = (i / 24) switch
                {
                    < 14 or 20 => 2 + h,
                    21 when h == 0 => 5, // one pair, absolute error 3
                    23 => 25 - h,        // reversed ramp, peaks 23 hours apart
                    25 when h < 2 => 2,  // tied observations, absolute errors 0 and 1
                    _ => null
                };
                writer.WriteLine($"{Start.AddHours(i):O},{value},{(value.HasValue ? 2 : (int?)null)}");
            }
        }
        JsonElement Scores(string name) => Forecast(path, name).GetProperty("forecasts");
        var forecasts = Scores("ordered.json");
        var rows = File.ReadAllLines(path);
        File.WriteAllLines(path, rows.Take(1).Concat(rows.Skip(1).Reverse()));
        Assert.Equal(forecasts.GetRawText(), Scores("reversed.json").GetRawText());
        var test = forecasts[0].GetProperty("test");
        var model = test.GetProperty("model");
        Assert.Equal(27, model.GetProperty("samples").GetInt32());
        Assert.Equal(292d / 27, model.GetProperty("mae").GetDouble(), 10);
        Assert.Equal(Math.Sqrt(4610d / 27), model.GetProperty("rmse").GetDouble(), 10);
        Assert.Equal(1, model.GetProperty("windows").GetInt32());
        Assert.Equal(23, model.GetProperty("meanAbsolutePeakHours").GetDouble());
        var persistence = test.GetProperty("comparisons")[0].GetProperty("baseline");
        Assert.Equal(0, persistence.GetProperty("windows").GetInt32());
        Assert.False(persistence.TryGetProperty("meanAbsolutePeakHours", out _));
        var missing = test.GetProperty("comparisons")[2];
        Assert.Equal(0, missing.GetProperty("baseline").GetProperty("samples").GetInt32());
        Assert.False(missing.GetProperty("matchedModel").TryGetProperty("mae", out _));
        Assert.False(missing.TryGetProperty("baselineWinsMae", out _));
        var steady = forecasts[1].GetProperty("test");
        Assert.Equal(0, steady.GetProperty("model").GetProperty("windows").GetInt32());
        Assert.False(steady.GetProperty("comparisons")[0].GetProperty("baselineWinsMae").GetBoolean());
    }

    [Fact]
    public void Learns_seasonality_and_uses_the_other_points_previous_residual()
    {
        const int hours = 365 * 24;
        var random = new Random(77);
        var source = Enumerable.Range(0, hours).Select(_ => (double?)random.NextDouble()).ToArray();
        var target = Enumerable.Range(0, hours).Select(i =>
            30 + 7 * Math.Sin(Math.Tau * i / hours) + 2 * source[Math.Max(0, i - 1)]).ToArray();
        var grid = new HistoryGrid(Start, hours, [new("a", "", source), new("b", "", target)]);
        var models = HistoryModel.Train(grid, hours);
        Assert.Equal(0, models[1].Driver);
        Assert.InRange(models[1].SeasonalAmplitude, 6.8, 7.2);
        source[^1] = .1;
        double low = HistoryModel.Predict(grid, models, hours, 1)[1][0];
        source[^1] = .9;
        Assert.True(HistoryModel.Predict(grid, models, hours, 1)[1][0] > low + 1);
    }

    [Fact]
    public void Review_changes_groups_and_export_runs_without_source_or_holdout_values()
    {
        string input = History(), map = PathFor("review.json"), sitePath = PathFor("site.json");
        Assert.Equal(0, SynthesizeCommand.Run(["--input", input, "--review", map]));
        var review = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(map))!.AsArray();
        Assert.True(review[2]!["ambiguous"]!.GetValue<bool>());
        review[2]!["group"] = 2;
        File.WriteAllText(map, review.ToJsonString());
        Assert.Equal(0, SynthesizeCommand.Run(["--input", input, "--map", map, "--out", sitePath]));
        Assert.Equal(0, SynthesizeCommand.Run(["--input", History(lastWeekShift: 200),
            "--map", map, "--out", PathFor("shifted.json")]));
        var json = File.ReadAllText(sitePath);
        Assert.Equal(json, File.ReadAllText(PathFor("shifted.json")));
        Assert.DoesNotContain("PrivatePlant", json);
        Assert.DoesNotContain("Unassigned", json);
        var site = new CompiledSite(TemplateJson.Parse<SiteTemplate>(json), new Options(), true);
        Assert.Equal(2, site.Controllers.Length);
        var clock = new SimClock();
        double Read(int hour, string name)
        {
            clock.Apply(new(JumpToIso: Start.AddHours(hour).UtcDateTime));
            site.Scan(clock, 3600);
            return site.Controllers[0].Device.FindByName(name)!.PresentValue;
        }
        Assert.Equal(0, Read(3, "P001_available"));
        Assert.Equal(1, Read(10, "P001_available"));
        Assert.Equal(1, Read(10, "Occupied"));
        Assert.Equal(0, Read(5 * 24 + 10, "Occupied"));
        Assert.True(Read(10, "P001") > Read(23, "P001"));
        var report = JsonSerializer.Deserialize<JsonElement>(File.ReadAllText(sitePath + ".report.json"));
        Assert.Equal(3, report.GetProperty("correlations").GetArrayLength());
        var point = report.GetProperty("points")[0];
        Assert.Equal(14, point.GetProperty("simulated").GetProperty("missingHours").GetInt32());
        Assert.Equal(14, point.GetProperty("peakTiming").GetProperty("windows").GetInt32());
    }

    [Fact]
    public void Short_history_and_unknown_options_cannot_overwrite_files()
    {
        string shortFile = History(27);
        Assert.Equal(2, ForecastCommand.Run(["--input", shortFile, "--out", PathFor("short.json")]));
        Assert.False(File.Exists(PathFor("short.json")));
        Assert.Equal(2, SynthesizeCommand.Run(["--unknown", shortFile]));
        string file = History();
        string original = File.ReadAllText(file);
        Assert.Equal(2, ForecastCommand.Run(["--input", file, "--out", file]));
        Assert.Equal(original, File.ReadAllText(file));
    }
}
