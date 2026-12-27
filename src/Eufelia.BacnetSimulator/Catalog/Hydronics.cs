using Eufelia.Core.Device;
using Eufelia.Core.Protocol;
using static Eufelia.Core.Protocol.Units;
using static Eufelia.FieldNode.Physics;

namespace Eufelia.FieldNode;

internal static partial class VendorCatalog
{
    private static Action<string> Plant(Controller c)
    {
        var supply = c.Input("CHWS-Temp", 10);
        var ret = c.Input("CHWR-Temp", 15);
        var target = c.Setpoint("CHWS-SP", 7);
        var pump = c.Output("CHWP-Speed");
        var bypass = c.Output("Bypass-Valve");
        var chiller = c.Output("Chiller-Capacity");
        var louver = c.Output("Tower-Damper");
        var position = c.Input("Tower-Damper-Pos", 40, Percent);
        c.Device.Add(new DeltaRecord(ObjectType.Loop, "CHWS-Loop", BacnetValue.Text("PI")));
        c.Device.Add(new DeltaRecord(ObjectType.Program, "Plant-Sequence", BacnetValue.Unsigned(0)));
        var loop = new PidLoop(6, .25, initial: 55);
        double water = 10, speed = 55, bypassPos = 0, compressor = 55;
        return Scan(c, supply, pump, fault =>
        {
            var demand = loop.Step(supply.PresentValue, target.PresentValue, hold: chiller.OperatorCommand != null);
            c.Drive(pump, 40 + demand * .45);
            c.Drive(bypass, Math.Max(0, 35 - demand));
            c.Drive(chiller, demand);
            c.Drive(louver, chiller.PresentValue);
            Damper(position, louver, fault);
            speed = Stroke(speed, pump.PresentValue, VfdSeconds);
            bypassPos = Stroke(bypassPos, bypass.PresentValue, ValveSeconds);
            compressor = Stroke(compressor, chiller.PresentValue, ValveSeconds);
            ret.Update(Lag(ret.PresentValue, 15 + (c.Outside - 30) / 4 - speed * .03, 20));
            var capacity = compressor * (.05 + .001 * position.PresentValue) * (1 - bypassPos / 100);
            water = Lag(water, ret.PresentValue - capacity, 15);
            supply.Update(water + c.Bias);
        }, coils: false);
    }

    private sealed class DeltaRecord(ObjectType type, string name, BacnetValue value) : RecordObject(type, 1, name)
    {
        protected override IReadOnlyList<PropertyId> OwnProperties => [(PropertyId)1042];
        protected override List<BacnetValue> ReadOwn(PropertyId property) => [value];
    }

    private static Action<string> EnergyValve(Controller c)
    {
        var supply = c.Input("SupplyTemp", 7);
        var ret = c.Input("ReturnTemp", 13);
        var position = c.Input("RelPos", 55, Percent);
        var flow = c.Input("AbsFlow", 6.6, LitersPerSecond);
        var delta = c.Input("DeltaT", 6, (Units)121); // delta kelvin
        var power = c.Input("PowerKw", 0, Kilowatts);
        var energy = c.Input("TotalEnergyKwh", 0, KilowattHours);
        var glycol = c.Setpoint("GlycolPct", 20, Percent);
        var target = c.Setpoint("DeltaTManagerSp", 6, (Units)121);
        var command = c.Output("ValveCmd");
        // Throttle when Delta T falls below target, maintaining minimum circulation.
        var manager = new PidLoop(4, .12, minimum: 20, initial: 55);
        double total = 0;
        return Scan(c, delta, command, fault =>
        {
            var fouled = fault == "low-delta-t";
            c.Drive(command, manager.Step(delta.PresentValue, target.PresentValue, hold: command.OperatorCommand != null));
            position.Update(Stroke(position.PresentValue, command.PresentValue, ValveSeconds));
            flow.Update(Lag(flow.PresentValue, .12 * position.PresentValue, 4));
            // Effectiveness of a coil with a large air-side heat reservoir.
            // Flow [L/s] times volumetric heat capacity [kJ/(L K)] gives kW/K.
            var capacity = flow.PresentValue * (4.18 - .011 * glycol.PresentValue);
            var ua = fouled ? .65 : 14;
            var rise = (22 - supply.PresentValue) * (1 - Math.Exp(-ua / Math.Max(.01, capacity)));
            ret.Update(Lag(ret.PresentValue, supply.PresentValue + rise, 15));
            delta.Update(ret.PresentValue - supply.PresentValue + c.Bias);
            delta.SetStatus(fouled || fault is "sensor-drift" or "out-of-service-frozen", fault == "sensor-drift");
            power.Update(Math.Max(0, capacity * delta.PresentValue));
            total += power.PresentValue / 3600;
            energy.Update(total);
        }, energyValve: true, coils: false);
    }
}
