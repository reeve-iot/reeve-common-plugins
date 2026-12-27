using Reeve.Plugins.HomeConnect.Devices;
using Reeve.Plugins.HomeConnect.Protocol;

namespace Reeve.Plugins.HomeConnect;

internal sealed class PendingRead(DateTimeOffset since)
{
    private readonly List<(StreamEvent Message, DateTimeOffset At)> _heard = [];

    public DateTimeOffset Since => since;

    public ApplianceJob? Job { get; set; }

    public DateTimeOffset? RetryAt { get; set; }

    public int Failures { get; set; }

    public bool ValuesAreCurrent { get; set; }

    public void Hear(StreamEvent message, DateTimeOffset at) => _heard.Add((message, at));

    public ApplianceSnapshot WithoutOldValues(ApplianceSnapshot known)
        => _heard.Aggregate(known.WithoutValues(), (snapshot, heard) => ApplianceEvents.Apply(snapshot, heard.Message, heard.At));

    public ApplianceSnapshot Complete(ApplianceRead read)
        => _heard.Where(heard => heard.At >= read.StartedAt).Aggregate(read.Snapshot, (snapshot, heard) =>
            heard.At >= read.ProgramsAt
                ? ApplianceEvents.Apply(snapshot, heard.Message, heard.At)
                : ApplianceEvents.ApplyOlderThanPrograms(snapshot, heard.Message, heard.At));
}
