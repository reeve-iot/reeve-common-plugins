using System.Text.Json.Nodes;

namespace Reeve.Plugins.BambuLab.Protocol;

internal static class BambuModels
{
    private const string ProductPrefix = "Bambu Lab ";

    private static readonly HashSet<string> WithoutAuxiliaryFans = new(StringComparer.Ordinal) { "A1", "A1 mini", "A2L" };

    private static readonly HashSet<string> WithLegacyChamberSensor = new(StringComparer.Ordinal) { "X1", "X1C", "X1E" };

    public static string? Detect(JsonArray? modules)
    {
        var entries = BambuJson.Objects(modules).ToList();

        var product = entries
            .Select(m => BambuJson.Text(m["product_name"]))
            .FirstOrDefault(p => p is not null && p.StartsWith(ProductPrefix, StringComparison.Ordinal) && p.Length > ProductPrefix.Length);
        if (product is not null)
        {
            return product[ProductPrefix.Length..];
        }

        var board = entries.FirstOrDefault(m => BambuJson.Text(m["hw_ver"])?.StartsWith("AP0", StringComparison.Ordinal) == true);
        if (board is null)
        {
            return null;
        }

        var hardware = BambuJson.Text(board["hw_ver"]);
        var project = BambuJson.Text(board["project_name"]) ?? string.Empty;
        return (hardware, project) switch
        {
            ("AP02", _) => "X1E",
            (_, "N1") => "A1 mini",
            ("AP04", "C11") => "P1P",
            ("AP04", "C12") => "P1S",
            ("AP05", "N2S") => "A1",
            ("AP05", "") => "X1C",
            _ => null,
        };
    }

    public static string? Firmware(JsonArray? modules) =>
        BambuJson.Objects(modules)
            .Where(m => BambuJson.Text(m["name"]) == "ota")
            .Select(m => BambuJson.NonEmptyText(m["sw_ver"]))
            .FirstOrDefault();

    public static bool HasAuxiliaryFans(string? model) => model is null || !WithoutAuxiliaryFans.Contains(model);

    public static bool HasLegacyChamberSensor(string? model) => model is not null && WithLegacyChamberSensor.Contains(model);
}
