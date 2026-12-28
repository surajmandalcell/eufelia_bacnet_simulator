using System.Text.Json;
using System.Text.Json.Serialization;
using Eufelia.Core.Protocol;

namespace Eufelia.FieldNode.Templates;

internal sealed record SiteTemplate(string Id, string Name, DeviceTemplate[] Devices,
    string Description = "", NetworkTemplate[]? Networks = null, int? Seed = null)
{
    [JsonIgnore] public int PointCount => Devices.Sum(d => d.Points.Length);
    public object Summary(bool custom) => new { Id, Name, Description, deviceCount = Devices.Length, PointCount, custom };
}

// Counter-based samples keep unrelated devices and channels independent of evaluation order.
internal static class SiteRandom
{
    public static double Sample(int seed, uint device, uint channel, long tick)
    {
        ulong key = ((ulong)(uint)seed << 32) | device;
        return (Mix(Mix(Mix(key) + channel) + (ulong)tick) >> 11) * (1.0 / (1UL << 53));
    }

    private static ulong Mix(ulong x)
    {
        x += 0x9e3779b97f4a7c15UL;
        x = (x ^ (x >> 30)) * 0xbf58476d1ce4e5b9UL;
        x = (x ^ (x >> 27)) * 0x94d049bb133111ebUL;
        return x ^ (x >> 31);
    }
}

internal sealed record NetworkTemplate(ushort Number, string Name);

internal sealed record DeviceTemplate(uint Id, string Name, PointTemplate[] Points,
    ushort? Network = null, byte Mac = 0, string Location = "Simulated site", string SystemGroup = "Zones",
    ushort Vendor = 555, string VendorName = "Eufelia", string Model = "Virtual controller",
    string Firmware = "2.0", uint? ProfileId = null);

internal sealed record PointTemplate(string Key, ObjectType ObjectType = ObjectType.AnalogInput,
    uint? Instance = null, Units Units = Units.NoUnits, double Initial = 0, bool? Commandable = null,
    double? Minimum = null, double? Maximum = null, float CovIncrement = .1f, BehaviorSpec? Behavior = null,
    int? NumberOfStates = null, string[]? StateText = null)
{
    [JsonIgnore] public int States => NumberOfStates ?? StateText?.Length ?? 0;
}

internal sealed record ScheduleRule(string Name, int[] Days, string From, string To, BehaviorSpec Behavior);

internal sealed record BehaviorSpec
{
    public string Kind { get; init; } = "";
    [JsonPropertyName("type")] public string? Alias { get => null; init => Kind = value ?? ""; }
    public double? Value { get; init; }
    public double? Base { get; init; }
    public double? Amplitude { get; init; }
    public double? PeriodSeconds { get; init; }
    public double? PhaseSeconds { get; init; }
    public double? Min { get; init; }
    public double? Max { get; init; }
    public double? PeakHour { get; init; }
    public double? NoiseAmp { get; init; }
    public double? Step { get; init; }
    public int? Seed { get; init; }
    public double? Start { get; init; }
    public double? End { get; init; }
    public double? DurationSeconds { get; init; }
    public bool? Loop { get; init; }
    public string? PvRef { get; init; }
    public string? SpRef { get; init; }
    public double? Kp { get; init; }
    public double? Ki { get; init; }
    public double? Kd { get; init; }
    public bool? ReverseActing { get; init; }
    public double? OutMin { get; init; }
    public double? OutMax { get; init; }
    public string? OutdoorRef { get; init; }
    public string? SupplyRef { get; init; }
    public string? DamperRef { get; init; }
    public string? OccupancyRef { get; init; }
    public double? SolarGainKw { get; init; }
    public double? ThermalMass { get; init; }
    public double? BaseLoadKw { get; init; }
    public double? ZoneOffsetC { get; init; }
    public string? Formula { get; init; }
    public string? Expression { get; init; }
    public ScheduleRule[]? Rules { get; init; }
    public BehaviorSpec? Fallback { get; init; }
}

internal static class TemplateJson
{
    public static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        NumberHandling = JsonNumberHandling.Strict,
        RespectNullableAnnotations = true,
        RespectRequiredConstructorParameters = true,
        AllowDuplicateProperties = false,
        MaxDepth = 48,
        Converters = { new JsonStringEnumConverter<ObjectType>(), new JsonStringEnumConverter<Units>() }
    };

    public static readonly JsonSerializerOptions Pretty = new(Options) { WriteIndented = true };

    public static T Parse<T>(string json) where T : class
    {
        try { return JsonSerializer.Deserialize<T>(json, Options) ?? throw new ArgumentException("$: expected object."); }
        catch (JsonException ex) { throw new ArgumentException($"{ex.Path}: {ex.Message}", ex); }
    }

    public static T Parse<T>(ReadOnlySpan<byte> json, int maxTokens = int.MaxValue) where T : class
    {
        try
        {
            if (maxTokens != int.MaxValue)
            {
                // Bound the deserialized object graph even for a compact template with many small values.
                var reader = new Utf8JsonReader(json, new JsonReaderOptions { MaxDepth = Options.MaxDepth });
                try
                {
                    while (reader.Read())
                        if (--maxTokens < 0) throw new TemplateLimitException();
                }
                catch (JsonException) { /* The deserializer includes the path in its error. */ }
            }
            return JsonSerializer.Deserialize<T>(json, Options) ?? throw new ArgumentException("$: expected object.");
        }
        catch (JsonException ex) { throw new ArgumentException($"{ex.Path ?? "$"}: {ex.Message}", ex); }
    }
}

internal sealed class TemplateLimitException : Exception
{
    public TemplateLimitException() : base("Template exceeds this server's size or complexity limit.") { }
}
