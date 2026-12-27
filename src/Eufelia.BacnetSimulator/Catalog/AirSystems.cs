using Eufelia.Core.Device;
using Eufelia.Core.Protocol;
using static Eufelia.Core.Protocol.Units;
using static Eufelia.FieldNode.Physics;

namespace Eufelia.FieldNode;

internal static partial class VendorCatalog
{
    private const Units PartsPerMillion = (Units)96, CubicFeetPerMinute = (Units)84;

    private static Action<string> AirHandler(Controller c)
    {
        var supply = c.Input("AHU01.SUP.TMP", 18);
        var ret = c.Input("AHU01.RET.TMP", 24);
        var mixed = c.Input("AHU01.MIX.TMP", 26);
        var pressure = c.Input("AHU01.DUCT.SP", 180, Pascals);
        var intakePos = c.Input("AHU01.OA.POS", 30, Percent);
        var cooling = c.Output("AHU01.CLG.VLV");
        var heating = c.Output("AHU01.HTG.VLV");
        var intake = c.Output("AHU01.OA.DMP");
        var fan = c.Output("AHU01.SF.SPD");
        var running = c.Binary("AHU01.SF.STS");
        var target = c.Setpoint("AHU01.SUP.SP", 15);
        var occupied = c.Binary("AHU01.OCC", true);
        var cold = c.Input("AHU01.CLG.POS", 40, Percent);
        var hot = c.Input("AHU01.HTG.POS", 0, Percent);
        var speed = c.Input("AHU01.SF.FBK", 60, Percent);
        var temperatureLoop = new PidLoop(6, .45, 4, minimum: -100, initial: 40);
        var pressureLoop = new PidLoop(.06, .02, deadband: 1, reverse: true, initial: 60);
        double zone = 24, discharge = 18;
        return Scan(c, supply, cooling, fault =>
        {
            var busy = occupied.PresentValue > 0;
            c.Drive(fan, pressureLoop.Step(pressure.PresentValue, busy ? 250 : 80, hold: fan.OperatorCommand != null));
            speed.Update(Stroke(speed.PresentValue, fan.PresentValue, VfdSeconds));
            running.Update(speed.PresentValue > 5 ? 1 : 0);
            pressure.Update(Lag(pressure.PresentValue, 500 * Math.Pow(speed.PresentValue / 100, 2), 4));
            c.Drive(intake, busy ? 35 : 15);
            Damper(intakePos, intake, fault);
            zone = Zone(zone, c.Outside, discharge, speed.PresentValue * 30, busy ? 10 : 4, 1800, .7);
            ret.Update(zone);
            mixed.Update(Lag(mixed.PresentValue, zone + (c.Outside - zone) * intakePos.PresentValue / 100, 5));
            var demand = temperatureLoop.Step(supply.PresentValue, target.PresentValue,
                hold: cooling.OperatorCommand != null || heating.OperatorCommand != null || fault == "fighting-coils");
            Coils(c, cooling, heating, demand, fault);
            cold.Update(Stroke(cold.PresentValue, cooling.PresentValue, ValveSeconds));
            hot.Update(Stroke(hot.PresentValue, heating.PresentValue, ValveSeconds));
            discharge = Lag(discharge, mixed.PresentValue + .18 * hot.PresentValue - .2 * cold.PresentValue, 10);
            supply.Update(discharge + c.Bias);
        }, occupied);
    }

    private sealed record VavNames(string Sensor, string Target, string Heat, string Humidity, string Position,
        string Damper, string Valve, string Supply, string Occupied, string Load, string Flow, string FlowTarget);

