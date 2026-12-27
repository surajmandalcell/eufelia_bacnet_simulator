namespace Eufelia.FieldNode;

// Direct action increases output as the measurement rises (cooling).
// Reverse action increases output as the measurement falls (heating).
internal sealed class PidLoop(double kp, double ki, double kd = 0, double deadband = .05,
    bool reverse = false, double minimum = 0, double maximum = 100, double initial = 0)
{
    private double _integral = Math.Clamp(initial, minimum, maximum);
    private double? _previous;
    private double _rate;

    public double Step(double measured, double setpoint, double seconds = 1, bool hold = false)
    {
        if (!double.IsFinite(seconds) || seconds <= 0) throw new ArgumentOutOfRangeException(nameof(seconds));
        var sign = reverse ? -1 : 1;
        var error = sign * (measured - setpoint);
        if (Math.Abs(error) <= deadband) error = 0;

        // Differentiate the measurement to avoid a kick on a setpoint step.
        var slope = (measured - (_previous ?? measured)) / seconds;
        _previous = measured;
        _rate = Physics.Lag(_rate, slope, 2, seconds);
        var pd = kp * error + sign * kd * _rate;
        var change = ki * error * seconds;
        // Clamp only in the direction of saturation. Always allow unwinding.
        if (!hold && (change > 0 ? pd + _integral < maximum : pd + _integral > minimum))
        {
            var limit = (change > 0 ? maximum : minimum) - pd;
            var next = change > 0 ? Math.Min(_integral + change, limit) : Math.Max(_integral + change, limit);
            _integral = Math.Clamp(next, minimum, maximum);
        }
        return Math.Clamp(pd + _integral, minimum, maximum);
    }
}

internal static class Physics
{
    public const double DamperSeconds = 90, ValveSeconds = 60, VfdSeconds = 30;

    public static double Stroke(double position, double command, double fullStrokeSeconds, double seconds = 1)
    {
        var travel = 100 * seconds / fullStrokeSeconds;
        return position + Math.Clamp(Math.Clamp(command, 0, 100) - position, -travel, travel);
    }

    public static double Lag(double value, double target, double timeConstant, double seconds = 1) =>
        target + (value - target) * Math.Exp(-seconds / timeConstant);

    // Lumped capacitance in kJ/K, envelope conductance in kW/K and air heat
    // capacity of 1.2 kJ/(m³ K). Exact one-second solution at constant flow.
    public static double Zone(double room, double outdoor, double supply, double litersPerSecond,
        double gainKw, double capacitance = 150, double envelope = .12)
    {
        var air = .0012 * litersPerSecond;
        var conductance = envelope + air;
        var equilibrium = (outdoor * envelope + supply * air + gainKw) / conductance;
        return Lag(room, equilibrium, capacitance / conductance);
    }
}
