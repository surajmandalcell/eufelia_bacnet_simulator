using Eufelia.Core.Device;
using Eufelia.Core.Protocol;
using static Eufelia.FieldNode.Physics;

namespace Eufelia.FieldNode;

internal static partial class VendorCatalog
{
    // Vendor numbers from https://bacnet.org/assigned-vendor-ids/.
    // Names, revisions and point mappings describe simulated installations.
    internal static readonly Profiles.Profile[] Catalog =
    [
        new("siemens-pxc36", 7001, 7, "Siemens Building Technologies", "PXC36.1-E.D", "6.3.2", AirHandler),
        new("jci-fec2611", 5101, 5, "Johnson Controls", "Metasys FEC2611", "10.1.0", Vav),
        new("alc-zn551", 2401, 24, "Automated Logic Corporation", "ZN551", "4.8.1", Vav),
        new("distech-ecy303", 3641, 364, "Distech Controls", "ECLYPSE ECY-303", "2.7.230", FanCoil),
        new("delta-ebmgr", 8001, 8, "Delta Controls", "enteliBUS eBMGR", "4.14.2", Plant),
        new("honeywell-spyder", 1701, 17, "Honeywell", "Spyder PUB6438S", "SIM-1", Vav),
        new("belimo-ev100", 4231, 423, "Belimo Automation AG", "Energy Valve EV100", "SIM-1", EnergyValve),
        new("schneider-mpv", 1001, 10, "Schneider Electric", "SpaceLogic MP-V-7A", "SIM-1", Vav)
    ];

    internal static Profiles.Profile Resolve(uint id) => id is 8002 or 8003
        ? Catalog.Single(p => p.Id == 8001) with { Id = id, Model = "DAC-606", Firmware = "3.40", Configure = Vav }
        : Catalog.FirstOrDefault(p => p.Id == id) ?? throw new ArgumentException($"unknown profileId {id}");

    internal static Controller[] Create(Options options)
    {
        var all = options.Profile == "all";
        List<Controller> result = [];
        byte address = 0;
        foreach (var profile in Catalog.Where(p => all || p.Key == options.Profile))
        {
            if (profile.Key != "delta-ebmgr")
            {
                Add(profile, all ? (ushort)3000 : null, all ? ++address : (byte)0);
                continue;
            }
            Add(profile, null, 0);
            for (byte mac = 11; mac <= 12; mac++)
                Add(Resolve(profile.Id + mac - 10u), 3001, mac);
        }
        return [.. result];

        void Add(Profiles.Profile profile, ushort? network, byte mac)
        {
            var id = options.DeviceId is uint start ? start + (uint)result.Count : profile.Id;
            if (id >= ObjectId.MaxInstance) throw new ArgumentException("Device range exceeds 4194302.");
            var name = options.Name ?? profile.Id switch
            {
                7001 => "AHU-01_PXC36", 5101 => "VAV-101_FEC2611", 2401 => "VAV-102_ZN551",
                3641 => "FCU-103_ECY303", 1701 => "VAV-104_PUB6438S", 4231 => "EV-01_Belimo",
                1001 => "VAV-105_MPV7A", 8001 => "RTR-01_eBMGR", 8002 => "VAV-201_DAC606",
                8003 => "VAV-202_DAC606", _ => profile.Key
            };
            if (options.Name != null && (all || network == 3001)) name += $" {id}";
            result.Add(new(profile, id, name, network, mac, options));
        }
    }

    // Each controller owns its own one-second scan clock, schedule and history.
    private static Action<string> Scan(Controller c, BacnetObject sensor, BacnetObject output,
        Action<string> process, BacnetObject? occupancy = null, bool energyValve = false, bool coils = true)
    {
        var faults = new FaultScenarios(c, sensor, output, !energyValve, coils, energyValve);
        ScheduleObject? schedule = null;
        if (occupancy != null)
        {
            IReadOnlyList<ScheduleTime> day = [new(TimeSpan.FromHours(7), BacnetValue.Enum(1)),
                new(TimeSpan.FromHours(18), BacnetValue.Enum(0))];
            schedule = c.Device.Add(new ScheduleObject(1, c.Profile.Vendor == 7 ? "AHU01.WEEK" : "OCC-WEEK",
                () => c.Now, _ => null)
            {
                Description = "Simulated weekday occupancy", Week = [day, day, day, day, day, [], []],
                Default = BacnetValue.Enum(0), Targets = [new(occupancy.Id, PropertyId.PresentValue)]
            });
        }

        const int capacity = 360, interval = 5;
        var retention = TimeSpan.FromMinutes(30);
        Queue<LogRecord> history = new(capacity);
        IReadOnlyList<LogRecord> Snapshot() { lock (history) return history.ToArray(); }
        c.Device.Add(new TrendLogObject(1, sensor.Name + "-LOG", new(sensor.Id, PropertyId.PresentValue),
            TimeSpan.FromSeconds(interval), Snapshot)
        {
            Description = $"Simulated {sensor.Name} history", BufferSize = capacity
        });
        var remaining = 0;
        return fault =>
        {
            var now = c.Now;
            if (schedule != null)
                c.Drive(occupancy!, schedule.ValueAt(now).AsDouble() == 1 ? 1 : 0);
            faults.Apply(fault);
            process(fault);
            if (remaining-- == 0)
            {
                lock (history)
                {
                    while (history.Count >= capacity || history.TryPeek(out var first) && (now < first.Time || now - first.Time >= retention))
                        history.Dequeue();
                    history.Enqueue(new(now, BacnetValue.Real(sensor.PresentValue)));
                }
                remaining = interval - 1;
            }
        };
    }

    private static void Damper(BacnetObject position, BacnetObject command, string fault)
    {
        var jam = fault == "stuck-damper";
        position.Update(jam ? 8 : Stroke(position.PresentValue, command.PresentValue, DamperSeconds));
        position.SetStatus(jam, jam);
    }

    private static void Coils(Controller c, BacnetObject cooling, BacnetObject heating, double demand, string fault)
    {
        c.Coils(cooling, heating, demand, fault);
        cooling.SetStatus(fault is "fighting-coils" or "override-locked");
        heating.SetStatus(fault == "fighting-coils");
    }
}
