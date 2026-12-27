using System.Collections;
using System.Diagnostics;
using System.Reflection;
using System.Text;
using System.Text.RegularExpressions;

namespace Eufelia.Tests;

public sealed class FieldNodeLabPanelTests(FieldNodeRuntimeTests.PiHost host) : IClassFixture<FieldNodeRuntimeTests.PiHost>
{
    private Task<string> Page() => host.Http.GetStringAsync("/");
    private static string Part(string html, string tag) => Regex.Match(html, $"<{tag}>(.*?)</{tag}>", RegexOptions.Singleline).Groups[1].Value;

    [Fact]
    public async Task Is_one_balanced_HTML5_document()
    {
        var html = await Page();
        Assert.StartsWith("<!doctype html>", html);
        Assert.Contains("<html lang=\"en\">", html);
        Assert.Contains("name=\"viewport\"", html);
        var markup = Regex.Replace(html, "<(script|style)>.*?</\\1>", "", RegexOptions.Singleline);
        var open = new Stack<string>();
        foreach (Match tag in Regex.Matches(markup, @"<(/?)([a-z][a-z0-9]*)\b[^>]*?(/?)>"))
        {
            var name = tag.Groups[2].Value;
            if (tag.Groups[1].Value == "/") Assert.Equal(name, open.Pop());
            else if (tag.Groups[3].Value == "" && name is not ("meta" or "br" or "input")) open.Push(name);
        }
        Assert.Empty(open);
    }

    [Fact]
    public async Task Every_element_the_script_or_a_label_names_exists_once()
    {
        var html = await Page();
        var ids = Regex.Matches(html, "\\bid=\"([^\"]+)\"").Select(m => m.Groups[1].Value).ToArray();
        Assert.Equal(ids.Length, ids.Distinct().Count());
        var used = Regex.Matches(Part(html, "script"), @"\$\('([a-z]+)'\)")
            .Concat(Regex.Matches(html, "(?:aria-controls|aria-labelledby|data-copy)=\"([^\"]+)\"")).Select(m => m.Groups[1].Value);
        Assert.Empty(used.Except(ids));
    }

    [Theory]
    [InlineData(7, "Siemens")]
    [InlineData(5, "Johnson Controls")]
    [InlineData(24, "Automated Logic")]
    [InlineData(364, "Distech Controls")]
    [InlineData(8, "Delta Controls")]
    [InlineData(17, "Honeywell")]
    [InlineData(423, "Belimo")]
    [InlineData(10, "Schneider Electric")]
    public async Task Names_each_vendor_without_a_color(int vendor, string name) =>
        Assert.Matches($@"(?<!\d){vendor}:\['{name}','(Plant|Airside|Zones|Metering)'\]", await Page());

    [Fact]
    public async Task Uses_one_accent_on_neutral_surfaces()
    {
        var html = await Page();
        foreach (var color in new[] { "--canvas:#F6F8FB", "--slate:#0D1520", "--blue:#1F5FC4" }) Assert.Contains(color, html);
        // The script draws state through classes, so no controller can bring its own color.
        Assert.DoesNotMatch("#[0-9A-Fa-f]{6}", Part(html, "script").Replace("#DFE9F9", ""));
        Assert.DoesNotMatch(@"\.(stripe|slot|trunk|plate)\b", Part(html, "style"));
    }

    [Fact]
    public async Task Has_a_clock_bar_with_speeds_and_jumps()
    {
        var html = await Page();
        var speeds = Regex.Match(html, "id=\"speeds\".*?</div>", RegexOptions.Singleline).Value;
        Assert.Equal(["0", "1", "10", "60", "300"], Regex.Matches(speeds, "value=\"(\\d+)\"").Select(m => m.Groups[1].Value));
        foreach (var jump in new[] { "<b>06:00</b> Warmup", "<b>10:00</b> Occupied", "<b>22:00</b> Setback", "<b>Sat</b> Weekend" }) Assert.Contains(jump, html);
        var script = Part(html, "script");
        Assert.Contains("call('clock',body)", script);
        foreach (var field in new[] { "speedMultiplier:", "paused:", "jumpHour:", "dayOfWeek:" }) Assert.Contains(field, script);
    }

