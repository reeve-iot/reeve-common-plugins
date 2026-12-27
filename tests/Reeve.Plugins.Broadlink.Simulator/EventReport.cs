namespace Reeve.Plugins.Broadlink.Simulator;

internal sealed class EventReport(string kind, IDeviceBehaviour behaviour)
{
    private int reported;

    public IReadOnlyList<string> TakeNew()
    {
        var fresh = Events().Skip(reported).Select(description => $"event {kind} {description}").ToList();
        reported += fresh.Count;
        return fresh;
    }

    private IEnumerable<string> Events() => behaviour switch
    {
        PlugBehaviour plug => plug.Switched.ToArray().Select(on => $"switched {OnOff(on)}"),
        JsonPlugBehaviour json => json.Written.ToArray().Select(text => $"wrote {text}"),
        StripBehaviour strip => strip.Switched.ToArray().Select(change => $"switched mask {change.Mask} {OnOff(change.On)}"),
        RemoteBehaviour remote => remote.Transmitted.ToArray().Select(code => $"transmitted {Convert.ToBase64String(code)}"),
        _ => [],
    };

    private static string OnOff(bool on) => on ? "on" : "off";
}
