using System.Text.Json;
using Reeve.Plugins.HomeConnect.Devices;
using Reeve.Plugins.HomeConnect.Protocol;

namespace Reeve.Plugins.HomeConnect;

internal sealed class PendingRead(DateTimeOffset since)
{
    private readonly List<(StreamEvent Message, DateTimeOffset At)> _heard = [];

    public DateTimeOffset Since => since;

    public ApplianceJob? Job { get; set; }

    public IReadOnlySet<string>? Only { get; init; }

    public DateTimeOffset? RetryAt { get; set; }

    public int Failures { get; set; }

    public bool ValuesAreCurrent { get; set; }

    public int EventsKept => _heard.Count;

    public void Hear(StreamEvent message, DateTimeOffset at)
    {
        var newer = message.Items.Select(Key).ToHashSet(StringComparer.Ordinal);
        for (var index = _heard.Count - 1; index >= 0; index--)
        {
            var (older, heardAt) = _heard[index];
            if (older.Items.Any(item => newer.Contains(Key(item))))
            {
                _heard[index] = (older with { Items = older.Items.Where(item => !newer.Contains(Key(item))).ToList() }, heardAt);
            }
        }

        _heard.Add((message, at));
        _heard.RemoveAll(heard => heard.Message.Items.Count == 0);
    }

    private static string Key(JsonElement item) => HomeConnectJson.Member(item, "key").Text() ?? "";

    public ApplianceSnapshot WithoutOldValues(ApplianceSnapshot known)
        => _heard.Aggregate(known.WithoutValues(), (snapshot, heard) => ApplianceEvents.Apply(snapshot, heard.Message, heard.At));

    public ApplianceSnapshot Complete(ApplianceRead read)
        => _heard.Where(heard => heard.At >= read.StartedAt).Aggregate(read.Snapshot, (snapshot, heard) =>
            heard.At >= read.ProgramsAt
                ? ApplianceEvents.Apply(snapshot, heard.Message, heard.At)
                : ApplianceEvents.ApplyOlderThanPrograms(snapshot, heard.Message, heard.At));
}