    private static Action<string> Vav(Controller c)
    {
        VavNames n = c.Profile.Vendor switch
        {
            5 => new("ZN-T", "ZN-SP", "HTG-SP", "ZN-HUM", "DPR-POS", "DPR-O", "HTG-VLV", "SA-T",
                "OCC-CMD", "CLG-PCT", "SA-F", "SA-F-SP"),
            24 => new("zone_temp", "cool_stpt", "heat_stpt", "zone_rh", "damper_pos", "damper_cmd",
                "reheat_out", "sa_temp", "occ_status", "cool_pct", "airflow", "airflow_stpt"),
            17 => new("SpaceTemp", "SpaceTempSP", "HeatSP", "SpaceRH", "DamperPos", "DamperCmd",
                "ReheatCmd", "DischAirTemp", "OccMode", "CoolPct", "FlowCFM", "FlowSpLps"),
            10 => new("RoomTemp", "EffTempSp", "HeatSp", "RoomRH", "DamperPos", "DamperCmd",
                "ReheatVlv", "DischAirTemp", "OccCmd", "CoolPct", "AirFlow", "AirFlowSp"),
            8 => new("ZoneTemp", "CoolingSP", "HeatingSP", "ZoneRH", "DamperPos", "DamperCmd", "ReheatCmd",
                "SupplyTemp", "Occupied", "CoolingLoad", "AirFlow", "AirFlowSP"),
            _ => throw new ArgumentException("Unknown VAV controller.")
        };
        var aspect = c.Profile.Id switch { 5101 => 0, 2401 => 1, 1701 => 2, 1001 => 3, 8002 => 4, _ => 5 };
        var sensor = c.Input(n.Sensor, 25 + .12 * aspect);
        var target = c.Setpoint(n.Target, 23 + .15 * (aspect - 1));
        var heat = c.Setpoint(n.Heat, 20 + .1 * aspect);
        var humidity = c.Input(n.Humidity, 53, PercentRelativeHumidity);
        var position = c.Input(n.Position, 40, Percent);
        var damper = c.Output(n.Damper);
        var valve = c.Output(n.Valve);
        var supply = c.Input(n.Supply, 13);
        var occupied = c.Binary(n.Occupied, true);
        var load = c.Input(n.Load, 50, Percent);
        var cfm = c.Profile.Vendor == 17;
        var flow = c.Input(n.Flow, 140, cfm ? CubicFeetPerMinute : LitersPerSecond);
        var flowTarget = c.Setpoint(n.FlowTarget, 140, LitersPerSecond);
        var co2 = c.Profile.Vendor == 10 ? c.Input("CO2Conc", 800, PartsPerMillion) : null;
        var coolingLoop = new PidLoop(24, .075, initial: 25);
        var heatingLoop = new PidLoop(30, .1, reverse: true);
        var flowLoop = new PidLoop(.14, .04, deadband: .5, reverse: true, initial: 40);
        double room = sensor.PresentValue, airflow = 140, reheat = 0;
        return Scan(c, sensor, damper, fault =>
        {
            var busy = occupied.PresentValue > 0;
            var fighting = fault == "fighting-coils";
            var held = damper.OperatorCommand != null || flowTarget.OperatorCommand != null || fault == "stuck-damper";
            var demand = coolingLoop.Step(sensor.PresentValue, target.PresentValue, hold: held || fighting);
            load.Update(fighting ? 85 : demand);
            c.Drive(flowTarget, (busy ? 60 : 35) + 2.8 * load.PresentValue);
            c.Drive(damper, flowLoop.Step(airflow, flowTarget.PresentValue,
                hold: damper.OperatorCommand != null || fault == "stuck-damper"));
            Damper(position, damper, fault);
            airflow = Lag(airflow, 3.5 * position.PresentValue, 3);
            flow.Update(airflow * (cfm ? 2.11888 : 1));
            var heating = heatingLoop.Step(sensor.PresentValue, Math.Min(heat.PresentValue, target.PresentValue - .5),
                hold: valve.OperatorCommand != null || fighting);
            c.Drive(valve, fighting ? 75 : heating);
            load.SetStatus(fighting);
            valve.SetStatus(fighting);
            reheat = Stroke(reheat, valve.PresentValue, ValveSeconds);
            supply.Update(Lag(supply.PresentValue, 13 + reheat * .22, 7));
            var sun = Math.Max(0, Math.Cos((c.Now.TimeOfDay.TotalHours - 9 - aspect * 1.5) * Math.PI / 12));
            var people = busy ? .45 + .04 * aspect + .06 * Math.Sin(c.Now.TimeOfDay.TotalHours * 1.6 + aspect) : 0;
            room = Zone(room, c.Outside, supply.PresentValue, airflow, .35 + people + .12 * sun);
            sensor.Update(room + c.Bias);
            humidity.Update(Lag(humidity.PresentValue, 60 - airflow / 15, 50));
            co2?.Update(Lag(co2.PresentValue, 420 + (busy ? 60000 : 5000) / Math.Max(40, airflow), 120));
        }, c.Profile.Vendor == 5 ? occupied : null);
    }

    private static Action<string> FanCoil(Controller c)
    {
        var sensor = c.Input("SpaceTemp", 25);
        var cool = c.Setpoint("EffCoolSp", 23);
        var heat = c.Setpoint("EffHeatSp", 20);
        var supply = c.Input("SupplyAirTemp", 17);
        var chilled = c.Output("ChwValveCmd");
        var hot = c.Output("HwValveCmd");
        var fan = c.Output("FanSpeedCmd");
        var co2 = c.Input("Co2Level", 850, PartsPerMillion);
        var alarm = c.Binary("FilterAlarm");
        var intake = c.Output("OutdoorAirCmd");
        var position = c.Input("OutdoorAirPos", 30, Percent);
        var occupied = c.Binary("SpaceOccupied", true);
        var coolingLoop = new PidLoop(20, .05, initial: 40);
        var heatingLoop = new PidLoop(20, .05, reverse: true);
        double room = 25, coldPos = 40, hotPos = 0, rpm = 45;
        return Scan(c, sensor, chilled, fault =>
        {
            var held = fault == "fighting-coils" || chilled.OperatorCommand != null || hot.OperatorCommand != null;
            var demand = coolingLoop.Step(sensor.PresentValue, cool.PresentValue, hold: held)
                - heatingLoop.Step(sensor.PresentValue, heat.PresentValue, hold: held);
            Coils(c, chilled, hot, demand, fault);
            coldPos = Stroke(coldPos, chilled.PresentValue, ValveSeconds);
            hotPos = Stroke(hotPos, hot.PresentValue, ValveSeconds);
            c.Drive(fan, 30 + Math.Abs(demand) * .7);
            rpm = Stroke(rpm, fan.PresentValue, VfdSeconds);
            c.Drive(intake, Math.Clamp(15 + (co2.PresentValue - 600) / 6, 15, 100));
            Damper(position, intake, fault);
            var air = rpm * position.PresentValue / 10000;
            var busy = occupied.PresentValue > 0;
            co2.Update(Lag(co2.PresentValue, busy ? 1400 - 950 * air : 450, 60));
            alarm.Update(rpm > 90 && air < .1 ? 1 : 0);
            supply.Update(Lag(supply.PresentValue, room + (c.Outside - room) * position.PresentValue / 100
                + .16 * hotPos - .18 * coldPos, 6));
            room = Zone(room, c.Outside, supply.PresentValue, rpm * 6, busy ? .7 : .45);
            sensor.Update(room + c.Bias);
        });
    }
}
