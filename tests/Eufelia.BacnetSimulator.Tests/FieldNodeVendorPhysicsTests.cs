using System.Diagnostics;
using System.Net;
using System.Reflection;
using Eufelia.Core.Device;
using Eufelia.Core.Protocol;

namespace Eufelia.Tests;

public sealed class FieldNodeVendorPhysicsTests
{
    // FieldNode is a standalone executable without a test project reference.
    // Bind its entry points once, then advance real one-second scans without sleeping.
    private static readonly Assembly Node = Assembly.LoadFrom(Path.GetFullPath(Path.Combine(
        AppContext.BaseDirectory, "../../../../../src/Eufelia.BacnetSimulator/bin",
        new DirectoryInfo(AppContext.BaseDirectory).Parent!.Name, "net10.0", "eufelia-fieldnode.dll")));

    private static Type Component(string name) => Node.GetType("Eufelia.FieldNode." + name, true)!;

    private sealed class Station(object controller)
    {
        private readonly Action<string> _tick = controller.GetType().GetMethod("Tick")!.CreateDelegate<Action<string>>(controller);
        private readonly Action<WritePropertyRequest> _write = controller.GetType().GetMethod("Write")!
            .CreateDelegate<Action<WritePropertyRequest>>(controller);
        private readonly Func<ObjectId, PropertyId, uint?, List<BacnetValue>> _read = controller.GetType().GetMethod("Read")!
            .CreateDelegate<Func<ObjectId, PropertyId, uint?, List<BacnetValue>>>(controller);

        public BacnetDevice Device { get; } = (BacnetDevice)controller.GetType().GetProperty("Device")!.GetValue(controller)!;
        public ushort? Network => (ushort?)controller.GetType().GetProperty("Network")!.GetValue(controller);
        public byte Mac => (byte)controller.GetType().GetProperty("Mac")!.GetValue(controller)!;
        public BacnetObject this[string name] => Assert.IsType<BacnetObject>(Device.FindByName(name));
        public double Value(string name) => this[name].PresentValue;
        public object Read(PropertyId property, ObjectId? id = null) => Assert.Single(_read(id ?? Device.Id, property, null)).Value!;
        public void Command(string name, double? value, byte priority = 8) =>
            _write(new(this[name].Id, PropertyId.PresentValue, [value == null ? BacnetValue.Null : BacnetValue.Real(value.Value)], priority));

        public void Advance(int seconds, string fault = "none")
        {
            for (var i = 0; i < seconds; i++) _tick(fault);
        }

        public void CheckFlags(string name, bool alarm = false, bool fault = false, bool overridden = false, bool frozen = false) =>
            Assert.Equal(new[] { alarm, fault, overridden, frozen }, (bool[])Read(PropertyId.StatusFlags, this[name].Id));
    }

    private static Dictionary<uint, Station> Create()
    {
        string[] args = ["--bind", "127.0.0.1", "--max-master", "64"];
        var options = Component("Options").GetMethod("Parse")!.Invoke(null, [args]);
        var create = Component("VendorCatalog").GetMethod("Create", BindingFlags.NonPublic | BindingFlags.Static)!;
        var controllers = (object[])create.Invoke(null, [options])!;
        return controllers.Select(c => new Station(c)).ToDictionary(c => c.Device.Instance);
    }

