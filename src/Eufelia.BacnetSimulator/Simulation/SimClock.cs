namespace Eufelia.FieldNode.Simulation;

internal sealed record ClockChange(int? SpeedMultiplier = null, bool? Paused = null,
    DateTime? JumpToIso = null, double? JumpHour = null, int? DayOfWeek = null);

internal sealed class SimClock
{
    private int _resume = 1;
    public DateTime Now { get; private set; } = DateTime.SpecifyKind(DateTime.Now, DateTimeKind.Unspecified);
    public int SpeedMultiplier { get; private set; } = 1;
    public double Elapsed { get; private set; }
    public void ResetElapsed() => Elapsed = 0;
    // A batch sample has two independent clocks. Civil time can repeat at a DST transition.
    internal void SetBatchTime(DateTime local, double elapsed)
    {
        Now = DateTime.SpecifyKind(local, DateTimeKind.Unspecified);
        Elapsed = elapsed;
    }
    public string ActiveSchedulePhase { get; set; } = "Continuous";

    public object View => new
    {
        simTimeIso = Now.ToString("O"), dayOfWeek = (int)Now.DayOfWeek, speedMultiplier = SpeedMultiplier,
        paused = SpeedMultiplier == 0, activeSchedulePhase = ActiveSchedulePhase
    };

    public void Apply(ClockChange change)
    {
        if (change.SpeedMultiplier is not (null or 0 or 1 or 10 or 60 or 300))
            throw new ArgumentException("speedMultiplier: choose 0, 1, 10, 60 or 300.");
        if (change.DayOfWeek is < 0 or > 7 || change.JumpHour is < 0 or >= 24)
            throw new ArgumentException("Use dayOfWeek 0–6 (Sunday first) and jumpHour in [0,24).");
        var next = DateTime.SpecifyKind(change.JumpToIso ?? Now, DateTimeKind.Unspecified);
        if (next.Year is < 1900 or > 2154) throw new ArgumentException("jumpToIso: BACnet dates span 1900–2154.");
        if (change.JumpHour is double hour) next = next.Date.AddHours(hour);
        if (change.DayOfWeek is int day) next = next.AddDays(day % 7 - (int)next.DayOfWeek);
        if (next.Year is < 1900 or > 2154) throw new ArgumentException("dayOfWeek: outside BACnet date range.");
        Now = next;
        if (change.SpeedMultiplier is > 0 and int speed) _resume = speed;
        SpeedMultiplier = change.Paused == true || change.SpeedMultiplier == 0 ? 0 :
            change.Paused == false || change.SpeedMultiplier != null ? _resume : SpeedMultiplier;
    }

    public void Advance()
    {
        if (Now.AddSeconds(1).Year > 2154)
        {
            SpeedMultiplier = 0;
            return;
        }
        Now = Now.AddSeconds(1);
        Elapsed++;
    }
}
