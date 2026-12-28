using System.Diagnostics;
using System.Text.Json;

namespace Eufelia.Tests;

public sealed class OfflineCliTests
{
    private static async Task<string> Run(int expectedExit, params string[] args)
    {
        var output = new DirectoryInfo(AppContext.BaseDirectory);
        var bin = Path.Combine(output.Parent!.Parent!.Parent!.Parent!.Parent!.FullName,
            "src", "Eufelia.BacnetSimulator", "bin", output.Parent.Name, "net10.0", "eufelia-fieldnode.dll");
        var info = new ProcessStartInfo("dotnet")
        {
            UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true,
            ArgumentList = { bin, "offline" }
        };
        foreach (var arg in args) info.ArgumentList.Add(arg);
        using var process = Process.Start(info)!;
        var stdout = process.StandardOutput.ReadToEndAsync();
        var stderr = process.StandardError.ReadToEndAsync();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        try { await process.WaitForExitAsync(timeout.Token); }
        finally { if (!process.HasExited) process.Kill(entireProcessTree: true); }
        string result = await stdout, error = await stderr;
        Assert.True(process.ExitCode == expectedExit, $"Exit {process.ExitCode}: {error}");
        Assert.DoesNotContain("Simulated BACnet/IP UDP", result);
        return expectedExit == 0 ? result : error;
    }

    [Fact]
    public async Task Offline_is_a_closed_set_of_commands()
    {
        var help = await Run(0, "--help");
        foreach (var name in new[] { "replay", "forecast", "synthesize", "scenario", "year" })
            Assert.Contains(name, help);
        Assert.Contains("Unknown offline command", await Run(2, "--bind", "127.0.0.1"));
        Assert.Contains("counterfactual", await Run(0, "scenario", "--hours", "1"));
        var year = JsonSerializer.Deserialize<JsonElement>(await Run(0, "year", "--year", "2024"));
        Assert.Equal(527040, year.GetProperty("stepsThisRun").GetInt64());
    }

    [Fact]
    public async Task Replay_output_feeds_forecast_and_anonymous_template_generation()
    {
        var folder = Directory.CreateTempSubdirectory("offline_cli_");
        try
        {
            string FileName(string name) => Path.Combine(folder.FullName, name);
            var start = new DateTimeOffset(2024, 1, 1, 0, 0, 0, TimeSpan.Zero);
            var input = FileName("room history.csv");
            var replay = FileName("replay.csv");
            var forecast = FileName("forecast.json");
            var site = FileName("site.json");
            var review = FileName("review.json");
            const string point = "OriginalSite.AirTemp";
            File.WriteAllLines(input, Enumerable.Range(0, 35 * 24)
                .Select(i => $"{start.AddHours(i):O},{point},{18 + i % 6},C,good")
                .Prepend("timestamp,point,value,unit,quality"));
            var played = await Run(0, "replay", "--input", input, "--speed", "1000000");
            File.WriteAllText(replay, played);
            Assert.Equal(841, File.ReadLines(replay).Count());
            await Run(0, "forecast", "--input", replay, "--out", forecast);
            var report = JsonSerializer.Deserialize<JsonElement>(File.ReadAllText(forecast));
            Assert.Equal(start.AddDays(35), report.GetProperty("forecastStart").GetDateTimeOffset());
            Assert.Equal(2, report.GetProperty("forecasts").GetArrayLength());
            await Run(0, "synthesize", "--input", replay, "--review", review);
            Assert.Contains(point, File.ReadAllText(review));
            await Run(0, "synthesize", "--input", replay, "--map", review, "--out", site);
            Assert.DoesNotContain("OriginalSite", File.ReadAllText(site));
            Assert.DoesNotContain("OriginalSite", File.ReadAllText(site + ".report.json"));
        }
        finally { folder.Delete(true); }
    }
}