    [Fact]
    public void Eight_profiles_and_two_stations_have_distinct_addresses_and_registered_identifiers()
    {
        var nodes = Create();
        Assert.Equal(10, nodes.Count);
        Assert.Equal(10, nodes.Values.Select(n => (n.Network, n.Mac)).Distinct().Count());
        (uint Id, uint Vendor, string Model, string Points)[] profiles =
        [
            (7001, 7, "PXC36.1-E.D", "AHU01.SUP.TMP AHU01.RET.TMP AHU01.MIX.TMP AHU01.CLG.VLV AHU01.HTG.VLV AHU01.OA.DMP AHU01.SF.SPD AHU01.SF.STS AHU01.DUCT.SP"),
            (5101, 5, "Metasys FEC2611", "ZN-T ZN-SP ZN-HUM DPR-O DPR-POS HTG-VLV SA-T OCC-CMD CLG-PCT"),
            (2401, 24, "ZN551", "zone_temp cool_stpt heat_stpt airflow airflow_stpt damper_pos reheat_out occ_status"),
            (3641, 364, "ECLYPSE ECY-303", "SpaceTemp EffCoolSp EffHeatSp SupplyAirTemp ChwValveCmd FanSpeedCmd Co2Level FilterAlarm"),
            (8001, 8, "enteliBUS eBMGR", "CHWS-Temp CHWR-Temp CHWS-SP"),
            (1701, 17, "Spyder PUB6438S", "SpaceTemp SpaceTempSP DamperCmd ReheatCmd DischAirTemp FlowCFM OccMode"),
            (4231, 423, "Energy Valve EV100", "RelPos AbsFlow DeltaT SupplyTemp ReturnTemp PowerKw TotalEnergyKwh GlycolPct DeltaTManagerSp"),
            (1001, 10, "SpaceLogic MP-V-7A", "RoomTemp EffTempSp AirFlow DamperPos ReheatVlv OccCmd CO2Conc")
        ];
        foreach (var (id, vendor, model, points) in profiles)
        {
            var node = nodes[id];
            Assert.Equal(vendor, node.Read(PropertyId.VendorIdentifier));
            Assert.Equal(model, node.Device.Model);
            Assert.Contains("Simulated", node.Device.Description);
            foreach (var name in points.Split(' ')) Assert.True(double.IsFinite(node.Value(name)));
        }
        Assert.StartsWith("SIM-PXC-", (string)nodes[7001].Read((PropertyId)5100));
        Assert.Equal("ZN-T", nodes[5101].Read((PropertyId)2390, nodes[5101]["ZN-T"].Id));
        Assert.Null(nodes[8001].Network);
        foreach (var id in new uint[] { 8002, 8003 })
        {
            Assert.Equal((ushort)3001, nodes[id].Network);
            Assert.Equal((byte)(id - 7991), nodes[id].Mac);
            Assert.Equal(64u, nodes[id].Read(PropertyId.MaxMaster));
        }
    }

    [Theory]
    [InlineData(7001, "AHU01.SUP.SP", "AHU01.SUP.TMP", 12)]
    [InlineData(5101, "ZN-SP", "ZN-T", 21)]
    [InlineData(2401, "cool_stpt", "zone_temp", 21)]
    [InlineData(3641, "EffCoolSp", "SpaceTemp", 21)]
    [InlineData(8001, "CHWS-SP", "CHWS-Temp", 9)]
    [InlineData(1701, "SpaceTempSP", "SpaceTemp", 21)]
    [InlineData(4231, "DeltaTManagerSp", "DeltaT", 8)]
    [InlineData(1001, "EffTempSp", "RoomTemp", 21)]
    public void Priority_eight_step_converges_and_null_restores_automatic_control(int id, string target, string sensor, double step)
    {
        var node = Create()[(uint)id];
        if (id == 5101) node["OCC-CMD"].Command(1, 8);
        node.Advance(1200);
        var original = node.Value(target);
        var before = node.Value(sensor);
        Assert.InRange(before, original - .6, original + .6);
        node.Command(target, step);
        node.CheckFlags(target, overridden: true);
        Assert.Equal(step, node[target].PrioritySnapshot()[7]);
        node.Advance(1);
        Assert.InRange(Math.Abs(node.Value(sensor) - before), 0, .5);
        node.Advance(1200);
        Assert.InRange(node.Value(sensor), step - .6, step + .6);
        node.Command(target, null);
        Assert.Null(node[target].PrioritySnapshot()[7]);
        Assert.Equal(original, node.Value(target));
        node.CheckFlags(target);
        node.Advance(1200);
        Assert.InRange(node.Value(sensor), original - .6, original + .6);
    }

