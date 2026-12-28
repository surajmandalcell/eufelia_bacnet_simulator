using System.Text.Json;
using Eufelia.FieldNode;
using Eufelia.FieldNode.Offline;
using Eufelia.FieldNode.Simulation;
using Eufelia.FieldNode.Templates;
using Xunit.Abstractions;

namespace Eufelia.Tests;

[CollectionDefinition(nameof(ScenarioTests), DisableParallelization = true)]
public sealed class ScenarioCollection;

[Collection(nameof(ScenarioTests))]
public sealed class ScenarioTests(ITestOutputHelper output)
{
    private static readonly ScenarioInputs Summer = new(new(2024, 7, 15));

    [Fact]
    public void Actuator_lag_interlocks_and_heat_balance_hold_at_each_step()
    {
        var inputs = Summer with { Damper = 100, Valve = 100, Weather = "hot", Occupancy = "full" };
        var model = new ScenarioModel(inputs);
        var previous = 23.0;
        for (int i = 0; i < 1440; i++)
        {
            Assert.True(model.Step());
            var z = model.Samples[0];
            if (i == 0)
            {
                Assert.InRange(z.DamperPercent, 1, 99);
                Assert.InRange(z.CoolingPercent, 1, 99);
                Assert.InRange(Math.Abs(z.RoomC - previous), 0, .2);
            }
            Assert.InRange(z.AirflowLps, 0, 350);
            Assert.Equal(z.DamperPercent * 3.5, z.AirflowLps, 10);
            Assert.Equal(0, z.CoolingPercent * z.HeatingPercent);
            Assert.InRange(z.SupplyC, 11, z.MixedC);
            Assert.Equal(.0012 * z.AirflowLps * (z.SupplyC - z.MixedC), z.CoilKw, 10);
            var residualKj = z.RoomNetKw * 60 - (z.RoomC - previous) * ScenarioModel.MassKjPerK;
            Assert.InRange(Math.Abs(residualKj), 0, 1e-10);
            Assert.Equal(Math.Abs(z.CoilKw) * inputs.Devices, model.PlantKw, 9);
            Assert.Equal(model.PlantKw / ScenarioModel.Cop + inputs.Devices * z.FanKw, model.ElectricKw, 9);
            Assert.Equal(z.RoomC, model.Site.Controllers[1].Device.FindByName("Room")!.PresentValue);
            previous = z.RoomC;
        }
        foreach (var disabled in new[] { inputs with { Fan = false }, inputs with { Damper = 0 } })
        {
            var off = new ScenarioModel(disabled);
            off.Step();
            Assert.Equal(0, off.Samples[0].AirflowLps);
            Assert.Equal(0, off.Samples[0].CoolingPercent);
            Assert.Equal(0, off.ElectricKw);
        }
        var closed = new ScenarioModel(inputs with { Valve = 0 });
        closed.Step();
        Assert.Equal(0, closed.PlantKw);
        Assert.True(closed.ElectricKw > 0);
        Assert.Equal(closed.Samples[0].MixedC, closed.Samples[0].SupplyC);
    }

    [Fact]
    public void Matched_inputs_and_faults_change_the_right_signals()
    {
        static ScenarioBatch Day(ScenarioInputs inputs)
        {
            var batch = new ScenarioBatch(inputs, 1);
            batch.RunTo(batch.Model.Origin.AddDays(1));
            return batch;
        }
        var normal = Day(Summer);
        var hot = Day(Summer with { Weather = "hot" });
        var empty = Day(Summer with { Occupancy = "empty" });
        Assert.Equal(normal.Total.PersonHours, hot.Total.PersonHours);
        Assert.True(hot.Total.ElectricKwh > normal.Total.ElectricKwh);
        Assert.Equal(0, empty.Total.PersonHours);
        Assert.True(empty.Total.ElectricKwh < normal.Total.ElectricKwh);
        var stuck = Day(Summer with { Fault = "stuck" }).Model.Samples[0];
        Assert.Equal(23, stuck.SensorC);
        Assert.NotEqual(stuck.RoomC, stuck.SensorC);
        var biased = new ScenarioModel(Summer with { Fault = "bias" });
        biased.Step();
        Assert.InRange(biased.Samples[0].SensorC, 26.9, 27.1);
    }

