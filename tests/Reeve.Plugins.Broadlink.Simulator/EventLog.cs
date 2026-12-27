namespace Reeve.Plugins.Broadlink.Simulator;

internal sealed class EventLog
{
    private readonly Dictionary<string, int> reported = [];

    public void WriteNew(IEnumerable<(string Kind, SimulatedDevice Device)> devices)
    {
        foreach (var (kind, device) in devices)
        {
            switch (device.Behaviour)
            {
                case PlugBehaviour plug:
                    Report(kind, plug.Switched.Count, i => $"switched {OnOff(plug.Switched[i])}");
                    break;
                case JsonPlugBehaviour json:
                    Report(kind, json.Written.Count, i => $"wrote {json.Written[i]}");
                    break;
                case StripBehaviour strip:
                    Report(kind, strip.Switched.Count, i => $"switched mask {strip.Switched[i].Mask} {OnOff(strip.Switched[i].On)}");
                    break;
                case RemoteBehaviour remote:
                    Report(kind, remote.Transmitted.Count, i => $"transmitted {Convert.ToBase64String(remote.Transmitted[i])}");
                    break;
            }
        }
    }

    private static string OnOff(bool on) => on ? "on" : "off";

    private void Report(string kind, int count, Func<int, string> describe)
    {
        for (var i = reported.GetValueOrDefault(kind); i < count; i++)
        {
            Console.WriteLine($"event {kind} {describe(i)}");
        }

        reported[kind] = count;
    }
}
