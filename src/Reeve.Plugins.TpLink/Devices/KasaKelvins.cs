namespace Reeve.Plugins.TpLink.Devices;

internal static class KasaKelvins
{
    private static readonly KelvinRange Usual = new(2700, 6500);

    private static readonly (string ModelPrefix, KelvinRange Range)[] ByModel =
    [
        ("KB130", new(2500, 9000)),
        ("KL120(US)", new(2700, 5000)),
        ("KL125", new(2500, 6500)),
        ("KL130", new(2500, 9000)),
        ("KL135", new(2500, 9000)),
        ("KL430", new(2500, 9000)),
        ("LB130", new(2500, 9000)),
        ("LB230", new(2500, 9000)),
    ];

    public static KelvinRange Of(string model) =>
        ByModel.FirstOrDefault(entry => model.StartsWith(entry.ModelPrefix, StringComparison.OrdinalIgnoreCase)).Range ?? Usual;
}
