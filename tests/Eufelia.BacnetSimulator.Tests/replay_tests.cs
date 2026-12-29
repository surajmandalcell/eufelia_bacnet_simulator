using System.IO.Compression;
using Eufelia.FieldNode.Offline;
using Eufelia.FieldNode.Simulation;

namespace Eufelia.Tests;

public sealed class ReplayTests : IDisposable
{
    readonly DirectoryInfo folder = Directory.CreateTempSubdirectory("replay_");
    static readonly DateTimeOffset Start = DateTimeOffset.Parse("2026-01-01T00:00:00Z");

    public void Dispose() => folder.Delete(true);

    string FileWith(string content)
    {
        string path = Path.Combine(folder.FullName, "history.csv");
        File.WriteAllText(path, content);
        return path;
    }

    [Fact]
    public void Historian_aliases_quotes_offsets_and_bad_quality_survive_import()
    {
        var samples = HistoryImport.Read(FileWith(""""
            Tag Name;Date Time;Reading;EU;Status
            "AHU;""7""";2026-01-01T05:30:00+05:30;12.375;°C;192
            B;2026-01-01T00:00:01Z;900;ppm;Uncertain
            B;2026-01-01T00:00:02Z;;ppm;Good
            B;2026-01-01T00:00:03Z;Infinity;ppm;
            """")).ToArray();
        Assert.Equal(new HistorySample(Start, "AHU;\"7\"", 12.375, "°C", "192"), samples[0]);
        Assert.Equal(TimeSpan.Zero, samples[0].Time.Offset);
        Assert.All(samples.Skip(1), s => Assert.Null(s.Value));
        Assert.Equal(["Uncertain", "missing", "invalid"], samples.Skip(1).Select(s => s.Quality));
    }

    [Fact]
    public void Wide_csv_maps_individual_quality_and_sparse_columns()
    {
        var samples = HistoryImport.Read(FileWith("""
            timestamp,"Zone, A [C]","Zone, A.quality",occupied
            1767225600,21,bad,on
            1767225601000,22,good
            """)).ToArray();
        Assert.Equal(new HistorySample(Start, "Zone, A", null, "C", "bad"), samples[0]);
        Assert.Equal(1d, samples[1].Value);
        Assert.Equal(new HistorySample(Start.AddSeconds(1), "Zone, A", 22, "C", "good"), samples[2]);
        Assert.Equal("missing", samples[3].Quality);
    }

    [Fact]
    public void Xlsx_resolves_sheet_shared_strings_inline_text_serial_dates_and_skipped_cells()
    {
        string path = Path.Combine(folder.FullName, "history.xlsx");
        using (var zip = ZipFile.Open(path, ZipArchiveMode.Create))
        {
            void Part(string name, string xml)
            {
                using var writer = new StreamWriter(zip.CreateEntry(name).Open());
                writer.Write(xml);
            }
            Part("xl/workbook.xml", """
                <workbook xmlns:r="urn:relationships"><workbookPr date1904="1"/>
                <sheets><sheet r:id="s1"/></sheets></workbook>
                """);
            Part("xl/_rels/workbook.xml.rels", """
                <Relationships><Relationship Id="s1" Target="worksheets/sheet3.xml"/></Relationships>
                """);
            Part("xl/sharedStrings.xml", "<sst><si><t>timestamp</t></si><si><t>flow [L/s]</t></si></sst>");
            Part("xl/worksheets/sheet3.xml", """
                <worksheet><sheetData>
                  <row><c r="A1" t="s"><v>0</v></c><c r="B1" t="s"><v>1</v></c>
                    <c r="C1" t="inlineStr"><is><t>Run</t></is></c></row>
                  <row><c r="A2"><v>1.5</v></c><c r="C2" t="b"><v>1</v></c></row>
                </sheetData></worksheet>
                """);
        }
        var items = HistoryImport.Read(path).ToArray();
        var time = new DateTimeOffset(1904, 1, 2, 12, 0, 0, TimeSpan.Zero);
        Assert.Equal(new HistorySample(time, "flow", null, "L/s", "missing"), items[0]);
        Assert.Equal(new HistorySample(time, "Run", 1, "binary", "good"), items[1]);
    }

    static HistorySample At(double seconds, double? value, string name = "T", string unit = "C") =>
        new(Start.AddSeconds(seconds), name, value, unit, value.HasValue ? "good" : "bad");

    [Fact]
    public void Jump_realigns_all_points_and_never_interpolates_discrete_missing_or_changed_units()
    {
        using var history = new HistoryIndex([
            At(10, 40), At(0, 20), At(0, 0, "Run", "binary"), At(7, 1, "Run", "binary"),
            At(2, 40, "Flow", "L/s"), At(8, null, "Flow", "L/s"), At(12, 80, "Flow", "L/s"),
            At(0, 0, "Damper", "%"), At(5, 1, "Damper", "fraction")
        ]);
        var replay = new ReplayClock(history, ["T", "Run", "Flow", "Damper"]);
        Assert.Null(replay.Snapshot().ElementAt(2).Value);
        var sim = new SimClock();
        sim.Apply(new(JumpToIso: Start.AddSeconds(4).UtcDateTime));
        replay.Sync(sim);
        var frame = replay.Snapshot().ToArray();
        Assert.All(frame, s => Assert.Equal(Start.AddSeconds(4), s.Time));
        Assert.Equal([28d, 0, 40, 0], frame.Select(s => s.Value));
        Assert.Equal("interpolated", frame[0].Quality);
        replay.Seek(Start.AddSeconds(10));
        Assert.Equal(At(10, 40), replay.Snapshot().First());
        Assert.Null(replay.Snapshot().ElementAt(2).Value);
        replay.Seek(Start.AddSeconds(7));
        Assert.Equal(1, replay.Snapshot().ElementAt(1).Value);
        replay.Rewind();
        Assert.Equal(20, replay.Snapshot().First().Value);
        Assert.Throws<ArgumentException>(() => replay.Seek(Start.AddTicks(-1)));
    }

    [Fact]
    public void Acceleration_emits_every_event_once_even_at_frame_boundaries_and_wraps()
    {
        using var history = new HistoryIndex([At(0, 1), At(.25, 2), At(1, 8), At(2, 10)]);
        var clock = new ReplayClock(history, ["T"], TimeSpan.FromSeconds(.5)) { Speed = 2, Loop = true };
        var output = new List<HistorySample>();
        clock.Play();
        clock.Advance(TimeSpan.FromSeconds(.5), output.Add);
        Assert.Equal([.25, .5, 1], output.Select(s => (s.Time - Start).TotalSeconds));
        Assert.Equal([2d, 4, 8], output.Select(s => s.Value));
        clock.Pause();
        clock.Advance(TimeSpan.FromHours(1), output.Add);
        Assert.Equal(Start.AddSeconds(1), clock.Now);
        clock.Play();
        clock.Advance(TimeSpan.FromSeconds(.625), output.Add);
        Assert.Equal([1.5, 2, 0, .25], output.Skip(3).Select(s => (s.Time - Start).TotalSeconds));
        clock.Loop = false;
        clock.Advance(TimeSpan.FromSeconds(10), output.Add);
        Assert.True(clock.Paused);
        Assert.Equal(At(2, 10), output.Last());
    }

    [Fact]
    public void Thousands_of_points_cross_sort_batches_and_last_correction_wins()
    {
        const int points = 4096;
        IEnumerable<HistorySample> Samples()
        {
            for (int second = HistoryIndex.BatchSize / points; second >= 0; second--)
                for (int id = 0; id < points; id++)
                    yield return At(second, second * points + id, $"T{id}");
            yield return At(16, 777, "T0");
        }
        using (var history = new HistoryIndex(Samples(), folder.FullName))
        {
            Assert.Equal(points, history.Points.Count);
            Assert.All(history.Points, p => Assert.Equal(17, p.Count));
            var clock = new ReplayClock(history);
            clock.Seek(Start.AddSeconds(12.99));
            Assert.Equal(Enumerable.Range(12 * points, points).Select(i => (double?)i),
                clock.Snapshot().Select(s => s.Value));
            clock.Seek(history.End);
            Assert.Equal(777, clock.Snapshot().First().Value);
            Assert.Single(folder.GetFiles());
        }
        Assert.Empty(folder.GetFiles());
    }

    [Fact]
    public void Blank_and_unknown_controls_preserve_the_paused_position_until_show_and_rewind()
    {
        string path = FileWith("""
            timestamp,point,value,unit,quality
            2026-01-01T08:00:00Z,Temp,20,C,good
            2026-01-01T08:00:00Z,Occupied,0,binary,good
            2026-01-01T08:00:03Z,Occupied,1,binary,good
            2026-01-01T08:00:04Z,Flow,,L/s,bad
            2026-01-01T08:00:08Z,Temp,24,C,good
            2026-01-01T08:00:09Z,Flow,32,L/s,good
            """);
        var output = new StringWriter();
        var error = new StringWriter();
        var input = new Script("\n \t \nunknown\nshow\nrewind\nquit\n");
        Assert.Equal(0, ReplayCommand.Run([path, "--paused", "--interpolate", "Temp",
            "--seek", "2026-01-01T08:00:04Z"], input, output, error, new StepTimer()));
        var rows = output.ToString().Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal(10, rows.Length);
        Assert.Equal(rows[1..4], rows[4..7]);
        Assert.Contains(rows[1..4], s => s.EndsWith(",Temp,22,C,interpolated", StringComparison.Ordinal));
        Assert.All(rows[7..], s => Assert.StartsWith("2026-01-01T08:00:00.", s));
        Assert.Equal(6, input.Reads);
        Assert.EndsWith($"Unknown replay control 'unknown'.{Environment.NewLine}", error.ToString());
        Assert.DoesNotContain("control ''", error.ToString());
    }

    sealed class StepTimer : TimeProvider
    {
        long now;
        public override long GetTimestamp() => now += 10 * TimestampFrequency;
    }

    sealed class Script(string text) : StringReader(text)
    {
        public int Reads { get; private set; }
        public override string? ReadLine()
        {
            Reads++;
            return base.ReadLine();
        }
    }

    [Theory]
    [InlineData("", "1")]
    [InlineData("play\n", "123")]
    public void Eof_stops_reading_and_finishes_only_active_playback(string script, string expected)
    {
        string path = FileWith("timestamp,T\n1767225600,1\n1767225601,2\n1767225602,3");
        var input = new Script(script);
        var output = new StringWriter();
        Assert.Equal(0, ReplayCommand.Run([path, "--paused"], input, output, TextWriter.Null, new StepTimer()));
        Assert.Equal(script.Length == 0 ? 1 : 2, input.Reads);
        var rows = output.ToString().Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal(expected, string.Concat(rows.Skip(1).Select(row => row.Split(',')[2])));
        var error = new StringWriter();
        Assert.Equal(2, ReplayCommand.Run([path + ".absent"], input, output, error));
        Assert.Contains("Replay failed", error.ToString());
    }

    [Fact]
    public void Interactive_cli_prints_snapshots_and_escaped_csv_then_plays_to_end()
    {
        string path = FileWith("""
            timestamp,point,value,unit,quality
            2026-01-01T00:00:00Z,"T,1",20,C,Good
            2026-01-01T00:00:02Z,"T,1",24,C,Good
            """);
        var output = new StringWriter();
        var error = new StringWriter();
        int code = ReplayCommand.Run(["--input", path, "--paused", "--interpolate", "T,1"],
            new StringReader("seek 2026-01-01T00:00:01Z\nrewind\nspeed 100000\nplay\n"), output, error);
        Assert.True(code == 0, error.ToString());
        var lines = output.ToString().Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal("timestamp,point,value,unit,quality", lines[0]);
        Assert.Equal("2026-01-01T00:00:01.0000000Z,\"T,1\",22,C,interpolated", lines[2]);
        Assert.Equal(lines[1], lines[3]);
        Assert.EndsWith("\"T,1\",24,C,Good", lines[4]);
    }

    [Theory]
    [InlineData(false, 672, 168)]
    [InlineData(true, 674, 146)]
    public void Excel_leap_day_is_checked_before_corrections_in_every_consumer(
        bool epoch1904, int count, int holdout)
    {
        string path = Path.Combine(folder.FullName, "boundary.xlsx");
        using (var zip = ZipFile.Open(path, ZipArchiveMode.Create))
        {
            using (var book = new StreamWriter(zip.CreateEntry("xl/workbook.xml").Open()))
                book.Write($"<workbook><workbookPr date1904=\"{(epoch1904 ? 1 : 0)}\"/></workbook>");
            using var sheet = new StreamWriter(zip.CreateEntry("xl/worksheets/sheet1.xml").Open());
            sheet.Write("""
                <worksheet><sheetData><row r="1">
                <c t="inlineStr"><is><t>timestamp</t></is></c>
                <c t="inlineStr"><is><t>quality</t></is></c>
                <c t="inlineStr"><is><t>T</t></is></c></row>
                """);
            int row = 10;
            void Add(double time, int value)
            {
                sheet.Write($"<row r=\"{row}\"><c><v>{time:R}</v></c><c r=\"C{row}\"><v>{value}</v></c></row>");
                row++;
            }
            for (int day = 33; day <= 61; day++)
                for (int hour = 0; hour < 24; hour++)
                    if (day != 60 || hour is 0 or 12) Add(day + hour / 24d, day * 100 + hour);
            Add(61.5, 99);
            sheet.Write("</sheetData></worksheet>");
        }
        var output = new StringWriter();
        var error = new StringWriter();
        Assert.Equal(0, ReplayCommand.Run([path, "--speed", "1000000"], TextReader.Null, output, error, new StepTimer()));
        var ledger = output.ToString().Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries).Skip(1)
            .Select(line => line.Split(',')).ToDictionary(row => DateTimeOffset.Parse(row[0]), row => row[2]);
        var before = new DateTimeOffset(epoch1904 ? 1904 : 1900, 2, epoch1904 ? 29 : 28, 0, 0, 0, TimeSpan.Zero);
        var after = before.AddDays(epoch1904 ? 2 : 1);
        Assert.Equal(count, ledger.Count);
        Assert.Equal("5900", ledger[before]);
        Assert.Equal("5912", ledger[before.AddHours(12)]);
        Assert.Equal("6100", ledger[after]);
        Assert.Equal("99", ledger[after.AddHours(12)]);
        if (epoch1904)
        {
            Assert.Empty(error.ToString());
            Assert.Equal("6000", ledger[before.AddDays(1)]);
            Assert.Equal("6012", ledger[before.AddDays(1).AddHours(12)]);
        }
        else
        {
            Assert.Contains("Row 658", error.ToString());
            Assert.Contains("Row 659", error.ToString());
            Assert.Contains("1900-02-29", error.ToString());
        }
        Assert.Equal(count, Assert.Single(HistoryGrid.Load(path).Channels).Values.Count(v => v.HasValue));
        string forecast = path + ".json", site = path + ".site";
        Assert.Equal(0, ForecastCommand.Run(["--input", path, "--out", forecast]));
        Assert.Equal(0, SynthesizeCommand.Run(["--input", path, "--out", site]));
        using var scores = System.Text.Json.JsonDocument.Parse(File.ReadAllText(forecast));
        using var report = System.Text.Json.JsonDocument.Parse(File.ReadAllText(site + ".report.json"));
        foreach (var horizon in scores.RootElement.GetProperty("forecasts").EnumerateArray())
            Assert.Equal(holdout, horizon.GetProperty("test").GetProperty("model").GetProperty("samples").GetInt32());
        Assert.Equal(holdout, report.RootElement.GetProperty("points")[0].GetProperty("observed").GetProperty("samples").GetInt32());
    }

    [Theory]
    [InlineData(0, "1899-12-31T00:00:00Z")]
    [InlineData(46023.08333333333, "2026-01-01T02:00:00Z")]
    [InlineData(46023.08333912037, "2026-01-01T02:00:00.500Z")]
    [InlineData(46023.5, "2026-01-01T12:00:00Z")]
    public void Default_excel_epoch_and_arbitrary_relationship_prefix(double serial, string expected)
    {
        string path = Path.Combine(folder.FullName, "standard.xlsx");
        using (var zip = ZipFile.Open(path, ZipArchiveMode.Create))
        {
            void Part(string name, string xml)
            {
                using var writer = new StreamWriter(zip.CreateEntry(name).Open());
                writer.Write(xml);
            }
            Part("xl/workbook.xml", """
                <workbook xmlns:rel="urn:relationships"><sheets><sheet rel:id="s2"/></sheets></workbook>
                """);
            Part("xl/_rels/workbook.xml.rels", """
                <Relationships><Relationship Id="s2" Target="/xl/worksheets/sheet2.xml"/></Relationships>
                """);
            Part("xl/worksheets/sheet2.xml", $"""
                <worksheet><sheetData>
                  <row><c t="inlineStr"><is><t>timestamp</t></is></c>
                    <c t="inlineStr"><is><r><t>Air</t></r><r><t>flow</t></r></is></c></row>
                  <row><c><v>{serial}</v></c><c><v>12</v></c></row>
                </sheetData></worksheet>
                """);
        }
        Assert.Equal(new HistorySample(DateTimeOffset.Parse(expected), "Airflow", 12, "", "good"),
            Assert.Single(HistoryImport.Read(path)));
    }

    [Fact]
    public void Pending_control_interrupts_accelerated_loop_after_complete_timestamp()
    {
        using var history = new HistoryIndex([At(0, 1), At(.001, 2), At(.001, 3, "B")]);
        var clock = new ReplayClock(history) { Loop = true, Speed = 1000000 };
        clock.Play();
        var events = new List<HistorySample>();
        clock.Advance(TimeSpan.FromTicks(100), events.Add, controlPending: () => true);
        Assert.Equal([2d, 3d], events.Select(e => e.Value));
        Assert.Equal(clock.End, clock.Now);
    }

    [Fact]
    public void Command_reports_unknown_points_and_rejects_zero_speed()
    {
        var path = FileWith("timestamp,Temp\n2026-01-01,12");
        var error = new StringWriter();
        Assert.Equal(2, ReplayCommand.Run([path, "--speed", "0"], TextReader.Null, TextWriter.Null, error));
        Assert.Contains("speed", error.ToString());
        Assert.Equal(2, ReplayCommand.Run([path, "--interpolate", "Typo"], TextReader.Null, TextWriter.Null, error));
        Assert.Contains("Typo", error.ToString());
    }

    [Theory]
    [InlineData("point,value\nA,42")]
    [InlineData("timestamp,point,value\nbad,A,42")]
    [InlineData("timestamp,point,value\n2026-01-01,A,\"")]
    [InlineData("timestamp,point,value\n2026-01-01,,42")]
    [InlineData("timestamp,A,A\n2026-01-01,42,12")]
    public void Malformed_input_fails_before_emitting_data(string content)
    {
        var output = new StringWriter();
        var error = new StringWriter();
        Assert.Equal(2, ReplayCommand.Run([FileWith(content)], TextReader.Null, output, error));
        Assert.Empty(output.ToString());
        Assert.Contains("Replay failed", error.ToString());
    }
}