    [Fact]
    public void Worker_count_pause_seek_reset_and_restart_preserve_samples_and_events()
    {
        var inputs = Summer with { Fault = "random", Seed = 42, Devices = 8 };
        var serial = new ScenarioModel(inputs);
        var parallel = new ScenarioModel(inputs, 4);
        var different = new ScenarioModel(inputs with { Seed = 43 });
        bool fault = false, occupancy = false, signal = false;
        for (int i = 0; i < 1440; i++)
        {
            if (i == 600)
            {
                parallel.Clock.Apply(new(Paused: true));
                Assert.False(parallel.Step());
                parallel.Seek(i);
                Assert.False(parallel.Step());
                parallel.Clock.Apply(new(Paused: false));
            }
            serial.Step();
            parallel.Step();
            different.Step();
            Assert.True(serial.Samples.SequenceEqual(parallel.Samples));
            Assert.Equal(serial.ElectricKw, parallel.ElectricKw);
            for (int j = 0; j < inputs.Devices; j++)
            {
                var a = serial.Samples[j];
                var b = different.Samples[j];
                signal |= a.SensorC != b.SensorC;
                fault |= a.Fault != b.Fault;
                occupancy |= a.People != b.People;
                Assert.InRange(b.RoomC, 5, 50);
                Assert.InRange(b.DamperPercent, 0, 100);
                Assert.Equal(0, b.HeatingPercent * b.CoolingPercent);
            }
        }
        Assert.True(fault && occupancy && signal);
        parallel.Reset();
        var restart = new ScenarioModel(inputs);
        parallel.Step();
        restart.Step();
        Assert.True(parallel.Samples.SequenceEqual(restart.Samples));
        Assert.NotEqual(restart.Samples[0].SensorC, restart.Samples[1].SensorC);
    }

    [Fact]
    public void Point_change_callbacks_follow_device_order_even_with_parallel_scans()
    {
        var model = new ScenarioModel(Summer with { Devices = 32 }, 4);
        var events = new System.Collections.Concurrent.ConcurrentQueue<uint>();
        foreach (var controller in model.Site.Controllers.Skip(1))
            controller.Device.FindByName("Sensor")!.Changed += _ => events.Enqueue(controller.Device.Instance);
        model.Step();
        Assert.Equal(Enumerable.Range(1, 32).Select(i => (uint)i), events);
    }

    [Fact]
    public void Site_seed_survives_template_round_trip_and_separates_devices()
    {
        static double[] Read(SiteTemplate template)
        {
            var site = new CompiledSite(template, new Options(), true);
            var clock = new SimClock();
            clock.Apply(new(JumpToIso: new(2024, 7, 15)));
            site.Scan(clock, 1);
            return site.Controllers.SelectMany(c => c.Device.Objects.Select(p => p.PresentValue)).ToArray();
        }
        var site = new SiteTemplate("seed", "Seed", [.. Enumerable.Range(1, 64).Select(i =>
            new DeviceTemplate((uint)i, $"D{i}", [
                new("Noise", Behavior: new() { Kind = "diurnal", Min = 0, Max = 1, NoiseAmp = .1 }),
                new("Walk", Behavior: new() { Kind = "randomWalk", Min = 0, Max = 1, Base = .5, Step = .1 })
            ], 1, (byte)i))], Seed: 1);
        var values = Read(site);
        Assert.Equal(128, values.Distinct().Count());
        Assert.Equal(values, Read(TemplateJson.Parse<SiteTemplate>(JsonSerializer.Serialize(site, TemplateJson.Options))));
        Assert.NotEqual(values[0], Read(site with { Seed = 2 })[0]);
    }

    [Theory]
    [InlineData(3, 10, 23)]
    [InlineData(11, 3, 25)]
    [InlineData(2, 29, 24)]
    public void Calendar_uses_elapsed_hours_and_local_office_schedule(int month, int day, int hours)
    {
        var date = new DateOnly(2024, month, day);
        var batch = new ScenarioBatch(new(date, "America/New_York"), 1);
        var seen = new HashSet<DateTimeOffset>();
        int occupiedMinutes = 0;
        batch.RunTo(batch.Model.Midnight(date.AddDays(1)), m =>
        {
            Assert.True(seen.Add(m.Local));
            if (m.Samples[0].People > 0)
            {
                Assert.InRange(m.Local.Hour, 8, 17);
                occupiedMinutes++;
            }
        });
        Assert.Equal(hours, batch.Total.Hours);
        Assert.Equal(month == 2 ? 600 : 0, occupiedMinutes);
        Assert.Equal(month == 11 ? 120 : 60, seen.Count(t => t.Hour == 1));
        Assert.Equal(month == 3 ? 0 : 60, seen.Count(t => t.Hour == 2));
    }

    [Theory]
    [InlineData(1)]
    [InlineData(7)]
    public void Winter_and_summer_windows_compare_to_normal_one_second_scans(int month)
    {
        var inputs = Summer with { Start = new(2024, month, 15), Devices = 1 };
        var batch = new ScenarioBatch(inputs, 1);
        batch.RunTo(batch.Model.Origin.AddDays(1));
        var reference = new ScenarioModel(inputs with { StepSeconds = 1 });
        double kwh = 0;
        for (int i = 0; i < 86400; i++)
        {
            reference.Step();
            kwh += reference.ElectricKw / 3600;
        }
        var delta = Math.Abs(reference.Samples[0].RoomC - batch.Model.Samples[0].RoomC);
        output.WriteLine($"Month {month} one second {kwh:F5} kWh, minute {batch.Total.ElectricKwh:F5} kWh, end difference {delta:F5} C");
        Assert.InRange(Math.Abs(kwh - batch.Total.ElectricKwh) / kwh, 0, .05);
        Assert.InRange(delta, 0, .25);
    }

