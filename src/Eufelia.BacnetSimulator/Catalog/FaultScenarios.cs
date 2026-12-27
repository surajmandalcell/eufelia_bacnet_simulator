using System.Net;
using Eufelia.Core.Device;
using Eufelia.Core.Protocol;

namespace Eufelia.FieldNode;

internal sealed class FaultScenarios
{
    internal sealed record Scenario(string Key, string Cause, string Symptoms, string Recovery);

    public static readonly Scenario[] All =
    [
        new("stuck-damper", "Jammed linkage", "Feedback stays at 8% as the command changes",
            "Free the linkage and check travel against the command"),
        new("sensor-drift", "Temperature calibration error", "The reading climbs up to 6 °C above the process",
            "Recalibrate and compare with the reference temperature"),
        new("fighting-coils", "Missing heating and cooling interlock", "Cooling and reheat run together",
            "Restore the interlock and check that the opposing demand falls to zero"),
        new("override-locked", "A workstation repeats a priority 8 write", "The output stays at 85% unless a higher priority wins",
            "Stop the writes and restore the previous priority 8 slot"),
        new("out-of-service-frozen", "Input left out of service", "The reading freezes while the process moves",
            "Return the input to service and verify a fresh reading"),
        new("low-delta-t", "Fouled chilled water coil", "Return temperature approaches supply and cooling power falls",
            "Clean the coil and verify the temperature difference and delivered power"),
        new("malformed-reply", "Incorrect BVLC length", "The loopback client rejects a truncated reply",
            "Restore the complete frame and repeat the read"),
        new("slow-controller", "Delayed MS/TP service", "Replies take an extra 800 ms",
            "Clear the backlog and check response time")
    ];

    public static bool ValidFault(string key) => key == "none" || All.Any(s => s.Key == key);

    /// <summary>Faults of the replies, not of the equipment.</summary>
    public static bool OnWire(string key) => key is "malformed-reply" or "slow-controller";

    public static TimeSpan ReplyDelay(string key) =>
        key == "slow-controller" ? TimeSpan.FromMilliseconds(800) : TimeSpan.Zero;

    public static async ValueTask<byte[]> PrepareReplyAsync(string key, IPAddress peer, byte[] datagram,
        CancellationToken cancellationToken)
    {
        var delay = ReplyDelay(key);
        if (delay > TimeSpan.Zero) await Task.Delay(delay, cancellationToken).ConfigureAwait(false);
        return PrepareReply(key, peer, datagram);
    }

    // Only damage an original unicast reply on this machine. Retain the
    // original datagram for retries after recovery.
    public static byte[] PrepareReply(string key, IPAddress peer, byte[] datagram) =>
        key == "malformed-reply" && IPAddress.IsLoopback(peer) &&
        datagram is [Bvlc.Type, (byte)BvlcFunction.OriginalUnicastNpdu, _, _, _, ..]
            ? datagram[..^1] : datagram;

    private readonly BacnetObject _sensor, _output;
    private readonly Dictionary<string, BacnetObject> _alarms = [];
    private string _previous = "none";
    private bool _wasOutOfService;
    private double? _saved;

    public FaultScenarios(Controller controller, BacnetObject sensor, BacnetObject output,
        bool damper = true, bool coils = true, bool energyValve = false)
    {
        (_sensor, _output) = (sensor, output);
        uint id = 1000;
        foreach (var scenario in All)
        {
            id++;
            if (scenario.Key == "stuck-damper" && !damper || scenario.Key == "fighting-coils" && !coils ||
                scenario.Key == "low-delta-t" && !energyValve) continue;
            _alarms.Add(scenario.Key, controller.Device.Add(new BacnetObject(ObjectType.BinaryInput, id,
                $"Fault.{scenario.Key}")
            {
                Description = $"Simulated {scenario.Cause}. {scenario.Symptoms}. {scenario.Recovery}.",
                ActiveText = "Fault active", InactiveText = "Normal"
            }));
        }
    }

    public void Apply(string key)
    {
        if (_previous != key)
        {
            if (_previous == "override-locked") _output.Command(_saved, 8);
            if (_previous == "out-of-service-frozen") SetOutOfService(_wasOutOfService);

            if (key == "override-locked") _saved = _output.PrioritySnapshot()[7];
            if (key == "out-of-service-frozen")
            {
                _wasOutOfService = (bool)_sensor.Read(PropertyId.OutOfService, null)[0].Value!;
                SetOutOfService(true);
            }
            foreach (var (name, point) in _alarms)
            {
                var active = name == key;
                point.Update(active ? 1 : 0);
                point.SetStatus(active, active && key is "malformed-reply" or "slow-controller");
            }
            _sensor.SetStatus(key is "sensor-drift" or "out-of-service-frozen", key == "sensor-drift");
            _output.SetStatus(key == "override-locked");
            _previous = key;
        }
        if (key == "override-locked") _output.Command(85, 8);
    }

    private void SetOutOfService(bool value) =>
        _sensor.Write(new(_sensor.Id, PropertyId.OutOfService, [BacnetValue.Bool(value)]));
}
