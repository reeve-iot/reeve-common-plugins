using Reeve.Plugins.HomeConnect.Protocol;

namespace Reeve.Plugins.HomeConnect.Devices;

internal static class ApplianceEvents
{
    public static ApplianceSnapshot Apply(ApplianceSnapshot snapshot, StreamEvent message, DateTimeOffset now)
    {
        var items = message.Items.Select(ApplianceItem.Read).OfType<ApplianceItem>().ToList();
        if (EndsProgramRun(snapshot, message.Kind, items))
        {
            snapshot = snapshot.WithoutProgress();
        }

        switch (message.Kind)
        {
            case StreamEventKind.Status:
                snapshot = snapshot.WithStatus(items);
                return snapshot.OperationState == "Pause" && items.Exists(item => item.Key == ApplianceKeys.OperationState)
                    ? snapshot with { Commands = snapshot.Commands.Add(ApplianceKeys.ResumeCommand) }
                    : snapshot;
            case StreamEventKind.Notify:
                var settings = items.Where(item => item.Key.Contains(".Setting.", StringComparison.Ordinal)).ToList();
                return snapshot.WithSettings(settings).WithEvents(items.Except(settings).ToList(), now);
            case StreamEventKind.Event:
                return snapshot.WithEvents(items, now);
            default:
                return snapshot;
        }
    }

    public static ApplianceSnapshot ApplyOlderThanRead(ApplianceSnapshot snapshot, StreamEvent message, DateTimeOffset now)
        => snapshot.WithEvents(
            message.Items.Select(ApplianceItem.Read).OfType<ApplianceItem>().Where(item => ApplianceKeys.IsEvent(item.Key)).ToList(), now);

    public static ApplianceSnapshot ApplyOlderThanPrograms(ApplianceSnapshot snapshot, StreamEvent message, DateTimeOffset now)
    {
        var items = message.Items.Select(ApplianceItem.Read).OfType<ApplianceItem>().ToList();
        return message.Kind switch
        {
            StreamEventKind.Status => snapshot.WithStatus(items),
            StreamEventKind.Notify => snapshot.WithSettings(
                items.Where(item => item.Key.Contains(".Setting.", StringComparison.Ordinal)).ToList()),
            StreamEventKind.Event => snapshot.WithEvents(
                items.Where(item => ApplianceKeys.IsEvent(item.Key)).ToList(), now),
            _ => snapshot,
        };
    }

    private static bool EndsProgramRun(ApplianceSnapshot before, StreamEventKind kind, List<ApplianceItem> items)
    {
        if (before.ActiveProgram is null || (kind == StreamEventKind.Notify && items.Exists(item => item.Key == ApplianceKeys.ActiveProgram)))
        {
            return true;
        }

        var state = kind == StreamEventKind.Status
            ? items.Find(item => item.Key == ApplianceKeys.OperationState)?.Text
            : null;
        return state is not null && ApplianceKeys.LastSegment(state) is "Inactive" or "Ready"
            && ApplianceKeys.LastSegment(state) != before.OperationState;
    }
}
