namespace Reeve.Plugins.Broadlink.Simulator;

internal sealed class EventReport(string kind, IDeviceBehaviour behaviour)
{
    private int reported;

    public IReadOnlyList<string> TakeNew()
    {
        var fresh = behaviour switch
        {
            PlugBehaviour plug => New(plug.Switched, on => $"switched {OnOff(on)}"),
            JsonPlugBehaviour json => New(json.Written, text => $"wrote {text}"),
            StripBehaviour strip => New(strip.Switched, change => $"switched mask {change.Mask} {OnOff(change.On)}"),
            RemoteBehaviour remote => New(remote.Transmitted, code => $"transmitted {Convert.ToBase64String(code)}"),
            _ => [],
        };
        reported += fresh.Count;
        return fresh;
    }

    private List<string> New<T>(List<T> events, Func<T, string> describe)
    {
        var lines = new List<string>();
        var count = events.Count;
        for (var i = reported; i < count; i++)
        {
            lines.Add($"event {kind} {describe(events[i])}");
        }

        return lines;
    }

    private static string OnOff(bool on) => on ? "on" : "off";
}