    [Theory]
    [InlineData("AHU01.OA.DMP", "AHU01.OA.POS", 90)]
    [InlineData("AHU01.CLG.VLV", "AHU01.CLG.POS", 60)]
    [InlineData("AHU01.SF.SPD", "AHU01.SF.FBK", 30)]
    public void Full_stroke_limits_apply_in_both_directions(string command, string feedback, int seconds)
    {
        var node = Create()[7001];
        node.Command(command, 0);
        node.Advance(seconds);
        Assert.Equal(0, node.Value(feedback));
        node.Command(command, 100);
        node.Advance(seconds / 2);
        Assert.Equal(50, node.Value(feedback), 6);
        node.Advance(seconds / 2);
        Assert.Equal(100, node.Value(feedback), 6);
        node.Command(command, 0);
        node.Advance(seconds / 2);
        Assert.Equal(50, node.Value(feedback), 6);
    }

    [Theory]
    [InlineData(7001, "AHU01.OCC")]
    [InlineData(5101, "OCC-CMD")]
    public void Weekdays_drive_occupancy_and_half_hour_trend_rolls_over(int id, string occupied)
    {
        var node = Create()[(uint)id];
        var schedule = Assert.Single(node.Device.Records.OfType<ScheduleObject>());
        Assert.Equal(node[occupied].Id, Assert.Single(schedule.Targets).Object);
        var monday = new DateTime(2026, 12, 21, 7, 0, 0);
        Assert.Equal(1, schedule.ValueAt(monday).AsDouble());
        Assert.Equal(0, schedule.ValueAt(monday.AddHours(11)).AsDouble());
        Assert.Equal(0, schedule.ValueAt(monday.AddDays(5)).AsDouble());
        node.Advance(2000);
        var log = Assert.Single(node.Device.Records.OfType<TrendLogObject>());
        var records = log.ReadRange(new(log.Id, PropertyId.LogBuffer, 1, 1000), 30000).Records;
        Assert.Equal(360, records.Count);
        Assert.Equal(TimeSpan.FromSeconds(1795), records[^1].Time - records[0].Time);
        Assert.True(records.Select(r => r.Value).Distinct().Count() > 1);
    }

    [Fact]
    public void Jam_limits_flow_then_releases_to_the_commanded_position()
    {
        var node = Create()[5101];
        node.Command("DPR-O", 95);
        node.Advance(60, "stuck-damper");
        node.CheckFlags("DPR-POS", true, true);
        Assert.Equal(8, node.Value("DPR-POS"));
        Assert.InRange(node.Value("SA-F"), 27, 29);
        node.Advance(110);
        node.CheckFlags("DPR-POS");
        Assert.Equal(95, node.Value("DPR-POS"));
        Assert.True(node.Value("SA-F") > 330);
    }

    [Fact]
    public void Drift_bias_and_frozen_input_clear_when_service_resumes()
    {
        var node = Create()[5101];
        node.Advance(200, "sensor-drift");
        node.CheckFlags("ZN-T", true, true);
        var biased = node.Value("ZN-T");
        node.Advance(1);
        node.CheckFlags("ZN-T");
        Assert.InRange(biased - node.Value("ZN-T"), 5.9, 6.1);
        var reading = node.Value("ZN-T");
        node.Command("DPR-O", 0);
        node.Advance(200, "out-of-service-frozen");
        node.CheckFlags("ZN-T", alarm: true, frozen: true);
        Assert.Equal(reading, node.Value("ZN-T"));
        node.Advance(1);
        node.CheckFlags("ZN-T");
        Assert.True(node.Value("ZN-T") > reading + .5);
    }

