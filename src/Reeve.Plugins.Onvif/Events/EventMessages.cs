using System.Globalization;
using System.Xml.Linq;
using Reeve.Plugins.Shared.Onvif;

namespace Reeve.Plugins.Onvif.Events;

internal static class EventMessages
{
    private const int DeepestTopic = 16;
    private const int LongestToken = 64;
    private const int LongestRule = 80;
    private const int LongestKey = 1024;

    private static readonly string[] StateItems = ["IsMotion", "State", "LogicalState", "IsTamper", "IsInside", "Detected"];

    private static readonly string[] InputItems = ["InputToken", "RelayInputToken", "Token", "Source"];

    private static readonly string[] RelayItems = ["RelayToken", "RelayOutputToken", "Token", "Source"];

    private static readonly string[] SourceItems =
        ["VideoSourceConfigurationToken", "VideoSourceToken", "VideoSource", "Source"];

    public static IEnumerable<CameraReading> Read(XElement reply, VideoSources sources) =>
        reply.Children("NotificationMessage").SelectMany(notification => ReadOne(notification, sources));

    private static IEnumerable<CameraReading> ReadOne(XElement notification, VideoSources sources)
    {
        var topic = EventTopics.Normalize(notification.Text("Topic") ?? "");
        var message = notification.Child("Message").Child("Message");
        if (message is null)
        {
            yield break;
        }

        var source = Items(message.Child("Source"));
        if (!topic.StartsWith("Device/", StringComparison.Ordinal) && !sources.Admits(First(source, SourceItems)))
        {
            yield break;
        }

        var data = Items(message.Child("Data"));
        DateTimeOffset? occurredAt = DateTimeOffset.TryParse((string?)message.Attribute("UtcTime"), CultureInfo.InvariantCulture,
            DateTimeStyles.AssumeUniversal, out var time) ? time : null;
        var operation = Operation((string?)message.Attribute("PropertyOperation"));
        var key = string.Join('|', source.Concat(Items(message.Child("Key"))).Select(item => $"{item.Name}={item.Value}").Prepend(topic));
        if (key.Length > LongestKey)
        {
            yield break;
        }

        var rule = source.FirstOrDefault(item => item.Name == "Rule").Value is { Length: > 0 } named
            ? OnvifText.Printable(named, LongestRule)
            : null;
        foreach (var (signal, active) in Signals(topic, data))
        {
            var token = signal switch
            {
                CameraSignal.DigitalInput => First(source, InputItems) ?? source.FirstOrDefault().Value,
                CameraSignal.Relay => First(source, RelayItems) ?? source.FirstOrDefault().Value,
                _ => null,
            };
            yield return new CameraReading(
                signal, $"{key}|{signal}", active, operation, token is { Length: <= LongestToken } ? token : null, rule)
            {
                OccurredAt = occurredAt,
            };
        }
    }

    private static IEnumerable<(CameraSignal Signal, bool? Active)> Signals(string topic, List<(string Name, string Value)> data)
    {
        if (EventTopics.ListsObjects(topic))
        {
            return Objects(data);
        }

        if (EventTopics.IsNamedByItem(topic))
        {
            return data.Select(item => (Signal: EventTopics.OfItem(item.Name), item.Value))
                .Where(item => item.Signal is not null)
                .Select(item => (item.Signal!.Value, Flag(item.Value)));
        }

        return EventTopics.Of(topic) switch
        {
            null => [],
            CameraSignal.LineCrossed => [(CameraSignal.LineCrossed, Crossing(data))],
            { } signal => [(signal, State(data))],
        };
    }

    private static IEnumerable<(CameraSignal Signal, bool? Active)> Objects(List<(string Name, string Value)> data)
    {
        var listed = data.Where(item => item.Name == EventTopics.ObjectClassesItem).Select(item => item.Value).FirstOrDefault();
        if (listed is null)
        {
            return [];
        }

        var present = listed.Split([' ', ','], StringSplitOptions.RemoveEmptyEntries)
            .Select(name => EventTopics.ByObjectClass.TryGetValue(name, out var signal) ? signal : (CameraSignal?)null)
            .ToHashSet();
        return EventTopics.ByObjectClass.Values.Distinct().Select(signal => (signal, (bool?)present.Contains(signal)));
    }

    private static bool? Crossing(List<(string Name, string Value)> data) =>
        First(data, StateItems) is { } named && Flag(named) is false ? false : null;

    private static bool? State(List<(string Name, string Value)> data) =>
        First(data, StateItems) is { } named
            ? Flag(named)
            : data.Select(item => bool.TryParse(item.Value, out var flag) ? flag : (bool?)null).FirstOrDefault(flag => flag is not null);

    private static bool? Flag(string value) => value.ToLowerInvariant() switch
    {
        "true" or "1" or "active" or "on" => true,
        "false" or "0" or "inactive" or "off" => false,
        _ => null,
    };

    private static PropertyOperation Operation(string? text) =>
        Enum.TryParse<PropertyOperation>(text, ignoreCase: true, out var operation) && Enum.IsDefined(operation)
            ? operation
            : PropertyOperation.None;

    private static string? First(List<(string Name, string Value)> items, string[] names) =>
        names.Select(name => items.FirstOrDefault(item => item.Name == name).Value).FirstOrDefault(value => value is { Length: > 0 });

    private static List<(string Name, string Value)> Items(XElement? list) =>
        [.. list.Children("SimpleItem").Select(item => ((string?)item.Attribute("Name") ?? "", ((string?)item.Attribute("Value") ?? "").Trim()))];

    public static IReadOnlySet<CameraSignal> Announced(XElement properties)
    {
        var signals = new HashSet<CameraSignal>();
        if (properties.Child("TopicSet") is { } topics)
        {
            foreach (var topic in topics.Elements())
            {
                Walk(topic, topic.Name.LocalName, 1, signals);
            }
        }

        return signals;
    }

    private static void Walk(XElement topic, string path, int depth, HashSet<CameraSignal> signals)
    {
        var description = topic.Child("MessageDescription");
        signals.UnionWith(EventTopics.Announced(path,
            description.Child("Data").Children("SimpleItemDescription").Select(item => (string?)item.Attribute("Name") ?? "")));
        if (depth == DeepestTopic)
        {
            return;
        }

        foreach (var child in topic.Elements().Where(child => child != description))
        {
            Walk(child, $"{path}/{child.Name.LocalName}", depth + 1, signals);
        }
    }
}