    [Fact]
    public async Task Switches_between_table_grid_and_tree_by_site_size()
    {
        var html = await Page();
        foreach (var (key, name) in new[] { ("table", "Fleet Table"), ("grid", "Clean Grid"), ("tree", "Network Tree") })
        {
            Assert.Matches($"<button value=\"{key}\" aria-pressed=\"(true|false)\">{name}</button>", html);
            Assert.Contains($"<div id=\"{key}\"", html);
        }
        var script = Part(html, "script");
        Assert.Contains("devices.length>25?'table':'grid'", script);
        Assert.Contains("const GROUPS=['All','Plant','Airside','Zones','Metering','Routing','Faulted']", script);
    }

    [Theory]
    [InlineData("constant", "value")]
    [InlineData("sine", "base", "amplitude", "periodSeconds", "phaseSeconds")]
    [InlineData("diurnal", "min", "max", "peakHour", "noiseAmp")]
    [InlineData("randomWalk", "base", "step", "min", "max")]
    [InlineData("ramp", "start", "end", "durationSeconds", "loop")]
    [InlineData("pid", "pvRef", "spRef", "kp", "ki", "kd", "outMin", "outMax", "reverseActing")]
    [InlineData("thermalZone", "outdoorRef", "supplyRef", "damperRef", "occupancyRef", "solarGainKw", "thermalMass", "baseLoadKw", "zoneOffsetC")]
    [InlineData("expression", "expression")]
    public async Task Edits_every_field_of_a_behavior(string kind, params string[] fields)
    {
        var script = Part(await Page(), "script");
        var row = Regex.Match(script, $@"^{kind}:\[(.*)\],?\r?$", RegexOptions.Multiline).Groups[1].Value;
        Assert.Equal(fields, Regex.Matches(row, @"\['(\w+)',").Select(m => m.Groups[1].Value));
    }

    [Fact]
    public async Task Edits_schedules_and_applies_behaviors_live()
    {
        var html = await Page();
        var script = Part(html, "script");
        Assert.Contains("schedule:['Schedule']", script);
        Assert.Contains("return{name:name.read(),days:[...picked].sort(),from:from.read(),to:to.read(),behavior:", script);
        Assert.Contains("read=()=>({kind,rules:", script);
        Assert.Contains("'devices/'+id+'/points/'+encodeURIComponent(key)+'/behavior',spec,'PUT'", script);
        Assert.Contains("call('out-of-service',{deviceId:id,pointName:key,outOfService:next})", script);
        Assert.Contains("<dialog id=\"behavior\" aria-labelledby=\"bname\">", html);
        Assert.Contains("id=\"bapply\">Apply Live</button>", html);
    }

    [Fact]
    public async Task Has_a_JSON_studio_for_templates()
    {
        var html = await Page();
        foreach (var label in new[] { "Templates &amp; JSON Studio", "Validate JSON", "Apply Live to Simulator", "Download JSON", "Upload .json", "Fault Lab", "Live Wire Feed", "Connect Guide" })
            Assert.Contains($">{label}</button>", html);
        var script = Part(html, "script");
        foreach (var preset in new[] { "lab-10-vendors", "office-3floor-50", "campus-250" }) Assert.Contains($"id:'{preset}'", script);
        Assert.Contains("request('templates/current'", script);
        Assert.Contains("call('templates/validate',json.value,", script);
        Assert.Contains("call('templates/load',body,", script);
        Assert.Contains("loadSite({presetId:p.id}", script);
        Assert.Contains("loadSite({templateJson:json.value}", script);
    }

    [Fact]
    public async Task Says_why_a_control_is_off_on_a_host_without_the_new_routes()
    {
        var script = Part(await Page(), "script");
        Assert.Contains("clock=c?.simTimeIso?c:null", script);
        Assert.Contains("template=t?.id?t:null", script);
        Assert.Contains("This simulator version runs in real time only.", script);
        Assert.Contains("This simulator version has no templates.", script);
        Assert.Contains("p.behaviorSummary!=null||p.outOfService!=null", script);
    }