    [Fact]
    public void Simultaneous_coils_change_discharge_temperature_and_release()
    {
        var node = Create()[7001];
        node.Advance(300);
        var before = node.Value("AHU01.SUP.TMP");
        node.Advance(120, "fighting-coils");
        node.CheckFlags("AHU01.HTG.VLV", alarm: true);
        Assert.Equal(85, node.Value("AHU01.CLG.POS"));
        Assert.Equal(65, node.Value("AHU01.HTG.POS"));
        Assert.True(node.Value("AHU01.SUP.TMP") > before + 1);
        node.Advance(300);
        node.CheckFlags("AHU01.HTG.VLV");
        Assert.Equal(0, node.Value("AHU01.HTG.POS"));
        Assert.InRange(node.Value("AHU01.SUP.TMP"), 14.7, 15.3);
    }

    [Fact]
    public void Rogue_priority_eight_reasserts_then_restores_previous_command()
    {
        var node = Create()[5101];
        node.Command("DPR-O", 20);
        node.Advance(100, "override-locked");
        node.CheckFlags("DPR-O", alarm: true, overridden: true);
        Assert.Equal(85, node.Value("DPR-POS"));
        node.Command("DPR-O", null);
        node.Advance(1, "override-locked");
        Assert.Equal(85, node["DPR-O"].PrioritySnapshot()[7]);
        node.Advance(100);
        Assert.Equal(20, node.Value("DPR-POS"));
        node.Command("DPR-O", null);
        node.CheckFlags("DPR-O");
    }

    [Fact]
    public void Fouling_collapses_delta_t_and_energy_delivery_then_recovers()
    {
        var node = Create()[4231];
        node.Advance(500);
        var kw = node.Value("PowerKw");
        var kwh = node.Value("TotalEnergyKwh");
        node.Advance(200, "low-delta-t");
        node.CheckFlags("DeltaT", alarm: true);
        Assert.True(node.Value("DeltaT") < 1.2);
        Assert.True(node.Value("PowerKw") < kw * .15);
        Assert.True(node.Value("TotalEnergyKwh") > kwh);
        node.Advance(600);
        node.CheckFlags("DeltaT");
        Assert.InRange(node.Value("DeltaT"), 5.8, 6.2);
        Assert.InRange(node.Value("PowerKw"), .95 * kw, 1.05 * kw);
    }

    [Theory]
    [InlineData("malformed-reply")]
    [InlineData("slow-controller")]
    public async Task Response_faults_change_local_replies_then_clear(string fault)
    {
        var node = Create()[8002];
        var prepare = Component("FaultScenarios").GetMethod("PrepareReplyAsync")!
            .CreateDelegate<Func<string, IPAddress, byte[], CancellationToken, ValueTask<byte[]>>>();
        var original = new Bvlc(BvlcFunction.OriginalUnicastNpdu, new Npdu
        {
            Payload = new Apdu { Type = PduType.SimpleAck, Service = (byte)ConfirmedService.WriteProperty }.Encode()
        }.Encode()).Encode();
        node.Advance(1, fault);
        node.CheckFlags("Fault." + fault, true, true);
        var clock = Stopwatch.StartNew();
        var packet = await prepare(fault, IPAddress.Loopback, original, CancellationToken.None);
        if (fault == "malformed-reply")
        {
            Assert.Throws<BacnetDecodeException>(() => Bvlc.Decode(packet));
            Assert.Same(original, await prepare(fault, IPAddress.Parse("192.0.2.1"), original, CancellationToken.None));
            var broadcast = new Bvlc(BvlcFunction.OriginalBroadcastNpdu, [1, 0]).Encode();
            Assert.Same(broadcast, await prepare(fault, IPAddress.Loopback, broadcast, CancellationToken.None));
        }
        else
        {
            Assert.True(clock.ElapsedMilliseconds >= 780);
            Assert.Same(original, packet);
        }
        node.Advance(1);
        node.CheckFlags("Fault." + fault);
        var recovered = prepare("none", IPAddress.Loopback, original, CancellationToken.None);
        Assert.True(recovered.IsCompletedSuccessfully);
        Assert.Equal(BvlcFunction.OriginalUnicastNpdu, Bvlc.Decode(await recovered).Function);
    }
}
