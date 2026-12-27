namespace Eufelia.FieldNode;

internal static class Profiles
{
    internal sealed record Profile(string Key, uint Id, ushort Vendor, string Manufacturer,
        string Model, string Firmware, Func<Controller, Action<string>> Configure);

    internal static Profile[] Catalog => VendorCatalog.Catalog;
    internal static Controller[] Create(Options options) => VendorCatalog.Create(options);
}