    [Fact]
    public async Task Calls_itself_a_simulator()
    {
        var html = await Page();
        Assert.Contains("<h1>Eufelia BACnet Simulator</h1>", html);
        Assert.Contains("Simulated controllers", html);
        Assert.Contains("<title>Eufelia BACnet Simulator</title>", html);
    }

    [Fact]
    public async Task Works_without_internet_and_stays_small()
    {
        var html = await Page();
        Assert.DoesNotMatch(@"<link\b|<script\s|\bsrc=|@import|url\(|https?://", html);
        Assert.InRange(Encoding.UTF8.GetByteCount(html), 1, 128 * 1024);
    }

    [Fact]
    public async Task Inspector_floats_over_the_fleet_and_resizes()
    {
        var html = await Page();
        var style = Part(html, "style");
        // The fleet has no second column to give space to.
        Assert.DoesNotMatch(@"(?m)^main\{[^}]*grid-template-columns", style);
        Assert.Matches(@"(?m)^#inspector\{[^}]*position:absolute[^}]*width:clamp\(min\(420px,100%\),var\(--w\),min\(860px,100%\)\)", style);
        Assert.Contains("box-shadow:-12px 0 36px rgb(15 23 42/.14),0 0 0 1px #d5dde7", style);
        Assert.Matches("<div id=\"edge\" role=\"separator\" aria-orientation=\"vertical\"[^>]*aria-valuemin=\"420\" aria-valuemax=\"860\" tabindex=\"0\"", html);
        Assert.Contains("<button class=\"btn\" id=\"reopen\"", html);
        Assert.Contains("aria-label=\"Close inspector\"", html);
        Assert.Contains("const WIDTH=[420,860,560]", Part(html, "script"));
    }

    [Theory]
    [InlineData("width", "setWidth(Number(keep('fieldnode.inspector.width'))||", "keep('fieldnode.inspector.width',v)")]
    [InlineData("openDeviceId", "selected=Number(keep('fieldnode.inspector.openDeviceId'))||null", "keep('fieldnode.inspector.openDeviceId',id)")]
    [InlineData("open", "root.classList.toggle('open',keep('fieldnode.inspector.open')==='true')", "keep('fieldnode.inspector.open',open)")]
    public async Task Inspector_state_survives_a_reload(string key, string read, string write)
    {
        var script = Part(await Page(), "script");
        Assert.True(script.Contains(read), $"{key} is not read back");
        Assert.True(script.Contains(write), $"{key} is not saved");
        // These keys are stored as they are written here, without the prefix of the other settings.
        Assert.Contains("key.startsWith('fieldnode.')?key:", script);
    }

    [Fact]
    public async Task One_write_bar_serves_the_selected_point()
    {
        var html = await Page();
        Assert.Single(Regex.Matches(html, "id=\"newvalue\""));
        Assert.DoesNotContain("Write at priority 8</th>", html);
        var script = Part(html, "script");
        var rows = script[script.IndexOf("function buildInspector", StringComparison.Ordinal)..script.IndexOf("function setPoint", StringComparison.Ordinal)];
        Assert.DoesNotContain("make('input'", rows);
        Assert.DoesNotContain("'Write", rows);
        Assert.Contains(" is driven by simulation logic. Toggle Out of Service (OOS) above to inject a test value.", script);
        Assert.Contains(">Enable OOS to override</button>", html);
        Assert.Contains("'Active at Priority '+at+' — '+slotName(at)", script);
        // An input has no priority array, so a write to it names no priority.
        Assert.Contains("...(array&&{priority:at})", script);
    }