    [Fact]
    public void Leap_year_and_checkpoint_resume_match_uninterrupted_execution()
    {
        string path = Path.Combine(AppContext.BaseDirectory, $"year_{Guid.NewGuid():N}.json");
        try
        {
            var inputs = new ScenarioInputs(new(2024, 1, 1), "America/New_York", Fault: "random");
            var full = new ScenarioBatch(inputs, 1);
            var end = full.Model.Midnight(new(2025, 1, 1));
            var timer = System.Diagnostics.Stopwatch.StartNew();
            full.RunTo(end);
            timer.Stop();
            using var proc = System.Diagnostics.Process.GetCurrentProcess();
            output.WriteLine($"Full year {timer.Elapsed.TotalSeconds:F3} s, peak process {proc.PeakWorkingSet64} B, managed {GC.GetTotalMemory(false)} B");
            Assert.Equal(527040, full.Total.Steps);
            Assert.Equal(8784, full.Total.Hours);
            Assert.Equal(696, full.Months[1].Hours);
            Assert.Equal(743, full.Months[2].Hours);
            Assert.Equal(721, full.Months[10].Hours);
            Assert.True(full.Months[6].MeanOutdoorC > full.Months[0].MeanOutdoorC + 20);
            var part = new ScenarioBatch(inputs, 1);
            part.RunTo(full.Model.Midnight(new(2024, 12, 1)), checkpoint: path);
            Assert.InRange(new FileInfo(path).Length, 1, 128 * 1024);
            var resumed = new ScenarioBatch(inputs, 3, ScenarioBatch.Read(path));
            resumed.RunTo(end);
            Assert.Equal(full.Total, resumed.Total);
            Assert.Equal(full.Months, resumed.Months);
            Assert.True(full.Model.Samples.SequenceEqual(resumed.Model.Samples));
            File.WriteAllText(path, "{}");
            Assert.Equal(2, YearCommand.Run(["--resume", path]));
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public void Trace_and_command_checkpoint_preserve_order_across_worker_counts()
    {
        var prefix = Path.Combine(AppContext.BaseDirectory, $"scenario_{Guid.NewGuid():N}");
        var serial = prefix + "_one.jsonl";
        var parallel = prefix + "_four.jsonl";
        var checkpoint = prefix + ".json";
        var original = Console.Out;
        try
        {
            Console.SetOut(TextWriter.Null);
            string[] args = ["--hours", "1", "--start", "2024-07-15", "--fault", "random", "--seed", "-29"];
            Assert.Equal(0, ScenarioCommand.Run([.. args, "--workers", "1", "--trace", serial]));
            Assert.Equal(0, ScenarioCommand.Run([.. args, "--workers", "4", "--trace", parallel]));
            Assert.Equal(File.ReadAllBytes(serial), File.ReadAllBytes(parallel));
            Assert.Equal(120, File.ReadLines(serial).Count());
            Assert.Equal(2, ScenarioCommand.Run([.. args, "--trace", parallel]));
            Assert.Equal(0, YearCommand.Run(["--checkpoint", checkpoint, "--through-month", "1"]));
            Assert.Equal(744, ScenarioBatch.Read(checkpoint).Total.Hours);
            Assert.Equal(2, YearCommand.Run(["--checkpoint", checkpoint]));
            Assert.Equal(2, YearCommand.Run(["--resume", checkpoint, "--seed", "200"]));
            Assert.Equal(0, YearCommand.Run(["--resume", checkpoint, "--through-month", "2"]));
            Assert.Equal(1440, ScenarioBatch.Read(checkpoint).Total.Hours);
        }
        finally
        {
            Console.SetOut(original);
            File.Delete(serial);
            File.Delete(parallel);
            File.Delete(checkpoint);
        }
    }

    [Fact]
    public void Commands_write_machine_readable_results_and_reject_invalid_options()
    {
        var original = Console.Out;
        using var buffer = new StringWriter();
        try
        {
            Console.SetOut(buffer);
            Assert.Equal(0, ScenarioCommand.Run(["--weather", "normal", "--hours", "1"]));
            using var compare = JsonDocument.Parse(buffer.ToString());
            Assert.Equal(0, compare.RootElement.GetProperty("deltaElectricKwh").GetDouble());
            buffer.GetStringBuilder().Clear();
            Assert.Equal(0, YearCommand.Run(["--year", "2023", "--devices", "1"]));
            using var year = JsonDocument.Parse(buffer.ToString());
            Assert.Equal(8760, year.RootElement.GetProperty("total").GetProperty("hours").GetDouble());
            Assert.Equal(2, ScenarioCommand.Run(["--workers", "0"]));
            Assert.Equal(2, YearCommand.Run(["--step-seconds", "45"]));
            Assert.Equal(2, ScenarioCommand.Run(["--valve", "101"]));
            Assert.Equal(2, YearCommand.Run(["--zone", "Unknown/Timezone"]));
        }
        finally { Console.SetOut(original); }
    }
}
