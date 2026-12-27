using System.Text.Json.Nodes;

namespace Reeve.Plugins.BambuLab.Protocol;

internal static class BambuReportMerger
{
    private static readonly string[] ElementKeys = ["id", "node"];

    private static readonly HashSet<string> Envelope = new(StringComparer.Ordinal)
    {
        "sequence_id", "command", "msg", "result", "reason",
    };

    public static bool IsFullState(JsonObject report) =>
        BambuJson.Text(report["command"]) == "push_status" && (report["msg"] is null || BambuJson.Integer(report["msg"]) == 0);

    public static bool MergeReport(JsonObject target, JsonObject report)
    {
        ArgumentNullException.ThrowIfNull(target);
        ArgumentNullException.ThrowIfNull(report);

        var changed = false;
        foreach (var (name, value) in report)
        {
            if (!Envelope.Contains(name))
            {
                changed |= MergeMember(target, name, value);
            }
        }

        return BambuTrays.ClearEmptied(target) || changed;
    }

    private static bool Merge(JsonObject target, JsonObject update)
    {
        var changed = false;
        foreach (var (name, value) in update)
        {
            changed |= MergeMember(target, name, value);
        }

        return changed;
    }

    private static bool MergeMember(JsonObject target, string name, JsonNode? value)
    {
        var existing = target[name];
        if (value is JsonObject incomingObject && existing is JsonObject currentObject)
        {
            return Merge(currentObject, incomingObject);
        }

        if (value is JsonArray incomingArray && existing is JsonArray currentArray
            && ElementKey(incomingArray) is { } key && ElementKey(currentArray) == key)
        {
            return MergeElements(currentArray, incomingArray, key, bareElementIsEmpty: name == "tray");
        }

        if (JsonNode.DeepEquals(existing, value))
        {
            return false;
        }

        target[name] = value?.DeepClone();
        return true;
    }

    private static bool MergeElements(JsonArray current, JsonArray incoming, string key, bool bareElementIsEmpty)
    {
        var changed = false;
        foreach (var element in incoming)
        {
            var update = (JsonObject)element!;
            var identity = update[key]!.ToJsonString();
            var match = current.OfType<JsonObject>().FirstOrDefault(c => c[key]!.ToJsonString() == identity);
            if (match is null)
            {
                current.Add(update.DeepClone());
                changed = true;
            }
            else if (bareElementIsEmpty && update.Count == 1)
            {
                changed |= match.Count > 1;
                current[current.IndexOf(match)] = update.DeepClone();
            }
            else
            {
                changed |= Merge(match, update);
            }
        }

        return changed;
    }

    private static string? ElementKey(JsonArray array)
    {
        if (array.Count == 0)
        {
            return null;
        }

        return ElementKeys.FirstOrDefault(key => array.All(e => e is JsonObject o && o[key] is JsonValue));
    }
}
