namespace Eufelia.Core.Protocol;

/// <summary>Formats engineering units for display.</summary>
public static class UnitText
{
    /// <summary>Short text for the unit numbers Eufelia knows. Others are shown by number.</summary>
    public static string Of(Units unit) => unit switch
    {
        Units.DegreesCelsius => "°C", Units.Percent => "%", Units.PercentRelativeHumidity => "%RH", Units.Kilowatts => "kW",
        Units.KilowattHours => "kWh", Units.LitersPerSecond => "L/s", Units.Pascals => "Pa", Units.CubicMeters => "m³",
        Units.CubicMetersPerHour => "m³/h", Units.WattsPerSquareMeter => "W/m²", Units.Hertz => "Hz", Units.NoUnits => "",
        _ => (uint)unit switch
        {
            64 => "°F", 63 => "K", 3 => "A", 5 => "V", 47 => "W", 54 => "kPa", 58 => "inH₂O", 84 => "cfm", 85 => "m³/s",
            71 => "h", 72 => "min", 73 => "s", 96 => "ppm", 104 => "rpm", 56 => "psi", 89 => "gpm", 18 => "Wh", 20 => "BTU",
            var n => $"unit {n}",
        },
    };
}
