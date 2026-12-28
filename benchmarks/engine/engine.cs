using System.Diagnostics;
using Eufelia.FieldNode;
using Eufelia.FieldNode.Simulation;
using Eufelia.FieldNode.Templates;

if (args is not [Presets.Lab or Presets.Campus]) return 2;
var options = Options.Parse(["--template", args[0]]);
var template = Presets.Get(options.Template, options);
var site = new CompiledSite(template, options, false);
var clock = new SimClock();
clock.Apply(new(JumpToIso: new DateTime(2026, 7, 15, 14, 0, 0)));
site.Scan(clock, 0);
Console.WriteLine($"ready {template.PointCount}");
while (Console.ReadLine() == "scan")
{
    var start = Stopwatch.GetTimestamp();
    clock.Advance();
    site.Scan(clock, 1);
    Console.WriteLine(Stopwatch.GetElapsedTime(start).Ticks * 100);
}
return 0;