    [Fact]
    public async Task Every_priority_says_what_it_means()
    {
        var html = await Page();
        Assert.Contains(">BACnet Priority Array</h3>", html);
        Assert.Contains("ASHRAE 135 · 1 highest → 16 lowest", html);
        var quick = Regex.Match(html, "id=\"quick\".*?</div>", RegexOptions.Singleline).Value;
        Assert.Equal(["P1 · Life Safety", "P8 · Manual Operator", "P10 · Control", "P16 · Default"],
            Regex.Matches(quick, "<button value=\"\\d+\"[^>]*>([^<]+)</button>").Select(m => m.Groups[1].Value));
        Assert.Matches("value=\"8\" aria-pressed=\"true\"", quick);
        Assert.Contains("All 1–16", quick);
        // No button is a bare number, which people read as an hour.
        Assert.DoesNotMatch(@">\s*\d+\s*</button>", html);
        var script = Part(html, "script");
        Assert.Contains("const PRIORITY={1:'Manual Life Safety',2:'Auto Life Safety',5:'Critical Equip',6:'Min On/Off',8:'Manual Operator',10:'Control',16:'Lowest'}", script);
        Assert.Contains("b.append(make('b','','P'+n),make('span','',slotName(n)))", script);
        Assert.Contains("b.title='Priority '+n+': '+slotName(n)", script);
        Assert.Contains("'Write at P'+slot+' ('+(SLOT[slot]||slotName(slot))+')'", script);
        Assert.Contains(">Write at P8 (Operator)</button>", html);
    }

    [Fact]
    public async Task Controls_share_one_precise_style()
    {
        var style = Part(await Page(), "style");
        foreach (var rule in new[] { "--strong:#CBD5E1", "--track:#E4E8EE", "--face:linear-gradient(#FFF,#FAFBFC)", "--sheen:linear-gradient(#2F70D6,#1F5FC4)",
                     "0 0 0 3px rgba(31,95,196,.18)", "width:38px;height:22px", "*{outline:none;" }) Assert.Contains(rule, style);
    }

    [Fact]
    public async Task Connection_guide_covers_BACnet_and_HTTP_clients()
    {
        var html = await Page();
        Assert.DoesNotContain("YABE Explorer", html);
        Assert.Contains("<h3>YABE</h3>", html);
        Assert.Contains("<h3>BACnet/IP client</h3>", html);
        Assert.Contains("location.origin+'/api/devices'", html);
    }

