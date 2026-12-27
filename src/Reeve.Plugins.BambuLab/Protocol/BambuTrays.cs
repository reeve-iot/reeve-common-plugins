using System.Text.Json.Nodes;

namespace Reeve.Plugins.BambuLab.Protocol;

internal static class BambuTrays
{
    private const int SpoolPresent = 0x01;
    private const int SpoolSteady = 0x08;
    private const int LegacySpoolLoaded = 3;

    public static bool HoldsSpool(JsonObject tray) =>
        BambuJson.Integer(tray["state"]) is { } state ? IsLoaded(state) : NamesFilament(tray);

    public static bool ClearEmptied(JsonObject print)
    {
        var changed = false;
        var trays = BambuJson.Objects(BambuJson.Child(print, "ams", "ams")).SelectMany(unit => BambuJson.Objects(unit["tray"]));
        foreach (var tray in trays.Where(tray => !HoldsSpool(tray)))
        {
            foreach (var name in tray.Select(member => member.Key).Where(name => name is not ("id" or "state")).ToList())
            {
                changed |= tray.Remove(name);
            }
        }

        return changed;
    }

    public static string? Material(JsonObject tray) =>
        BambuJson.NonEmptyText(tray["tray_type"]) is { } material && material != "Empty" ? material : null;

    private static bool IsLoaded(int state) =>
        (state & SpoolPresent) != 0 && (state <= LegacySpoolLoaded ? state == LegacySpoolLoaded : (state & SpoolSteady) != 0);

    private static bool NamesFilament(JsonObject tray) =>
        Material(tray) is not null || BambuJson.NonEmptyText(tray["tray_info_idx"]) is not null;
}
