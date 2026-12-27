using System.Text.Json.Nodes;
using Reeve.Contracts.Devices.Canonical;
using Reeve.PluginAuthoring.TestKit;
using Reeve.Plugins.BambuLab.Protocol;
using Reeve.Plugins.BambuLab.Tests.FakePrinter;

namespace Reeve.Plugins.BambuLab.Tests;

internal static class Fixture
{
    public const string Serial = "00M00A000000000";
    public const string AccessCode = "12345678";

    public static JsonObject Print(string name) => (JsonObject)Load($"{name}.print.json");

    public static JsonArray Modules(string name) => (JsonArray)Load($"{name}.modules.json");

    public static PrinterSnapshot Snapshot(string name) => BambuReportReader.Read(Print(name), Modules(name));

    public static FakeBambuPrinter Printer(string name) => new(Serial, AccessCode, Print(name), Modules(name));

    public static JsonObject RecordedPrint(string name) => (JsonObject)Load(Path.Combine("Recorded", $"{name}.print.json"));

    public static JsonArray RecordedModules(string name) => (JsonArray)Load(Path.Combine("Recorded", $"{name}.modules.json"));

    public static PrinterSnapshot RecordedSnapshot(string name)
    {
        var print = new JsonObject();
        BambuReportMerger.MergeReport(print, RecordedPrint(name));
        return BambuReportReader.Read(print, RecordedModules(name));
    }

    public static BambuLabConfig Config(string name = "Printer") =>
        new("192.0.2.10", 8883, Serial, AccessCode, new string('A', 64), name);

    public static Dictionary<string, string> Settings(FakeBambuPrinter printer) => new()
    {
        [BambuLabConfigKeys.Host] = "127.0.0.1",
        [BambuLabConfigKeys.Port] = printer.Port.ToString(System.Globalization.CultureInfo.InvariantCulture),
        [BambuLabConfigKeys.Serial] = printer.Serial,
        [BambuLabConfigKeys.AccessCode] = Fixture.AccessCode,
        [BambuLabConfigKeys.CertificateSha256] = printer.Fingerprint,
        [BambuLabConfigKeys.Name] = "Printer",
    };

    private static JsonNode Load(string file) =>
        JsonNode.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", file)))!;
}

internal static class Wait
{
    public static async Task Until(Func<bool> condition, string what, TimeSpan? timeout = null)
    {
        var deadline = DateTime.UtcNow + (timeout ?? TimeSpan.FromSeconds(15));
        while (!condition())
        {
            if (DateTime.UtcNow > deadline)
            {
                throw new TimeoutException($"Timed out waiting until {what}.");
            }

            await Task.Delay(10);
        }
    }
}

internal static class SinkExtensions
{
    public static T? Latest<T>(this RecordingDeviceEventSink sink, string sourceId)
        where T : CanonicalDevice =>
        sink.CanonicalStateChanges.LastOrDefault(c => c.DeviceSourceId == sourceId)?.State as T;

    public static bool? Availability(this RecordingDeviceEventSink sink, string sourceId)
    {
        var changes = sink.AvailabilityChanges.Where(c => c.DeviceSourceId == sourceId).ToList();
        return changes.Count == 0 ? null : changes[^1].Online;
    }
}