    [Theory]
    [InlineData("--help", 0)]
    [InlineData("-h", 0)]
    [InlineData("--prot", 2)]
    public async Task Help_lists_every_option_and_an_error_points_to_it(string argument, int code)
    {
        using var process = Process.Start(new ProcessStartInfo("dotnet")
        {
            RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false,
            ArgumentList = { host.Binary, argument }
        })!;
        var output = process.StandardOutput.ReadToEndAsync();
        var error = process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(20));
        Assert.Equal(code, process.ExitCode);
        var help = await output;
        if (code != 0)
        {
            Assert.Empty(help);
            Assert.Contains("--help", await error);
            Assert.InRange((await error).Trim().Split('\n').Length, 1, 2);
            return;
        }
        Assert.Empty(await error);
        Assert.StartsWith("Eufelia BACnet Simulator", help);
        foreach (var option in new[] { "template", "profile", "device-id", "name", "bind", "port", "status-http", "bbmd", "allowed-host", "start", "speed", "small-apdu", "max-master", "fault", "storm", "storm-target" })
            Assert.Matches($@"(?m)^  --{option}\b", help);
        foreach (var part in new[] { "Usage: eufelia-fieldnode [options]", "campus-250", "schneider-mpv", "slow-controller", "Examples", "isolated training network" })
            Assert.Contains(part, help);
        Assert.All(help.Split('\n'), line => Assert.InRange(line.TrimEnd().Length, 0, 100));
    }

    [Fact]
    public async Task Has_a_system_monitor_with_a_card_for_each_part_of_the_host()
    {
        var html = await Page();
        Assert.Contains("aria-controls=\"monitor\" aria-selected=\"false\" tabindex=\"-1\">System monitor</button>", html);
        foreach (var card in new[] { "cpu", "memory", "network", "disk" }) Assert.Contains($"<article class=\"meter\" id=\"{card}card\">", html);
        Assert.Contains("GPU: None detected on this host", html);
        foreach (var part in new[] { "CPU", "RAM", "NET", "DISK", "GPU" }) Assert.Matches($"id=\"strip\".*<span[^>]*>{part} <b id=\"strip", html);
        Assert.Contains("<span id=\"stripgpu\" hidden>", html);
        var script = Part(html, "script");
        Assert.Contains("$('strip').onclick=()=>{show('monitor');", script);
        Assert.Contains("meter(box,list.length>1?'GPU '+g.index:'GPU'", script);
        Assert.Contains("new Float32Array(60)", script);
    }

    [Fact]
    public async Task Streams_telemetry_and_reads_it_when_there_is_no_stream()
    {
        var script = Part(await Page(), "script");
        Assert.Contains("new EventSource('/api/telemetry/stream')", script);
        Assert.Contains("addEventListener('telemetry',", script);
        Assert.Contains("await call('telemetry')", script);
        Assert.Contains("basic=e.status===404", script);
        // Every field of the contract the page reads.
        foreach (var field in new[] { "totalPct", "perCorePct", "load1m", "load5m", "tempC", "processCpuPct", "coreCount",
                     "totalBytes", "usedBytes", "availableBytes", "usedPct", "swapTotalBytes", "swapUsedBytes", "processRssBytes", "managedHeapBytes",
                     "utilPct", "vramUsedBytes", "vramTotalBytes", "powerW", "adapter", "rxBytesPerSec", "txBytesPerSec", "totalRxBytes", "totalTxBytes",
                     "bacnetRxPerSec", "bacnetTxPerSec", "mount", "freeBytes", "readBytesPerSec", "writeBytesPerSec",
                     "cpuPct", "memPct", "netRxKbps", "netTxKbps", "diskReadKbps", "diskWriteKbps", "gpuPct" })
            Assert.Matches($@"\.{field}\b", script);
        // A page in the background holds no stream and draws nothing.
        Assert.Contains("if(paused||document.hidden)return;", script);
        Assert.Contains("tab==='monitor'&&!document.hidden)frame=requestAnimationFrame(drawMonitor)", script);
    }

    [Fact]
    public async Task Falls_back_to_the_health_and_controllers_routes()
    {
        var script = Part(await Page(), "script");
        Assert.Matches(@"call\('snapshot'\)\}catch\(e\)\{if\(e\.status!==404\)throw e; legacy=true\}", script);
        Assert.Contains("call('health'),call('controllers')", script);
        foreach (var route in new[] { "fault", "write", "broadcast-iam" }) Assert.Contains($"call('{route}',", script);
    }

    [Fact]
    public async Task Fault_lab_aims_at_one_controller_or_all()
    {
        var page = await Page();
        Assert.Contains("<span id=\"targetname\">All controllers</span>", page);
        Assert.Contains("popovertarget=\"targets\"", page);
        Assert.Contains("{fault:name,deviceId:id}", page);
        Assert.Contains("r.deviceFaults[c.id]", page);
        Assert.Contains("devices.map(c=>({key:c.id,id:c.id,name:c.title,fault:c.fault", page);
        Assert.Contains("target=r.id", page);
        var devices = (await host.Get("/api/devices")).GetProperty("controllers");
        Assert.Contains(devices.EnumerateArray(), d => d.GetProperty("id").GetInt32() == 5101);
        Assert.DoesNotContain("5001", page);
    }

    [Fact]
    public async Task Knows_every_fault_and_three_points_of_every_controller()
    {
        var script = Part(await Page(), "script");
        var all = (IEnumerable)Assembly.LoadFrom(host.Binary).GetType("Eufelia.FieldNode.FaultScenarios", throwOnError: true)!
            .GetField("All", BindingFlags.Public | BindingFlags.Static)!.GetValue(null)!;
        foreach (var scenario in all)
            Assert.Contains($"['{scenario.GetType().GetProperty("Key")!.GetValue(scenario)}',", script);
        var readings = script[script.IndexOf("const READINGS", StringComparison.Ordinal)..script.IndexOf("const FAULTS", StringComparison.Ordinal)];
        foreach (var controller in (await host.Get("/api/controllers")).GetProperty("controllers").EnumerateArray())
        {
            var key = controller.GetProperty("model").GetString() == "DAC-606" ? "'DAC-606'" : controller.GetProperty("vendor").ToString();
            var row = Regex.Match(readings, $@"(?<![\d]){key}:(\[\[.*?\]\]|vav\(.*?\))").Value;
            Assert.Equal(3, controller.GetProperty("points").EnumerateObject().Count(p => row.Contains($"'{p.Name}'")));
        }
    }
}
